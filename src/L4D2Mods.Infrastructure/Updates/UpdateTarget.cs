namespace L4D2Mods.Infrastructure.Updates;

/// <summary>Closed set of signing identities. The archive never selects its own role or file.</summary>
public sealed class UpdateTarget
{
    internal static UpdateTarget Standard { get; } = new("win-x64");
    internal static UpdateTarget Compatibility { get; } = new("win-x64-compat");
    public static UpdateTarget Launcher { get; } = new("launcher-win-x64");

#if SAFEHOUSE_COMPAT
    public static UpdateTarget Current => Compatibility;
#else
    public static UpdateTarget Current => Standard;
#endif

    private UpdateTarget(string id) => Id = id;
    public string Id { get; }
    public bool IsCompatibility => this == Compatibility;
    internal string Repository => this == Launcher ? "LOUISKADE/l4d2modmanager-launcher" : "LOUISKADE/l4d2modmanager";
    internal string Payload => this == Launcher ? SignedUpdate.LauncherFile : SignedUpdate.ApplicationFile;
    internal long SizeLimit => this == Launcher ? 8L * 1024 * 1024 : SignedUpdate.MaximumSize;
    internal string StagedFile => this == Launcher ? "launcher-candidate.exe" : "candidate.exe";

    public string FileName(string version) => this == Launcher
        ? $"SafehouseLauncher-Update-v{version}-win-x64.zip"
        : $"L4D2ModManager-Update-v{version}-{Id}.zip";
}
