using System.Security;

namespace L4D2Mods.Desktop.Services;

/// <summary>Signal startup stages to the optional native launcher. Optional for direct EXE launches.</summary>
internal static class LaunchReadiness
{
    private const string Variable = "SAFEHOUSE_READY_TOKEN";
    internal const string ManagedPrefix = @"Local\Safehouse.Managed.";
    internal const string ReadyPrefix = @"Local\Safehouse.Ready.";

    internal static bool IsObserved()
    {
        using var ready = Open(ReadyPrefix, clearToken: false);
        return ready is not null;
    }

    /// <summary>Signals that managed WPF startup has begun without consuming the ready token.</summary>
    internal static void NotifyManagedEntered()
    {
        using var managed = Open(ManagedPrefix, clearToken: false);
        managed?.Set();
    }

    internal static void Notify()
    {
        using var ready = Open(ReadyPrefix, clearToken: true);
        ready?.Set();
    }

    private static EventWaitHandle? Open(string prefix, bool clearToken)
    {
        var token = System.Environment.GetEnvironmentVariable(Variable);
        if (token is null) return null;
        if (clearToken) System.Environment.SetEnvironmentVariable(Variable, null);
        if (token.Length != 32 || !token.All(char.IsAsciiHexDigit)) return null;
        try
        {
            return EventWaitHandle.OpenExisting(prefix + token);
        }
        catch (Exception error) when (error is WaitHandleCannotBeOpenedException or
            UnauthorizedAccessException or SecurityException or System.IO.IOException)
        {
            // The optional launcher may already have exited. Do not interrupt normal startup.
            return null;
        }
    }
}
