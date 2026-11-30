// The `MainExit` side of `run/interactive`.

namespace Bjolang.Runtime.Spawn;

/// <summary>
/// Marks the wait of <c>run/interactive</c>. While any such wait runs,
/// SIGINT and SIGQUIT do not cancel main: the child that shares the terminal
/// gets them. See <c>MainExit</c>.
/// </summary>
[NonUserCode]
public static class Interactive {
    public static void Enter() => MainExit.EnterInteractive();

    public static void Leave() => MainExit.LeaveInteractive();
}
