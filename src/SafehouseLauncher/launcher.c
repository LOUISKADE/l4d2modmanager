// No CLR dependency. Never elevate, alter the host, retry silently, or forward arbitrary arguments.
#define WIN32_LEAN_AND_MEAN
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <commctrl.h>
#include <objbase.h>
#include <wchar.h>
#include <strsafe.h>
#include <winver.h>

#define CAP 32768
#define TR(zh,en) (chinese ? L##zh : L##en)
#define NAME L"L4D2Mods.Desktop.exe"
#define PREFIX L"Local\\Safehouse.Ready."
#define TOKEN L"SAFEHOUSE_READY_TOKEN"
#define APP_TITLE L"Safehouse  ·  L4D2 MOD Manager"
static BOOL chinese, compat, localCache;
static WCHAR root[CAP], imagePath[CAP], version[80], command[CAP], scratchPath[CAP];
static DWORD osError, childCode;
enum mode { NORMAL, SAFE, SOFTWARE, DIAGNOSE, CHECK };
enum result {
    READY = 0, BAD_ARGS = 40, WRONG_TARGET = 41, SQLITE_ERROR = 42, MISSING = 50,
    WRONG_FILE, NO_TEMP, CREATE_ERROR, BEFORE_WINDOW, STILL_STARTING, WAIT_ERROR,
    CONTROL_ERROR, BAD_BUNDLE
};

static BOOL equal(const WCHAR *a, const WCHAR *b) { return wcscmp(a,b) == 0; }

static BOOL locate(void)
{
    DWORD n = GetModuleFileNameW(NULL,root,CAP);
    if (n == 0 || n >= CAP) return FALSE;
    WCHAR *sep = wcsrchr(root,L'\\');
    if (!sep) return FALSE;
    sep[1] = 0;
    return SUCCEEDED(StringCchPrintfW(imagePath,CAP,L"%ls%ls",root,NAME));
}

// Resource checks prevent accidental substitution. They are not signature verification.
static BOOL checkProduct(void)
{
    DWORD ignored = 0;
    DWORD count = GetFileVersionInfoSizeW(imagePath,&ignored);
    if (count == 0 || count > 1024*1024) return FALSE;
    void *data = HeapAlloc(GetProcessHeap(),0,count);
    if (!data) return FALSE;
    BOOL ok = FALSE;
    struct translation { WORD lang, cp; } *tr = NULL;
    UINT bytes=0;
    if (GetFileVersionInfoW(imagePath,0,count,data) &&
        VerQueryValueW(data,L"\\VarFileInfo\\Translation",(void**)&tr,&bytes) && bytes>=sizeof(*tr)) {
        const WCHAR *keys[] = {L"ProductName",L"FileDescription",L"ProductVersion"};
        WCHAR *value[3]={0};
        for (int k=0;k<3;k++) {
            WCHAR q[100];
            UINT len=0;
            StringCchPrintfW(q,100,L"\\StringFileInfo\\%04x%04x\\%ls",tr->lang,tr->cp,keys[k]);
            if (!VerQueryValueW(data,q,(void**)&value[k],&len) || !value[k] || !len || len>160) goto finish;
        }
        if (!equal(value[0],L"L4D2ModManager")) goto finish;
        compat=equal(value[1],L"L4D2Mods.Desktop (Compatibility)");
        if (!compat && !equal(value[1],L"L4D2Mods.Desktop")) goto finish;
        if (FAILED(StringCchCopyW(version,ARRAYSIZE(version),value[2]))) goto finish;
        // Versions earlier than 3.6 do not speak the readiness protocol.
        int major=0, minor=0;
        if (swscanf(version,L"%d.%d",&major,&minor)!=2 || major<3 || (major==3 && minor<6)) goto finish;
        ok=TRUE;
    }
finish:
    HeapFree(GetProcessHeap(),0,data);
    return ok;
}

static HANDLE openImage(int *failure)
{
    HANDLE f=CreateFileW(imagePath,GENERIC_READ,FILE_SHARE_READ,NULL,OPEN_EXISTING,
                         FILE_FLAG_OPEN_REPARSE_POINT,NULL);
    if(f==INVALID_HANDLE_VALUE) {
        osError=GetLastError();
        *failure=(osError==ERROR_FILE_NOT_FOUND || osError==ERROR_PATH_NOT_FOUND)?MISSING:CREATE_ERROR;
        return f;
    }
    BY_HANDLE_FILE_INFORMATION info;
    IMAGE_DOS_HEADER dos;
    IMAGE_NT_HEADERS64 nt;
    DWORD n=0;
    if (!GetFileInformationByHandle(f,&info) ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_DIRECTORY)) ||
        !ReadFile(f,&dos,sizeof(dos),&n,NULL) || n!=sizeof(dos) || dos.e_magic!=IMAGE_DOS_SIGNATURE ||
        dos.e_lfanew<=0 || dos.e_lfanew>1048576 ||
        SetFilePointer(f,dos.e_lfanew,NULL,FILE_BEGIN)==INVALID_SET_FILE_POINTER ||
        !ReadFile(f,&nt,sizeof(nt),&n,NULL) || n!=sizeof(nt) ||
        nt.Signature!=IMAGE_NT_SIGNATURE || nt.FileHeader.Machine!=IMAGE_FILE_MACHINE_AMD64 ||
        nt.OptionalHeader.Magic!=IMAGE_NT_OPTIONAL_HDR64_MAGIC || !checkProduct()) {
        CloseHandle(f);
        *failure=WRONG_FILE;
        return INVALID_HANDLE_VALUE;
    }
    return f;
}

static BOOL uniqueToken(WCHAR *s)
{
    GUID guid;
    if (FAILED(CoCreateGuid(&guid))) return FALSE;
    const BYTE *p=(const BYTE*)&guid;
    for (unsigned int i=0;i<sizeof(guid);i++)
        StringCchPrintfW(s+i*2,3,L"%02X",p[i]);
    return TRUE;
}

// Check the configured extraction root without touching any user's actual database.
// Failure here can be benign (cached extraction). Always try the real host too.
static int probeTemp(void)
{
    DWORD n=GetEnvironmentVariableW(L"DOTNET_BUNDLE_EXTRACT_BASE_DIR",scratchPath,CAP);
    BOOL custom=n!=0;
    if (!custom) n=GetTempPathW(CAP,scratchPath);
    int reason=custom?BAD_BUNDLE:NO_TEMP;
    if (!n || n>=CAP-62) return reason;
    if (custom && !(n>=3 && scratchPath[1]==L':' && scratchPath[2]==L'\\') &&
        !(scratchPath[0]==L'\\' && scratchPath[1]==L'\\')) return reason;
    WCHAR id[33];
    if (!uniqueToken(id)) return CONTROL_ERROR;
    if (scratchPath[n-1]!=L'\\' && scratchPath[n-1]!=L'/') scratchPath[n++]=L'\\';
    StringCchPrintfW(scratchPath+n,CAP-n,L"Safehouse-%ls.tmp",id);
    HANDLE probe=CreateFileW(scratchPath,GENERIC_WRITE|DELETE,0,NULL,CREATE_NEW,
                              FILE_ATTRIBUTE_TEMPORARY|FILE_FLAG_DELETE_ON_CLOSE,NULL);
    if(probe==INVALID_HANDLE_VALUE) return reason;
    DWORD written=0;
    BOOL ok=WriteFile(probe,"OK",2,&written,NULL) && written==2;
    CloseHandle(probe);
    return ok?READY:reason;
}

// Only an explicit button click enables a private extraction path. Never redirect
// application settings, change the registry, or fall back to a shared temp directory.
static BOOL alternateExtraction(void)
{
    WCHAR folder[MAX_PATH];
    if(FAILED(SHGetFolderPathW(NULL,CSIDL_LOCAL_APPDATA,NULL,SHGFP_TYPE_CURRENT,folder)) ||
        !folder[0] || folder[1]!=L':' || folder[2]!=L'\\') return FALSE;
    DWORD flags=GetFileAttributesW(folder);
    if(flags==INVALID_FILE_ATTRIBUTES || !(flags&FILE_ATTRIBUTE_DIRECTORY) ||
        (flags&FILE_ATTRIBUTE_REPARSE_POINT)) return FALSE;
    if(FAILED(StringCchCatW(folder,MAX_PATH,L"\\Safehouse.RuntimeCache"))) return FALSE;
    if(!CreateDirectoryW(folder,NULL) && GetLastError()!=ERROR_ALREADY_EXISTS) return FALSE;
    flags=GetFileAttributesW(folder);
    if(flags==INVALID_FILE_ATTRIBUTES || !(flags&FILE_ATTRIBUTE_DIRECTORY) ||
        (flags&FILE_ATTRIBUTE_REPARSE_POINT)) return FALSE;
    return SetEnvironmentVariableW(L"DOTNET_BUNDLE_EXTRACT_BASE_DIR",folder) && probeTemp()==READY;
}

static int run(enum mode m)
{
    osError=childCode=0;
    int error=WRONG_FILE;
    HANDLE file=openImage(&error);
    if(file==INVALID_HANDLE_VALUE) return error;
    BOOL diag=(m==DIAGNOSE || m==CHECK);
    const WCHAR *args=diag?(compat?L" --safehouse-check-startup win-x64-compat":L" --safehouse-check-startup win-x64"):
        m==SAFE?L" --safe-mode":m==SOFTWARE?L" --software-rendering":L"";
    HANDLE ready=NULL;
    WCHAR id[33],name[80];
    if (FAILED(StringCchPrintfW(command,CAP,L"\"%ls\"%ls",imagePath,args))) {
        CloseHandle(file);
        return CONTROL_ERROR;
    }
    if (!diag) {
        if(!uniqueToken(id)) { CloseHandle(file); return CONTROL_ERROR; }
        StringCchPrintfW(name,80,PREFIX L"%ls",id);
        ready=CreateEventW(NULL,TRUE,FALSE,name);
        if(!ready || GetLastError()==ERROR_ALREADY_EXISTS || !SetEnvironmentVariableW(TOKEN,id)) {
            if(ready) CloseHandle(ready);
            CloseHandle(file);
            return CONTROL_ERROR;
        }
    } else SetEnvironmentVariableW(TOKEN,NULL);
    PROCESS_INFORMATION pi={0};
    STARTUPINFOW si={0};
    si.cb=sizeof(si);
    if (diag) { si.dwFlags=STARTF_USESHOWWINDOW; si.wShowWindow=SW_HIDE; }
    BOOL launched=CreateProcessW(imagePath,command,NULL,NULL,FALSE,0,NULL,root,&si,&pi);
    if(!launched) osError=GetLastError();
    SetEnvironmentVariableW(TOKEN,NULL);
    CloseHandle(file);
    if (!launched) {
        if(ready) CloseHandle(ready);
        return CREATE_ERROR;
    }
    CloseHandle(pi.hThread);
    HANDLE objects[]={pi.hProcess,ready};
    DWORD state=WaitForMultipleObjects(diag?1:2,objects,FALSE,60000);
    if (!diag && state==WAIT_OBJECT_0+1 && WaitForSingleObject(pi.hProcess,0)==WAIT_TIMEOUT) {
        error=READY;
    } else if(state==WAIT_TIMEOUT) {
        // No kill and no second launch while another process is still starting.
        error=STILL_STARTING;
    } else if((state!=WAIT_OBJECT_0 && state!=WAIT_OBJECT_0+1) || !GetExitCodeProcess(pi.hProcess,&childCode)) {
        osError=GetLastError(); error=WAIT_ERROR;
    } else if(childCode==0 && (diag || WaitForSingleObject(ready,0)==WAIT_OBJECT_0)) error=READY;
    else if(diag && childCode==41) error=WRONG_TARGET;
    else if(diag && childCode==42) error=SQLITE_ERROR;
    else if(childCode==28) error=28;
    else error=BEFORE_WINDOW;
    if(ready) CloseHandle(ready);
    CloseHandle(pi.hProcess);
    return error;
}
static const WCHAR *explain(int code)
{
    switch(code) {
    case READY: return TR("程序已通过无窗口启动检查。界面、游戏和账号仍需分别验证。",
        "Startup checks passed. This does not test a visible window, Steam or game files.");
    case 28: return TR("无法使用当前数据目录。请检查目录权限、磁盘空间和便携盘连接。原配置未被迁移。",
        "Check data folder permissions, free space and the portable drive. Settings were not moved.");
    case MISSING: return TR("同一文件夹里找不到 L4D2Mods.Desktop.exe。请完整解压程序包或修复安装。",
        "L4D2Mods.Desktop.exe is missing. Extract the full package or repair the installation.");
    case WRONG_FILE: return TR("主程序不是可识别的安全屋 3.6 或更新版 x64 程序。请核对来源和版本，勿混用旧文件。",
        "Expected a Safehouse 3.6 or newer x64 desktop host. Check the package and avoid mixing versions.");
    case WRONG_TARGET: return TR("主程序与运行目标标识不符，请重新安装对应版本。",
        "The program and its target do not match. Reinstall the matching package.");
    case SQLITE_ERROR: return TR("SQLite 索引组件自检失败。请重新解压完整包，或用同目录主程序尝试只读浏览。",
        "SQLite failed its self-test. Re-extract the full package or try browsing in the desktop app.");
    case NO_TEMP: case BAD_BUNDLE: return TR("无法写入临时解包位置。请检查 TEMP 和 DOTNET_BUNDLE_EXTRACT_BASE_DIR 的路径、权限和空间。",
        "The extraction folder is not writable. Check TEMP and DOTNET_BUNDLE_EXTRACT_BASE_DIR, permissions and space.");
    case STILL_STARTING: case WAIT_ERROR: return TR("尚未确认启动结果。程序可能仍在运行，请先检查现有窗口，避免重复启动。",
        "Startup has not been confirmed. Check for an existing window before trying again.");
    case BAD_ARGS: return TR("支持的参数：--safe-mode、--software-rendering、--diagnose、--check。请单独使用。",
        "Use one option: --safe-mode, --software-rendering, --diagnose or --check.");
    case CREATE_ERROR: return TR("Windows 无法打开主程序。请检查文件权限、文件是否被占用，以及系统的应用控制记录。",
        "Windows could not open the program. Check permissions, file locks and application control logs.");
    case BEFORE_WINDOW:
        if(childCode==0x80131506u || childCode==0xE0434352u) {
            if(childCode==0x80131506u && !compat)
                return TR("运行时启动异常。部分旧版 Windows 可能遇到 CET 兼容问题，仅凭此代码无法确定原因。请检查系统更新和 .NET 事件，确认后可另选官方兼容版。无需修改系统安全设置。",
                    "Runtime failure. Some older Windows builds have CET issues, but this code alone is inconclusive. Check updates and .NET events before choosing a compatibility build.");
            return TR("运行时在主窗口就绪前退出。请查看同一时间的 .NET Runtime 和应用程序错误记录。",
                "The runtime exited before the window was ready. Review the matching .NET Runtime and Application Error events.");
        }
        return TR("没有收到窗口就绪信号。请运行启动诊断，或尝试本次使用软件渲染。",
            "No window-ready signal. Try startup diagnostics or software rendering.");
    default: return TR("无法建立本次启动检查。可以直接打开同目录的主程序。","Could not prepare the startup check. You may open the adjacent desktop EXE directly.");
    }
}

static void details(WCHAR *message, size_t len, int status, int tmp)
{
    OSVERSIONINFOW os={0};
    os.dwOSVersionInfoSize=sizeof(os);
    GetVersionExW(&os);
    const WCHAR *flavor=version[0]?(compat?TR("旧系统兼容版","Compatibility"):TR("普通版","Standard")):TR("未识别","Unknown");
    StringCchPrintfW(message,len,L"%ls\n\nWindows %lu.%lu  ·  Build %lu\n%ls  %ls\n%ls  %ls\n%ls %d    EXE 0x%08lX    Win32 %lu",
        explain(status),os.dwMajorVersion,os.dwMinorVersion,os.dwBuildNumber,flavor,version,
        TR("解包位置","Extraction folder"),tmp==READY?TR("可写","Writable"):TR("请核对","Check access"),
        TR("启动检查","Startup check"),status,childCode,osError);
}

static int showFailure(int status, int tmp, enum mode m)
{
    WCHAR message[1536];
    details(message,ARRAYSIZE(message),status,tmp);
    BOOL uncertain=status==STILL_STARTING || status==WAIT_ERROR;
    BOOL usable=status==BEFORE_WINDOW || status==28 || status==SQLITE_ERROR || status==READY;
    TASKDIALOG_BUTTON buttons[4];
    UINT n=0;
    if (!localCache && !uncertain && (status==NO_TEMP || status==BAD_BUNDLE ||
        (tmp!=READY && status==BEFORE_WINDOW)))
        buttons[n++]=(TASKDIALOG_BUTTON){104,TR("改用本机用户缓存重试\n在 LocalAppData 创建 Safehouse.RuntimeCache，仅本次更改解包位置",
            "Retry with a local cache\nCreate Safehouse.RuntimeCache in LocalAppData for extraction. This launch only.")};
    if(!uncertain && usable && m!=SAFE)
        buttons[n++]=(TASKDIALOG_BUTTON){101,TR("打开安全模式\n跳过个人设置和自动扫描","Open safe mode\nSkip preferences and automatic scans")};
    if(!uncertain && usable && m!=SOFTWARE)
        buttons[n++]=(TASKDIALOG_BUTTON){102,TR("本次使用软件渲染\n保留原有图形设置","Use software rendering once\nKeep your graphics preferences")};
    if(!uncertain && usable && m!=DIAGNOSE)
        buttons[n++]=(TASKDIALOG_BUTTON){103,TR("运行启动诊断\n检查运行时与索引组件","Run diagnostics\nCheck the runtime and SQLite")};
    TASKDIALOGCONFIG config={0};
    config.cbSize=sizeof(config);
    config.dwFlags=TDF_ALLOW_DIALOG_CANCELLATION|TDF_USE_COMMAND_LINKS|TDF_SIZE_TO_CONTENT;
    config.dwCommonButtons=TDCBF_CLOSE_BUTTON;
    config.pszWindowTitle=APP_TITLE;
    config.pszMainIcon=status==READY?TD_INFORMATION_ICON:TD_WARNING_ICON;
    config.pszMainInstruction=status==READY?TR("启动检查通过","Startup checks passed"):
        (m==DIAGNOSE?TR("启动诊断发现问题","Startup check needs attention"):TR("未能确认安全屋正常启动","Safehouse startup could not be confirmed"));
    config.pszContent=message;
    config.cButtons=n;
    config.pButtons=buttons;
    config.nDefaultButton=IDCLOSE;
    int choice=IDCLOSE;
    if(FAILED(TaskDialogIndirect(&config,&choice,NULL,NULL))) {
        MessageBoxW(NULL,message,APP_TITLE,MB_OK|MB_ICONINFORMATION);
        return IDCLOSE;
    }
    return choice;
}

int WINAPI wWinMain(HINSTANCE instance,HINSTANCE previous,PWSTR raw,int display)
{
    (void)instance; (void)previous; (void)raw; (void)display;
    chinese=PRIMARYLANGID(GetUserDefaultUILanguage())==LANG_CHINESE;
    SetErrorMode(SEM_FAILCRITICALERRORS|SEM_NOOPENFILEERRORBOX);
    int count=0;
    LPWSTR *argv=CommandLineToArgvW(GetCommandLineW(),&count);
    if(!argv) return CONTROL_ERROR;
    enum mode m=NORMAL;
    if(count==2 && equal(argv[1],L"--safe-mode")) m=SAFE;
    else if(count==2 && equal(argv[1],L"--software-rendering")) m=SOFTWARE;
    else if(count==2 && equal(argv[1],L"--diagnose")) m=DIAGNOSE;
    else if(count==2 && equal(argv[1],L"--check")) m=CHECK;
    else if(count!=1) {LocalFree(argv); return BAD_ARGS;}
    LocalFree(argv);
    if(!locate()) return CONTROL_ERROR;
    for(;;) {
        int status=run(m);
        if (status==READY && m!=DIAGNOSE && m!=CHECK) return READY;
        int tmp=probeTemp();
        if (m==CHECK) return status==READY?tmp:status;
        if (tmp!=READY && status==READY) status=tmp;
        int choice=showFailure(status,tmp,m);
        if(choice==101) m=SAFE;
        else if(choice==102) m=SOFTWARE;
        else if(choice==103) m=DIAGNOSE;
        else if(choice==104) {
            if(!alternateExtraction()) {
                MessageBoxW(NULL,TR("本机缓存也不可用。请检查磁盘空间和目录权限。",
                    "Local cache unavailable. Check permissions and free space."),APP_TITLE,MB_OK|MB_ICONWARNING);
                return BAD_BUNDLE;
            }
            localCache=TRUE;
        }
        else return status;
    }
}
