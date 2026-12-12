// The `MainExit` side of `run/interactive`.

using System.ComponentModel;
using System.Runtime.InteropServices;
using static Bjolang.Runtime.Spawn.SpawnNative;

namespace Bjolang.Runtime.Spawn;

/// <summary>
/// Marks the wait of <c>run/interactive</c>. While any such wait runs,
/// SIGINT and SIGQUIT do not cancel main: the child that shares the terminal
/// gets them. See <c>MainExit</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>With the <c>posix_spawn</c> backend, SIGINT and SIGQUIT are set to
/// <c>SIG_IGN</c> while a wait runs, as <c>system(3)</c> does. The kernel
/// then discards them when they are sent. The .NET handlers run later, on
/// the thread pool, so a signal that a child sends just before it exits
/// could otherwise be handled after the wait has ended, and SIGQUIT would
/// then kill this process.</item>
/// <item>Children still get the default actions: <c>posix_spawn</c> resets
/// every signal in the child (<c>POSIX_SPAWN_SETSIGDEF</c>).</item>
/// <item>The <c>Process</c> backend keeps an ignored signal ignored in the
/// child, so there only the check in <c>MainExit</c> applies.</item>
/// <item>Each <see cref="Enter"/> needs one <see cref="Leave"/>. The first
/// <c>Enter</c> saves the handlers, and the last <c>Leave</c> restores
/// them.</item>
/// </list>
/// </remarks>
[NonUserCode]
public static unsafe class Interactive {
    private static readonly object gate = new();
    private static int waits;
    private static byte[]? savedInt, savedQuit;

    public static void Enter() {
        MainExit.EnterInteractive();
        if (!RunChild.Native) return;
        lock (gate) {
            if (waits++ > 0) return;
            try {
                savedInt = Ignore(SIGINT);
                savedQuit = Ignore(SIGQUIT);
            } catch (Win32Exception) {
                // The handlers stay. The check in MainExit still applies.
                Restore();
            }
        }
    }

    public static void Leave() {
        if (RunChild.Native) {
            lock (gate) {
                if (--waits == 0) Restore();
            }
        }
        MainExit.LeaveInteractive();
    }

    /// Sets <paramref name="signal"/> to SIG_IGN and returns the action it had.
    private static byte[] Ignore(int signal) {
        var old = new byte[OpaqueSize];
        byte* action = stackalloc byte[OpaqueSize];
        new System.Span<byte>(action, OpaqueSize).Clear();
        *(nint*)action = SIG_IGN; // the handler is the first field, in glibc and musl
        fixed (byte* o = old) {
            if (sigaction(signal, action, o) != 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        return old;
    }

    private static void Restore() {
        if (savedInt is { } i) Set(SIGINT, i);
        if (savedQuit is { } q) Set(SIGQUIT, q);
        savedInt = savedQuit = null;
    }

    private static void Set(int signal, byte[] saved) {
        fixed (byte* s = saved) sigaction(signal, s, null);
    }
}
