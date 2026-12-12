// The libc calls behind the posix_spawn backend of `(std run)`. Linux only:
// the constants below are the values of glibc and musl on x86-64 and arm64.
//
// - `posix_spawnattr_t`, `posix_spawn_file_actions_t` and `sigset_t` are
//   opaque. Callers allocate `OpaqueSize` zeroed bytes and set them up with
//   the libc `_init` / `sigemptyset` functions, so no layout is copied here.
// - The `posix_spawn*` functions return an errno; they do not set `errno`.

using System.Runtime.InteropServices;

namespace Bjolang.Runtime.Spawn;

[NonUserCode]
internal static unsafe partial class SpawnNative {
    private const string Libc = "libc";

    /// Bytes allocated for each opaque libc object. glibc needs 336 for an
    /// attribute object and 128 for a signal set; this leaves room.
    internal const int OpaqueSize = 1024;
    internal const int SA_NOCLDSTOP = 1;

    // Linux, x86-64 and arm64.
    internal const int O_CLOEXEC = 0x80000;
    internal const int F_DUPFD_CLOEXEC = 1030;
    internal const int WNOHANG = 1;
    internal const int SIGINT = 2;
    internal const int SIGKILL = 9;
    internal const int SIGSTOP = 19;
    internal const int SIGCHLD = 17;
    internal const short POSIX_SPAWN_SETSIGDEF = 0x04;
    internal const short POSIX_SPAWN_SETSIGMASK = 0x08;
    internal const int EINTR = 4;
    internal const int ECHILD = 10;
    internal const int ENOENT = 2;
    internal const int X_OK = 1;
    internal static readonly nint SIG_IGN = 1;

    // Job control.
    internal const short POSIX_SPAWN_SETPGROUP = 0x02;
    internal const int WUNTRACED = 2;
    internal const int WCONTINUED = 8;
    internal const int SIGQUIT = 3;
    internal const int SIGCONT = 18;
    internal const int SIGTSTP = 20;
    internal const int SIGTTIN = 21;
    internal const int SIGTTOU = 22;
    internal const int EPERM = 1;
    internal const int ESRCH = 3;
    internal const int TCSADRAIN = 1;
    internal const int SIG_BLOCK = 0;
    internal const int SIG_SETMASK = 2;

    [LibraryImport(Libc)]
    internal static partial int posix_spawn(
        int* pid, byte* path, void* fileActions, void* attr, byte** argv, byte** envp);

    [LibraryImport(Libc)]
    internal static partial int posix_spawnattr_init(void* attr);

    [LibraryImport(Libc)]
    internal static partial int posix_spawnattr_destroy(void* attr);

    [LibraryImport(Libc)]
    internal static partial int posix_spawnattr_setflags(void* attr, short flags);

    [LibraryImport(Libc)]
    internal static partial int posix_spawnattr_setsigdefault(void* attr, void* sigset);

    [LibraryImport(Libc)]
    internal static partial int posix_spawnattr_setsigmask(void* attr, void* sigset);

    [LibraryImport(Libc)]
    internal static partial int posix_spawn_file_actions_init(void* actions);

    [LibraryImport(Libc)]
    internal static partial int posix_spawn_file_actions_destroy(void* actions);

    [LibraryImport(Libc)]
    internal static partial int posix_spawn_file_actions_adddup2(void* actions, int fd, int newFd);

    [LibraryImport(Libc)]
    internal static partial int sigemptyset(void* set);

    [LibraryImport(Libc)]
    internal static partial int sigfillset(void* set);

    [LibraryImport(Libc)]
    internal static partial int sigdelset(void* set, int signal);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int sigaction(int signal, void* action, void* oldAction);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int pipe2(int* fds, int flags);

    // `fcntl` is variadic in C. An int argument is passed the same way as a
    // fixed one on x86-64 and on Linux arm64, which is all this file supports.
    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int fcntl(int fd, int command, int argument);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int close(int fd);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int waitpid(int pid, int* status, int options);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int kill(int pid, int signal);

    [LibraryImport(Libc)]
    internal static partial int isatty(int fd);

    [LibraryImport(Libc)]
    internal static partial int posix_spawnattr_setpgroup(void* attr, int pgroup);

    [LibraryImport(Libc)]
    internal static partial int sigaddset(void* set, int signal);

    /// Returns an errno; does not set `errno`.
    [LibraryImport(Libc)]
    internal static partial int pthread_sigmask(int how, void* set, void* oldSet);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int tcgetpgrp(int fd);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int tcsetpgrp(int fd, int pgrp);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int tcgetattr(int fd, void* termios);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int tcsetattr(int fd, int when, void* termios);

    [LibraryImport(Libc)]
    internal static partial int getpgrp();

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int setpgid(int pid, int pgid);

    [LibraryImport(Libc, SetLastError = true)]
    internal static partial int access(byte* path, int mode);

    /// `posix_spawn_file_actions_addclosefrom_np` (glibc 2.34+), or null.
    internal static readonly delegate* unmanaged<void*, int, int> AddCloseFrom = FindAddCloseFrom();

    private static delegate* unmanaged<void*, int, int> FindAddCloseFrom() {
        if (NativeLibrary.TryLoad("libc.so.6", out nint lib)
            && NativeLibrary.TryGetExport(lib, "posix_spawn_file_actions_addclosefrom_np", out nint f)) {
            return (delegate* unmanaged<void*, int, int>)f;
        }
        return null;
    }

    /// `posix_spawn_file_actions_addtcsetpgrp_np` (glibc 2.35+), or null.
    internal static readonly delegate* unmanaged<void*, int, int> AddTcSetPgrp = FindAddTcSetPgrp();

    private static delegate* unmanaged<void*, int, int> FindAddTcSetPgrp() {
        if (Environment.GetEnvironmentVariable("BJOLANG_RUN_NO_TCSETPGRP_NP") == "1") return null;
        if (NativeLibrary.TryLoad("libc.so.6", out nint lib)
            && NativeLibrary.TryGetExport(lib, "posix_spawn_file_actions_addtcsetpgrp_np", out nint f)) {
            return (delegate* unmanaged<void*, int, int>)f;
        }
        return null;
    }

    /// `WIFSTOPPED`.
    internal static bool IsStopped(int status) => (status & 0xff) == 0x7f;

    /// `WSTOPSIG`.
    internal static int StopSignalOf(int status) => (status >> 8) & 0xff;

    /// `WIFCONTINUED`.
    internal static bool IsContinued(int status) => status == 0xffff;

    /// The exit code of a `waitpid` status: the code for a normal exit,
    /// 128 + the signal number for a child killed by a signal.
    internal static int ExitCodeOf(int status) {
        int low = status & 0x7f;
        return low == 0 ? (status >> 8) & 0xff : 128 + low;
    }
}
