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
#include "launcher_policy.h"

#define CAP 32768
#define TR(zh,en) (chinese ? L##zh : L##en)
#define NAME L"L4D2Mods.Desktop.exe"
#define PREFIX_READY L"Local\\Safehouse.Ready."
#define PREFIX_MANAGED L"Local\\Safehouse.Managed."
#define TOKEN L"SAFEHOUSE_READY_TOKEN"
#define APP_TITLE L"Safehouse  ·  L4D2 MOD Manager"

static BOOL chinese, compat, localCache, managedReached;
static WCHAR root[CAP], imagePath[CAP], version[80], command[CAP], scratchPath[CAP];
static DWORD osError, childCode;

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

static BOOL siblingExists(const WCHAR *leaf)
{
    WCHAR candidate[CAP];
    if (FAILED(StringCchPrintfW(candidate,CAP,L"%ls%ls",root,leaf))) return FALSE;
    return GetFileAttributesW(candidate) != INVALID_FILE_ATTRIBUTES;
}

static enum install_kind detectInstallKind(void)
{
    if (siblingExists(L"unins000.exe")) return INSTALL_REGISTERED;
    if (siblingExists(L"portable_data")) return INSTALL_PORTABLE;
    return INSTALL_STANDALONE;
}

static enum storage_kind detectStorageKind(void)
{
    if (has_storage_override(_wgetenv(L"L4D2MODS_DATA_DIR"))) return STORAGE_ENV_OVERRIDE;
    if (siblingExists(L"portable_data")) return STORAGE_PORTABLE;
    return STORAGE_LOCALAPPDATA;
}

static const WCHAR *storageLabel(enum storage_kind kind)
{
    switch (kind) {
    case STORAGE_ENV_OVERRIDE: return L"L4D2MODS_DATA_DIR";
    case STORAGE_PORTABLE: return L"portable_data";
    default: return L"LocalAppData\\L4D2ModManager";
    }
}

static const WCHAR *installLabel(enum install_kind kind)
{
    switch (kind) {
    case INSTALL_REGISTERED: return TR("安装版","Installed");
    case INSTALL_PORTABLE: return TR("便携版","Portable");
    default: return TR("独立程序","Standalone");
    }
}

static void readOsBuildString(WCHAR *buf, size_t len)
{
    OSVERSIONINFOW os={0};
    os.dwOSVersionInfoSize=sizeof(os);
    GetVersionExW(&os);
    DWORD ubr = 0, ubrSize = sizeof(ubr);
    LONG rc = RegGetValueW(
        HKEY_LOCAL_MACHINE,
        L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion",
        L"UBR",
        RRF_RT_REG_DWORD,
        NULL,
        &ubr,
        &ubrSize);
    if (rc == ERROR_SUCCESS) {
        StringCchPrintfW(buf, len, L"Windows %lu.%lu  ·  Build %lu.%lu",
            os.dwMajorVersion, os.dwMinorVersion, os.dwBuildNumber, ubr);
    } else {
        StringCchPrintfW(buf, len, L"Windows %lu.%lu  ·  Build %lu",
            os.dwMajorVersion, os.dwMinorVersion, os.dwBuildNumber);
    }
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
        BOOL candidateCompat=equal(value[1],L"L4D2Mods.Desktop (Compatibility)");
        if (!candidateCompat && !equal(value[1],L"L4D2Mods.Desktop")) goto finish;
        // Versions earlier than 3.5.3 do not speak the readiness protocol.
        int major=0, minor=0, patch=0;
        if (swscanf(value[2],L"%d.%d.%d",&major,&minor,&patch)!=3 ||
            major<3 || (major==3 && (minor<5 || (minor==5 && patch<3)))) goto finish;
        if (FAILED(StringCchCopyW(version,ARRAYSIZE(version),value[2]))) {
            version[0]=0;
            goto finish;
        }
        compat=candidateCompat;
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

static BOOL probeDirectoryWritable(const WCHAR *dirPath, size_t dirLen)
{
    WCHAR id[33];
    if (!uniqueToken(id)) return FALSE;
    WCHAR probePath[CAP];
    if (FAILED(StringCchCopyW(probePath, CAP, dirPath))) return FALSE;
    size_t n = dirLen;
    if (n == 0 || n >= CAP - 64) return FALSE;
    if (probePath[n-1] != L'\\' && probePath[n-1] != L'/') {
        probePath[n++] = L'\\';
        probePath[n] = 0;
    }
    if (FAILED(StringCchPrintfW(probePath + n, CAP - n, L"Safehouse-%ls.tmp", id))) return FALSE;
    HANDLE probe = CreateFileW(probePath, GENERIC_WRITE | DELETE, 0, NULL, CREATE_NEW,
                               FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, NULL);
    if (probe == INVALID_HANDLE_VALUE) return FALSE;
    DWORD written = 0;
    BOOL ok = WriteFile(probe, "OK", 2, &written, NULL) && written == 2;
    CloseHandle(probe);
    return ok;
}

// Check the configured extraction root without touching any user's actual database.
// Also catch an occupied or reparse-point .net / L4D2Mods.Desktop child directory.
// Failure here can still be benign when a warm cache already exists.
static int probeTemp(void)
{
    DWORD n = GetEnvironmentVariableW(L"DOTNET_BUNDLE_EXTRACT_BASE_DIR", scratchPath, CAP);
    BOOL custom = n != 0;
    if (!custom) n = GetTempPathW(CAP, scratchPath);
    int reason = custom ? BAD_BUNDLE : NO_TEMP;
    if (!n || n >= CAP - 64) return reason;
    if (custom && !(n >= 3 && scratchPath[1] == L':' && scratchPath[2] == L'\\') &&
        !(scratchPath[0] == L'\\' && scratchPath[1] == L'\\')) return reason;
    if (!probeDirectoryWritable(scratchPath, n)) return reason;

    // Mirror CoreHost's first-level child directory check (.net under TEMP, app name under base).
    const WCHAR *childName = custom ? L"L4D2Mods.Desktop" : L".net";
    WCHAR childPath[CAP];
    if (FAILED(StringCchCopyW(childPath, CAP, scratchPath))) return CONTROL_ERROR;
    size_t len = n;
    if (childPath[len-1] != L'\\' && childPath[len-1] != L'/') {
        childPath[len++] = L'\\';
        childPath[len] = 0;
    }
    if (FAILED(StringCchCatW(childPath, CAP, childName))) return CONTROL_ERROR;
    DWORD attr = GetFileAttributesW(childPath);
    if (attr != INVALID_FILE_ATTRIBUTES) {
        if (!(attr & FILE_ATTRIBUTE_DIRECTORY) || (attr & FILE_ATTRIBUTE_REPARSE_POINT)) {
            return reason;
        }
        size_t childLen = wcslen(childPath);
        if (!probeDirectoryWritable(childPath, childLen)) return reason;
    }
    return READY;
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
    compat=managedReached=FALSE;
    version[0]=0;
    int error=WRONG_FILE;
    HANDLE file=openImage(&error);
    if(file==INVALID_HANDLE_VALUE) return error;
    BOOL diag=(m==DIAGNOSE || m==CHECK);
    const WCHAR *args=diag?(compat?L" --safehouse-check-startup win-x64-compat":L" --safehouse-check-startup win-x64"):
        m==SAFE?L" --safe-mode":m==SOFTWARE?L" --software-rendering":L"";
    HANDLE ready=NULL, managed=NULL;
    WCHAR id[33], readyName[80], managedName[80];
    if (FAILED(StringCchPrintfW(command,CAP,L"\"%ls\"%ls",imagePath,args))) {
        CloseHandle(file);
        return CONTROL_ERROR;
    }
    // Interactive diagnostics need managed-entry evidence. The scripted --check
    // contract deliberately has no readiness token.
    if (m != CHECK) {
        if(!uniqueToken(id)) { CloseHandle(file); return CONTROL_ERROR; }
        StringCchPrintfW(readyName,ARRAYSIZE(readyName),PREFIX_READY L"%ls",id);
        StringCchPrintfW(managedName,ARRAYSIZE(managedName),PREFIX_MANAGED L"%ls",id);
        ready=CreateEventW(NULL,TRUE,FALSE,readyName);
        if(!ready || GetLastError()==ERROR_ALREADY_EXISTS) {
            if(ready) CloseHandle(ready);
            CloseHandle(file);
            return CONTROL_ERROR;
        }
        managed=CreateEventW(NULL,TRUE,FALSE,managedName);
        if(!managed || GetLastError()==ERROR_ALREADY_EXISTS || !SetEnvironmentVariableW(TOKEN,id)) {
            if(managed) CloseHandle(managed);
            CloseHandle(ready);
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
        if(managed) CloseHandle(managed);
        if(ready) CloseHandle(ready);
        return CREATE_ERROR;
    }
    CloseHandle(pi.hThread);
    HANDLE objects[]={pi.hProcess,ready};
    DWORD state=WaitForMultipleObjects(diag?1:2,objects,FALSE,60000);
    if (managed && WaitForSingleObject(managed,0)==WAIT_OBJECT_0) managedReached=TRUE;
    if (!diag && state==WAIT_OBJECT_0+1 && WaitForSingleObject(pi.hProcess,0)==WAIT_TIMEOUT) {
        error=READY;
    } else if(state==WAIT_TIMEOUT) {
        // No kill and no second launch while another process is still starting.
        error=STILL_STARTING;
    } else if((state!=WAIT_OBJECT_0 && state!=WAIT_OBJECT_0+1) || !GetExitCodeProcess(pi.hProcess,&childCode)) {
        osError=GetLastError(); error=WAIT_ERROR;
    } else if(childCode==0 && (diag || WaitForSingleObject(ready,0)==WAIT_OBJECT_0)) error=READY;
    else if(diag && childCode==WRONG_TARGET) error=WRONG_TARGET;
    else if(diag && childCode==SQLITE_ERROR) error=SQLITE_ERROR;
    else if(childCode==EXIT_STORAGE_UNAVAILABLE) error=EXIT_STORAGE_UNAVAILABLE;
    else if(childCode==EXIT_UI_BEFORE_FRAME) error=EXIT_UI_BEFORE_FRAME;
    else error=BEFORE_WINDOW;
    if(managed) CloseHandle(managed);
    if(ready) CloseHandle(ready);
    CloseHandle(pi.hProcess);
    return error;
}

static const WCHAR *explainPlan(const LauncherContext *ctx, const LauncherPlan *plan)
{
    switch(plan->kind) {
    case FAIL_NONE:
        return TR("程序已通过无窗口启动检查。界面、游戏和账号仍需分别验证。",
            "Startup checks passed. This does not test a visible window, Steam or game files.");
    case FAIL_EXTRACTION:
        return TR("单文件程序解包失败。可能是解包根目录或其子目录权限不足、被同名文件占用、防护软件拦截、空间不足或程序包损坏。你可以尝试本次改用本机用户缓存解包（不修改系统环境变量和原配置），但不保证一定能解决包损坏或空间不足。",
            "Single-file bundle extraction failed. The extraction folder or a subdirectory may be blocked, occupied by a file, quarantined, out of space, or the package may be damaged. You can retry with a private LocalAppData cache for this launch only.");
    case FAIL_STORAGE:
        if (ctx->storageKind == STORAGE_ENV_OVERRIDE)
            return TR("无法使用自定义数据目录（L4D2MODS_DATA_DIR）。请检查环境变量路径、磁盘空间与读写权限。原配置未被迁移。你也可以先打开只读安全模式。",
                "Cannot access the custom data folder (L4D2MODS_DATA_DIR). Check the path, free space and permissions. Settings were not moved. You may open read-only safe mode.");
        if (ctx->storageKind == STORAGE_PORTABLE)
            return TR("无法使用便携数据目录（portable_data）。请检查权限、磁盘空间或移动盘连接。原配置未被迁移。你也可以先打开只读安全模式。",
                "Cannot access the portable data folder (portable_data). Check permissions, free space or drive connection. Settings were not moved. You may open read-only safe mode.");
        return TR("无法使用默认数据目录（LocalAppData\\L4D2ModManager）。请检查权限和磁盘空间。原配置未被迁移。你也可以先打开只读安全模式。",
            "Cannot access the default data folder (LocalAppData\\L4D2ModManager). Check permissions and free space. Settings were not moved. You may open read-only safe mode.");
    case FAIL_UI_BEFORE_FRAME:
        return TR("程序在主窗口首次渲染前遇到界面异常，详细堆栈已尝试写入 ui-unhandled.log。可先尝试安全模式或本次软件渲染，或复制诊断摘要反馈。",
            "An unhandled UI error occurred before the first frame. Details were logged to ui-unhandled.log if writable. Try safe mode, software rendering once, or copy the diagnostic summary.");
    case FAIL_UNCERTAIN:
        return TR("尚未确认启动结果。程序可能仍在运行，请先检查现有窗口或任务管理器，避免重复启动。",
            "Startup has not been confirmed. The app may still be running. Check for an existing window before trying again.");
    case FAIL_MISSING_OR_INVALID:
        return ctx->status == MISSING
            ? TR("同一文件夹里找不到 L4D2Mods.Desktop.exe。请完整解压程序包或修复安装。",
                "L4D2Mods.Desktop.exe is missing. Extract the full package or repair the installation.")
            : TR("主程序不是可识别的安全屋 3.5.3 或更新版 x64 程序。请核对来源和版本，勿混用旧文件。",
                "Expected a Safehouse 3.5.3 or newer x64 desktop host. Check the package and avoid mixing versions.");
    case FAIL_WRONG_TARGET:
        return TR("主程序与运行目标标识不符，请重新安装对应版本。",
            "The program and its target do not match. Reinstall the matching package.");
    case FAIL_SQLITE:
        return TR("SQLite 索引组件自检失败。请重新解压完整包，或直接打开主程序进入只读浏览。",
            "SQLite failed its self-test. Re-extract the full package or open the desktop app directly for read-only browsing.");
    case FAIL_BAD_ARGS:
        return TR("支持的参数：--safe-mode、--software-rendering、--diagnose、--check。请单独使用。",
            "Use one option: --safe-mode, --software-rendering, --diagnose or --check.");
    case FAIL_CREATE_ERROR:
        return TR("Windows 无法打开主程序。请检查文件权限、文件是否被占用，以及系统的应用控制记录。",
            "Windows could not open the program. Check permissions, file locks and application control logs.");
    case FAIL_PRE_MANAGED_CET_SUSPECT:
        return TR("运行时在进入管理器界面前退出（0x80131506）。部分旧版 Windows 可能遇到 CET 硬件栈保护兼容问题，但单凭退出码无法确诊。建议先检查 Windows 更新和事件查看器（Application Error 1000 / .NET Runtime 1023），或点击下方查看兼容版切换步骤。无需修改系统安全设置。",
            "The runtime exited before managed startup (0x80131506). Some older Windows builds hit a CET compatibility issue, but this code alone is inconclusive. Check Windows Update and Event Viewer (Application Error 1000 / .NET Runtime 1023), or view compatibility switch steps below.");
    case FAIL_PRE_MANAGED_COMPAT_EXIT:
        return TR("当前已是旧系统兼容版，但运行时仍在进入管理器界面前退出（0x80131506）。请查看同一时间的 .NET Runtime 1023 和 Application Error 1000 事件，并复制诊断摘要以便定位。",
            "Already running the compatibility build, yet the runtime exited before managed startup (0x80131506). Review the matching .NET Runtime 1023 and Application Error 1000 events and copy the summary.");
    case FAIL_PRE_MANAGED_MISSING_DEP:
        return TR("缺少或不匹配的系统运行组件，程序未能进入托管启动。请重新解压完整 x64 程序包或修复安装。",
            "A required runtime or system dependency is missing or mismatched. Re-extract the full x64 package or repair the installation.");
    case FAIL_PRE_MANAGED_UNKNOWN:
        return TR("主程序在进入管理器托管代码前退出，未能确定具体原因。请核对解包位置、Windows 更新及事件查看器记录。",
            "The desktop host exited before managed startup. Check the extraction folder, Windows Update and Event Viewer logs.");
    case FAIL_POST_MANAGED_EXIT:
        if (ctx->mode == DIAGNOSE || ctx->mode == CHECK)
            return TR("无窗口检查在托管启动阶段退出。可尝试安全模式并查看 .NET 运行时记录。",
                "The headless check exited during managed startup. Try safe mode and check the .NET runtime log.");
        return TR("程序已进入托管代码，但主窗口未完成首次渲染便退出。可尝试安全模式、本次软件渲染，或运行启动诊断。",
            "The app reached managed startup but exited before rendering its first frame. Try safe mode, software rendering once, or startup diagnostics.");
    default:
        return TR("无法建立本次启动检查。可以直接打开同目录的主程序。",
            "Could not prepare the startup check. You may open the adjacent desktop EXE directly.");
    }
}

static void buildSummary(WCHAR *buf, size_t len, const LauncherContext *ctx, BOOL includeExplanation, const LauncherPlan *plan)
{
    WCHAR osLine[128];
    readOsBuildString(osLine, ARRAYSIZE(osLine));
    const WCHAR *flavor = version[0] ? (compat ? TR("旧系统兼容版","Compatibility") : TR("普通版","Standard")) : TR("未识别","Unknown");
    const WCHAR *phaseText = (ctx->mode == DIAGNOSE || ctx->mode == CHECK)
        ? (ctx->managedReached ? TR("无窗口检查 · 已进入托管代码","headless-check / managed") : TR("无窗口检查","headless-check"))
        : (ctx->managedReached ? TR("已进入托管代码","post-managed") : TR("进入托管代码前","pre-managed"));
    const WCHAR *probeText = ctx->tmpStatus == READY
        ? TR("根目录已测可写（下层子目录以实际解包为准）","Root writable (subdirectories verified at extract time)")
        : TR("请核对权限或占用","Check access or blocking file");
    if (includeExplanation && plan) {
        StringCchPrintfW(buf, len,
            L"%ls\n\n%ls\n%ls  %ls  ·  %ls\n%ls  %ls\n%ls  %ls\n%ls  %ls\n%ls %d    EXE 0x%08lX    Win32 %lu",
            explainPlan(ctx, plan),
            osLine,
            flavor, version, installLabel(ctx->installKind),
            TR("数据模式","Storage mode"), storageLabel(ctx->storageKind),
            TR("启动阶段","Stage"), phaseText,
            TR("解包位置","Extraction folder"), probeText,
            TR("启动检查","Startup check"), ctx->status, ctx->childCode, ctx->osError);
    } else {
        StringCchPrintfW(buf, len,
            L"Safehouse Launcher Summary\r\n%ls\r\nHost: %ls %ls (%ls)\r\nStorage: %ls\r\nStage: %ls\r\nExtraction probe: %ls\r\nCheck: %d  EXE: 0x%08lX  Win32: %lu\r\n",
            osLine,
            compat ? L"win-x64-compat" : L"win-x64",
            version[0] ? version : L"unknown",
            ctx->installKind == INSTALL_REGISTERED ? L"installed" : ctx->installKind == INSTALL_PORTABLE ? L"portable" : L"standalone",
            storageLabel(ctx->storageKind),
            (ctx->mode == DIAGNOSE || ctx->mode == CHECK)
                ? (ctx->managedReached ? L"headless-check / managed" : L"headless-check")
                : (ctx->managedReached ? L"post-managed" : L"pre-managed"),
            ctx->tmpStatus == READY ? L"root-writable" : L"probe-failed",
            ctx->status, ctx->childCode, ctx->osError);
    }
}

static BOOL copyTextToClipboard(const WCHAR *text)
{
    size_t chars = wcslen(text) + 1;
    size_t bytes = chars * sizeof(WCHAR);
    HGLOBAL mem = GlobalAlloc(GMEM_MOVEABLE, bytes);
    if (!mem) return FALSE;
    void *dst = GlobalLock(mem);
    if (!dst) { GlobalFree(mem); return FALSE; }
    memcpy(dst, text, bytes);
    GlobalUnlock(mem);
    if (!OpenClipboard(NULL)) { GlobalFree(mem); return FALSE; }
    EmptyClipboard();
    if (!SetClipboardData(CF_UNICODETEXT, mem)) {
        CloseClipboard();
        GlobalFree(mem);
        return FALSE;
    }
    CloseClipboard();
    return TRUE;
}

static void showCompatibilityGuide(const LauncherContext *ctx)
{
    const WCHAR *body = ctx->installKind == INSTALL_PORTABLE
        ? TR(
            "1. 优先检查 Windows 更新，并在事件查看器中核对同一时间的 Application Error 1000 与 .NET Runtime 1023。无需修改系统全局安全策略。\n\n"
            "2. 确认需要切换时，下载官方兼容版（win-x64-compat）完整便携包并解压到新目录，勿混放不同版本的 EXE。\n\n"
            "3. 将原目录中的 portable_data 完整保留或复制到新目录同级，再双击新目录的 SafehouseLauncher.exe 启动。方案、草稿、备份与 MOD 均保留。\n\n"
            "4. 兼容版仅不对本程序请求默认 CET 硬件栈保护。日后系统更新完毕，可随时换回普通版（win-x64）。",
            "1. Check Windows Update first and review Application Error 1000 and .NET Runtime 1023 in Event Viewer. Do not change system-wide security settings.\n\n"
            "2. If needed, extract the official compatibility portable package (win-x64-compat) into a new folder. Do not mix EXEs from different builds.\n\n"
            "3. Keep or copy your existing portable_data next to the new SafehouseLauncher.exe. Profiles, drafts, backups and MODs remain intact.\n\n"
            "4. The compatibility build only opts this app out of default CET shadow-stack enforcement. Switch back to win-x64 after updating Windows.")
        : TR(
            "1. 优先检查 Windows 更新，并在事件查看器中核对同一时间的 Application Error 1000 与 .NET Runtime 1023。无需修改系统全局安全策略。\n\n"
            "2. 确认需要切换时，下载官方完整安装器（二合一或兼容版），安装到当前原目录。\n\n"
            "3. 在“选择启动版本”页改选“旧系统兼容版”，确认保护差异提示后完成安装。原有的方案、草稿、备份与 MOD 均会保留。\n\n"
            "4. 兼容版仅不对本程序请求默认 CET 硬件栈保护。日后系统更新完毕，重新运行官方安装器选回“普通版”即可恢复保护。",
            "1. Check Windows Update first and review Application Error 1000 and .NET Runtime 1023 in Event Viewer. Do not change system-wide security settings.\n\n"
            "2. If needed, run the official full installer (combined or compatibility) over the existing installation directory.\n\n"
            "3. On the build selection page, choose the Compatibility build and confirm the protection notice. Profiles, drafts, backups and MODs are preserved.\n\n"
            "4. The compatibility build only opts this app out of default CET shadow-stack enforcement. Re-run the installer and select Standard after updating Windows.");

    TASKDIALOGCONFIG cfg = {0};
    cfg.cbSize = sizeof(cfg);
    cfg.dwFlags = TDF_ALLOW_DIALOG_CANCELLATION | TDF_SIZE_TO_CONTENT;
    cfg.dwCommonButtons = TDCBF_OK_BUTTON;
    cfg.pszWindowTitle = APP_TITLE;
    cfg.pszMainIcon = TD_INFORMATION_ICON;
    cfg.pszMainInstruction = TR("系统更新与兼容版切换步骤", "Windows Update & Compatibility Switch Guide");
    cfg.pszContent = body;
    if (FAILED(TaskDialogIndirect(&cfg, NULL, NULL, NULL))) {
        MessageBoxW(NULL, body, APP_TITLE, MB_OK | MB_ICONINFORMATION);
    }
}

static int showFailure(const LauncherContext *ctx, const LauncherPlan *plan)
{
    WCHAR message[2048];
    buildSummary(message, ARRAYSIZE(message), ctx, TRUE, plan);
    TASKDIALOG_BUTTON buttons[MAX_LAUNCHER_ACTIONS];
    UINT n = 0;
    for (UINT i = 0; i < plan->actionCount; i++) {
        switch (plan->actions[i]) {
        case ACT_ALT_CACHE:
            buttons[n++] = (TASKDIALOG_BUTTON){ACT_ALT_CACHE, TR("改用本机用户缓存重试\n在 LocalAppData 创建 Safehouse.RuntimeCache，仅本次更改解包位置",
                "Retry with a local cache\nCreate Safehouse.RuntimeCache in LocalAppData for extraction. This launch only.")};
            break;
        case ACT_COMPAT_GUIDE:
            buttons[n++] = (TASKDIALOG_BUTTON){ACT_COMPAT_GUIDE, TR("查看兼容版切换步骤\n说明安装版/便携版换版与切回方法",
                "View compatibility switch steps\nHow to switch builds and switch back")};
            break;
        case ACT_SAFE_MODE:
            buttons[n++] = (TASKDIALOG_BUTTON){ACT_SAFE_MODE, TR("打开安全模式\n跳过个人设置和自动扫描，支持只读诊断",
                "Open safe mode\nSkip preferences and automatic scans for read-only diagnostics")};
            break;
        case ACT_SOFTWARE:
            buttons[n++] = (TASKDIALOG_BUTTON){ACT_SOFTWARE, TR("本次使用软件渲染\n保留原有图形设置",
                "Use software rendering once\nKeep your graphics preferences")};
            break;
        case ACT_DIAGNOSE:
            buttons[n++] = (TASKDIALOG_BUTTON){ACT_DIAGNOSE, TR("运行启动诊断\n检查运行时与索引组件",
                "Run diagnostics\nCheck the runtime and SQLite")};
            break;
        case ACT_COPY_DIAG:
            buttons[n++] = (TASKDIALOG_BUTTON){ACT_COPY_DIAG, TR("复制诊断摘要\n不含用户名、个人路径或账号信息",
                "Copy diagnostic summary\nExcludes usernames, paths and account data")};
            break;
        default: break;
        }
    }
    TASKDIALOGCONFIG config={0};
    config.cbSize=sizeof(config);
    config.dwFlags=TDF_ALLOW_DIALOG_CANCELLATION|TDF_USE_COMMAND_LINKS|TDF_SIZE_TO_CONTENT;
    config.dwCommonButtons=TDCBF_CLOSE_BUTTON;
    config.pszWindowTitle=APP_TITLE;
    config.pszMainIcon=ctx->status==READY?TD_INFORMATION_ICON:TD_WARNING_ICON;
    config.pszMainInstruction=ctx->status==READY?TR("启动检查通过","Startup checks passed"):
        (ctx->mode==DIAGNOSE?TR("启动诊断发现问题","Startup check needs attention"):TR("未能确认安全屋正常启动","Safehouse startup could not be confirmed"));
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
        if (m==CHECK) {
            if (status==READY) return tmp;
            if (status==BEFORE_WINDOW && !managedReached && isExtractionExitCode(childCode)) {
                WCHAR checkCustom[4];
                return tmp!=READY ? tmp : (GetEnvironmentVariableW(L"DOTNET_BUNDLE_EXTRACT_BASE_DIR", checkCustom, ARRAYSIZE(checkCustom)) > 0 ? BAD_BUNDLE : NO_TEMP);
            }
            return status;
        }
        if (tmp!=READY && status==READY) status=tmp;
        LauncherContext ctx = {
            .mode = m,
            .status = status,
            .childCode = childCode,
            .osError = osError,
            .tmpStatus = tmp,
            .managedReached = managedReached,
            .compat = compat,
            .localCache = localCache,
            .installKind = detectInstallKind(),
            .storageKind = detectStorageKind()
        };
        LauncherPlan plan = buildLauncherPlan(&ctx);
        for (;;) {
            int choice = showFailure(&ctx, &plan);
            if (choice == ACT_COMPAT_GUIDE) {
                showCompatibilityGuide(&ctx);
                continue;
            }
            if (choice == ACT_COPY_DIAG) {
                WCHAR summary[1024];
                buildSummary(summary, ARRAYSIZE(summary), &ctx, FALSE, &plan);
                if (copyTextToClipboard(summary)) {
                    MessageBoxW(NULL, TR("已复制脱敏诊断摘要到剪贴板。", "Sanitized diagnostic summary copied to clipboard."), APP_TITLE, MB_OK | MB_ICONINFORMATION);
                } else {
                    MessageBoxW(NULL, TR("剪贴板暂不可用，请手动记录窗口中的信息。", "Clipboard unavailable. Please note the details shown in the dialog."), APP_TITLE, MB_OK | MB_ICONWARNING);
                }
                continue;
            }
            if (choice == ACT_SAFE_MODE) { m = SAFE; break; }
            if (choice == ACT_SOFTWARE) { m = SOFTWARE; break; }
            if (choice == ACT_DIAGNOSE) { m = DIAGNOSE; break; }
            if (choice == ACT_ALT_CACHE) {
                if (!alternateExtraction()) {
                    MessageBoxW(NULL, TR("本机缓存也不可用。请检查磁盘空间和目录权限。",
                        "Local cache unavailable. Check permissions and free space."), APP_TITLE, MB_OK | MB_ICONWARNING);
                    return BAD_BUNDLE;
                }
                localCache = TRUE;
                break;
            }
            return status;
        }
    }
}
