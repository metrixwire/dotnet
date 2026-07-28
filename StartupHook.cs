// NOTE: intentionally in the GLOBAL namespace and named exactly `StartupHook`
// with a static `Initialize()` — that is the contract the .NET runtime looks for
// when DOTNET_STARTUP_HOOKS points at this assembly. It runs BEFORE the app's
// Main, the .NET analog of Java's -javaagent / PHP's auto_prepend_file, giving us
// true zero-config auto-instrumentation with no changes to the host application.

using MetrixWire;

internal sealed class StartupHook
{
    /// <summary>
    /// Entry point invoked by the .NET runtime when this assembly is listed in
    /// DOTNET_STARTUP_HOOKS. Boots the SDK from environment variables and starts
    /// the DiagnosticSource subscription. Never throws — a failed init must not
    /// stop the host application from starting.
    /// </summary>
    public static void Initialize()
    {
        try
        {
            global::MetrixWire.MetrixWire.Init();
        }
        catch
        {
            // The host app must always start, even if monitoring can't.
        }
    }
}
