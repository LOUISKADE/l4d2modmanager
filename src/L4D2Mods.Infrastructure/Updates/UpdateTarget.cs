namespace L4D2Mods.Infrastructure.Updates;

/// <summary>One build target binds the feed name, download path and signed payload.
/// A renamed archive must never switch the installed host's startup requirements.</summary>
public sealed class UpdateTarget
{
    internal static UpdateTarget Standard { get; } = new("win-x64");
    internal static UpdateTarget Compatibility { get; } = new("win-x64-compat");

#if SAFEHOUSE_COMPAT
    public static UpdateTarget Current => Compatibility;
#else
    public static UpdateTarget Current => Standard;
#endif

    private UpdateTarget(string id) => Id = id;
    public string Id { get; }
    public bool IsCompatibility => this == Compatibility;
    public string FileName(string version) => $"L4D2ModManager-Update-v{version}-{Id}.zip";
}
