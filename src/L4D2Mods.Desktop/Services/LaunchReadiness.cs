using System.Security;

namespace L4D2Mods.Desktop.Services;

/// <summary>Signal only after a usable top-level window has rendered. Optional for direct EXE launches.</summary>
internal static class LaunchReadiness
{
    private const string Variable = "SAFEHOUSE_READY_TOKEN";

    internal static bool IsObserved()
    {
        using var ready = Open(clearToken: false);
        return ready is not null;
    }

    internal static void Notify()
    {
        using var ready = Open(clearToken: true);
        ready?.Set();
    }

    private static EventWaitHandle? Open(bool clearToken)
    {
        var token = System.Environment.GetEnvironmentVariable(Variable);
        if (token is null) return null;
        if (clearToken) System.Environment.SetEnvironmentVariable(Variable, null);
        if (token.Length != 32 || !token.All(char.IsAsciiHexDigit)) return null;
        try
        {
            return EventWaitHandle.OpenExisting(@"Local\Safehouse.Ready." + token);
        }
        catch (Exception error) when (error is WaitHandleCannotBeOpenedException or
            UnauthorizedAccessException or SecurityException or System.IO.IOException)
        {
            // The optional launcher may already have exited. Do not interrupt normal startup.
            return null;
        }
    }
}
