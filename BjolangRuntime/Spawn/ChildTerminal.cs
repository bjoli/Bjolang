// The terminal settings for children that use the terminal, shared with
// `Process`.

using System.Runtime.CompilerServices;

namespace Bjolang.Runtime.Spawn;

/// <summary>
/// Restores the normal terminal settings while a child uses the terminal.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>When this process reads keys through <see cref="Console"/>, .NET
/// turns off line mode, echo and CR-to-NL on the terminal. A child started
/// then would inherit those settings.</item>
/// <item><see cref="Starting"/> and <see cref="Ended"/> call
/// <c>ProcessUtils.ConfigureTerminalForChildProcesses</c>, the method
/// <c>Process</c> uses for its own children. There is one count for both
/// backends, so the settings go back to .NET's only when the last child of
/// either kind is done with the terminal.</item>
/// <item>That method is internal to <c>System.Diagnostics.Process</c>.
/// <see cref="Available"/> is false when this runtime does not have it, and
/// then the native backend is not used.</item>
/// <item>Each <see cref="Starting"/> needs exactly one <see cref="Ended"/>:
/// when the child is reaped, or when the start fails.</item>
/// </list>
/// </remarks>
[NonUserCode]
internal static class ChildTerminal {
    private const string ProcessUtils = "System.Diagnostics.ProcessUtils, System.Diagnostics.Process";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ConfigureTerminalForChildProcesses")]
    private static extern void Configure(
        [UnsafeAccessorType(ProcessUtils)] object? owner, int increment, bool configureConsole);

    /// True when the method of <c>Process</c> is there. The probe adds 0 to
    /// the count and does not touch the terminal.
    internal static readonly bool Available = Probe();

    private static bool Probe() {
        try {
            Configure(null, 0, false);
            return true;
        } catch (Exception e) when (e is MissingMemberException or TypeLoadException) {
            return false;
        }
    }

    /// Call before starting a child that uses the terminal.
    internal static void Starting() => Configure(null, 1, true);

    /// Call when that child is reaped, or did not start.
    internal static void Ended() => Configure(null, -1, true);
}
