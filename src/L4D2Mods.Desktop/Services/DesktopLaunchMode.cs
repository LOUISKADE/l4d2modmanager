namespace L4D2Mods.Desktop.Services;

internal enum DesktopLaunchMode
{
    Normal, Software, Safe, StartupCheck, UpdateHelper, UpdateBoot, Invalid,
}

internal static class DesktopLaunch
{
    internal const string StartupCheck = "--safehouse-check-startup";
    internal const string SafeMode = "--safe-mode";
    internal const string SoftwareRendering = "--software-rendering";

    internal static DesktopLaunchMode Parse(string[] args)
    {
        // Never strip display switches and forward a modified command to a helper.
        // Health checks and update handoffs must receive their original argument list.
        var first = args.FirstOrDefault();
        if (first == StartupCheck) return DesktopLaunchMode.StartupCheck;
        if (args.Any(a => a.Equals("--check", StringComparison.OrdinalIgnoreCase)
                       || a.Equals("--diagnose", StringComparison.OrdinalIgnoreCase)))
            return DesktopLaunchMode.Invalid;
        var safe = args.Contains(SafeMode, StringComparer.OrdinalIgnoreCase);
        var software = args.Contains(SoftwareRendering, StringComparer.OrdinalIgnoreCase);
        if (safe || software)
        {
            if (args.Length != (safe ? 1 : 0) + (software ? 1 : 0)) return DesktopLaunchMode.Invalid;
            return safe ? DesktopLaunchMode.Safe : DesktopLaunchMode.Software;
        }
        if (args.Any(a => a.StartsWith(SafeMode + "=", StringComparison.OrdinalIgnoreCase)
                       || a.StartsWith(SoftwareRendering + "=", StringComparison.OrdinalIgnoreCase)))
            return DesktopLaunchMode.Invalid;
        return first switch
        {
            AppUpdateInstaller.ApplyCommand => DesktopLaunchMode.UpdateHelper,
            AppUpdateInstaller.BootCommand or AppUpdateInstaller.RollbackCommand => DesktopLaunchMode.UpdateBoot,
            _ => DesktopLaunchMode.Normal,
        };
    }
}
