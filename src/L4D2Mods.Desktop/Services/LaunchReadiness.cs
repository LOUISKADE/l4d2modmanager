using System.Security;

namespace L4D2Mods.Desktop.Services;

/// <summary>Signal only after a usable top-level window has rendered. Optional for direct EXE launches.</summary>
internal static class LaunchReadiness
{
    private const string Variable = "SAFEHOUSE_READY_TOKEN";

    internal static void Notify()
    {
        var token = System.Environment.GetEnvironmentVariable(Variable);
        if (token is null) return;
        System.Environment.SetEnvironmentVariable(Variable, null);
        if (token.Length != 32 || !token.All(char.IsAsciiHexDigit)) return;
        try
        {
            using var ready = EventWaitHandle.OpenExisting(@"Local\Safehouse.Ready." + token);
            ready.Set();
        }
        catch (Exception error) when (error is WaitHandleCannotBeOpenedException or
            UnauthorizedAccessException or SecurityException or System.IO.IOException)
        {
            // The optional launcher may already have exited. Do not interrupt normal startup.
        }
    }
}
