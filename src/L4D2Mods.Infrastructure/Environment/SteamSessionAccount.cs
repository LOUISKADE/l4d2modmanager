using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using L4D2Mods.Core.Environment;
using Microsoft.Win32;

namespace L4D2Mods.Infrastructure.Environment;

/// <summary>
/// 只读核对当前 Windows 会话中运行的 Steam 客户端。该结果用于本机分组，
/// 不能证明 Steam 已联网，订阅与退订仍须通过 Steamworks 确认。
/// </summary>
[SupportedOSPlatform("windows")]
public static class SteamSessionAccount
{
    public static AccountScope Read(string? steamRoot) =>
        Read(steamRoot, ReadRegistration, ReadLiveImage);

    internal static AccountScope Read(string? steamRoot, Func<(int Pid, int ActiveUser)?> readRegistration,
        Func<int, string?> readLiveImage)
    {
        if (string.IsNullOrWhiteSpace(steamRoot) || !Path.IsPathFullyQualified(steamRoot))
            return AccountScope.Unknown("no-steam-root");

        try
        {
            if (readRegistration() is not { } before || before.Pid <= 0 || before.ActiveUser == 0)
                return AccountScope.Unknown("no-active-user");

            var image = readLiveImage(before.Pid);
            if (string.IsNullOrWhiteSpace(image) || !Path.IsPathFullyQualified(image) ||
                !string.Equals(Path.GetFullPath(image), Path.GetFullPath(Path.Combine(steamRoot, "steam.exe")),
                    StringComparison.OrdinalIgnoreCase))
                return AccountScope.Unknown("steam-client-unverified");

            // A login change can reuse the same Steam process. Do not cache one
            // observation or combine a user from one client with a different PID.
            if (readRegistration() != before) return AccountScope.Unknown("steam-session-changing");

            // REG_DWORD is returned as Int32, including for account IDs above Int32.MaxValue.
            var id = AccountScope.IndividualIdBase + unchecked((uint)before.ActiveUser);
            return new AccountScope
            {
                SteamId64 = id.ToString(CultureInfo.InvariantCulture),
                Confidence = AccountConfidence.Medium,
                IsActiveSession = true,
                Evidence = "steam-client-active-user",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or ArgumentException or InvalidOperationException or NotSupportedException or Win32Exception)
        {
            // Process exit, denied access or an unavailable key cannot authorize a fallback.
            return AccountScope.Unknown("steam-session-unavailable");
        }
    }

    private static (int Pid, int ActiveUser)? ReadRegistration()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess", writable: false);
        if (key is null || key.GetValue("pid", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not int pid ||
            key.GetValue("ActiveUser", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not int user)
            return null;
        return (pid, user);
    }

    private static string? ReadLiveImage(int pid)
    {
        using var client = Process.GetProcessById(pid);
        using var manager = Process.GetCurrentProcess();
        if (client.HasExited || client.SessionId != manager.SessionId) return null;
        using var module = client.MainModule;
        var path = module?.FileName;
        return client.HasExited ? null : path;
    }
}
