// A child process started with posix_spawn, and the reaper that collects
// the exit statuses of such children. See `RunChild` for the contract.

using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using BjoString;
using Microsoft.Win32.SafeHandles;
using static Bjolang.Runtime.Spawn.SpawnNative;

namespace Bjolang.Runtime.Spawn;

/// <summary>
/// A child started with <c>posix_spawn</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Every pipe end is made with <c>O_CLOEXEC</c>, so only the
/// descriptors given to the child as 0, 1 and 2 reach it.</item>
/// <item>The child starts with the default disposition for every signal and
/// an empty signal mask. A .NET process ignores SIGPIPE; the child does
/// not.</item>
/// <item>Stdin is a pipe from us, or the read end of the upstream child's
/// stdout pipe. Stdout is always a pipe to us. Stderr is a pipe to us when
/// asked for, else inherited.</item>
/// <item>The exit status is collected by <see cref="Reaper"/>.</item>
/// <item>A child whose inherited stderr is a terminal uses the terminal, and
/// gets its normal settings through <see cref="ChildTerminal"/>.</item>
/// </list>
/// </remarks>
[NonUserCode]
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed unsafe class NativeChild : RunChild {
    private readonly int pid;
    private readonly Stream? input;
    private readonly AnonymousPipeClientStream output;
    private readonly Stream? errors;
    private readonly bool usesTerminal;
    private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object gate = new();
    private bool reaped;
    private bool outputHandedOver;
    private int exitCode;

    private NativeChild(
            int pid, Stream? input, AnonymousPipeClientStream output, Stream? errors, bool usesTerminal,
            bool tookUpstream) {
        this.pid = pid;
        this.input = input;
        this.output = output;
        this.errors = errors;
        this.usesTerminal = usesTerminal;
        TookUpstream = tookUpstream;
    }

    internal int Pid => pid;

    public override Stream Input => input ?? throw new InvalidOperationException(
        "The child reads its input from the command before it, not from us.");

    public override Stream Output => output;

    public override Stream Errors => errors ?? throw new InvalidOperationException(
        "The child's standard error is inherited, not a pipe to us.");

    public override Task WaitForExitAsync(CancellationToken cancel) => exited.Task.WaitAsync(cancel);

    public override int ExitCode {
        get {
            lock (gate) {
                return reaped ? exitCode : throw new InvalidOperationException("The child has not exited.");
            }
        }
    }

    /// SIGKILL, unless the child has been reaped. After reaping, the pid may
    /// belong to another process, so nothing is sent.
    public override void Kill() {
        lock (gate) {
            if (!reaped) {
                kill(pid, SIGKILL);
            }
        }
    }

    internal bool CanHandOverOutput {
        get { lock (gate) { return !outputHandedOver; } }
    }

    /// Starts a child. <paramref name="upstream"/>, when given, hands over the
    /// read end of its stdout pipe as the new child's stdin; the caller then
    /// must not read <paramref name="upstream"/>'s <see cref="Output"/>.
    /// Raises <see cref="Win32Exception"/> when the program cannot be started.
    internal static NativeChild Launch(RunStart start, NativeChild? upstream, bool redirectErrors) {
        string program = start.Program.ToString();
        string path = ResolvePath(program) ?? throw StartFailure(program, ENOENT);

        Reaper.EnsureInstalled();

        // The child's ends, closed here once the child has its own copies.
        // Our ends are owned by their streams from the moment they exist.
        int inChild = -1, outChild = -1, errChild = -1;
        Stream? input = null, errors = null;
        AnonymousPipeClientStream? output = null;
        // Stdin and stdout are always pipes, so only an inherited stderr can
        // be the terminal.
        bool usesTerminal = !redirectErrors && isatty(2) == 1;
        bool started = false;
        try {
            if (upstream is null) {
                (inChild, int inParent) = MakePipe(childReads: true);
                input = ParentStream(inParent, PipeDirection.Out);
            }
            (outChild, int outParent) = MakePipe(childReads: false);
            output = ParentStream(outParent, PipeDirection.In);
            if (redirectErrors) {
                (errChild, int errParent) = MakePipe(childReads: false);
                errors = ParentStream(errParent, PipeDirection.In);
            }

            int stdinFd = upstream is null
                ? inChild
                : (int)upstream.output.SafePipeHandle.DangerousGetHandle();
            if (usesTerminal) ChildTerminal.Starting();
            int newPid;
            try {
                newPid = Spawn(program, path, start, stdinFd, outChild, errChild);
            } catch {
                if (usesTerminal) ChildTerminal.Ended();
                throw;
            }
            started = true;

            var child = new NativeChild(
                newPid, input, output, errors, usesTerminal, tookUpstream: upstream is not null);
            Reaper.Track(child);
            return child;
        } finally {
            CloseIfOpen(inChild);
            CloseIfOpen(outChild);
            CloseIfOpen(errChild);
            if (!started) {
                input?.Dispose();
                output?.Dispose();
                errors?.Dispose();
            } else {
                upstream?.ReleaseOutput();
            }
        }
    }

    /// Closes our copy of the stdout pipe after the next child took it over.
    private void ReleaseOutput() {
        lock (gate) {
            outputHandedOver = true;
        }
        output.Dispose();
    }

    /// Records the exit status if the child has exited. Returns true once the
    /// child is reaped.
    internal bool TryReap() {
        bool justReaped = false;
        lock (gate) {
            if (reaped) return true;
            int status;
            int r;
            do {
                r = waitpid(pid, &status, WNOHANG);
            } while (r < 0 && Marshal.GetLastPInvokeError() == EINTR);
            if (r == pid) {
                exitCode = ExitCodeOf(status);
                reaped = justReaped = true;
            } else if (r < 0 && Marshal.GetLastPInvokeError() == ECHILD) {
                // Something else reaped the child, so its status is lost.
                exitCode = -1;
                reaped = justReaped = true;
            }
        }
        if (justReaped) {
            if (usesTerminal) ChildTerminal.Ended();
            exited.TrySetResult();
        }
        return justReaped || reaped;
    }

    private static int Spawn(string program, string path, RunStart start, int stdinFd, int stdoutFd, int stderrFd) {
        byte* block = (byte*)NativeMemory.AllocZeroed((nuint)(4 * OpaqueSize));
        void* attr = block;
        void* actions = block + OpaqueSize;
        void* defaults = block + 2 * OpaqueSize;
        void* mask = block + 3 * OpaqueSize;
        bool attrReady = false, actionsReady = false;
        var argv = new NativeStrings();
        var envp = new NativeStrings();
        try {
            Check(posix_spawnattr_init(attr));
            attrReady = true;
            Check(posix_spawn_file_actions_init(actions));
            actionsReady = true;

            Check(posix_spawnattr_setflags(attr, (short)(POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK)));
            sigfillset(defaults);
            sigdelset(defaults, SIGKILL);
            sigdelset(defaults, SIGSTOP);
            Check(posix_spawnattr_setsigdefault(attr, defaults));
            sigemptyset(mask);
            Check(posix_spawnattr_setsigmask(attr, mask));

            Check(posix_spawn_file_actions_adddup2(actions, stdinFd, 0));
            Check(posix_spawn_file_actions_adddup2(actions, stdoutFd, 1));
            if (stderrFd >= 0) {
                Check(posix_spawn_file_actions_adddup2(actions, stderrFd, 2));
            }
            if (AddCloseFrom != null) {
                Check(AddCloseFrom(actions, 3));
            }

            argv.Add(start.Program.AsSpan());
            foreach (var a in start.Arguments) argv.Add(a.AsSpan());
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) {
                envp.Add($"{e.Key}={e.Value}");
            }

            byte[] pathBytes = NulTerminated(path);
            int newPid;
            int errno;
            fixed (byte* p = pathBytes) {
                errno = posix_spawn(&newPid, p, actions, attr, argv.Build(), envp.Build());
            }
            if (errno != 0) throw StartFailure(program, errno);
            return newPid;
        } finally {
            if (actionsReady) posix_spawn_file_actions_destroy(actions);
            if (attrReady) posix_spawnattr_destroy(attr);
            NativeMemory.Free(block);
            argv.Free();
            envp.Free();
        }
    }

    /// A pipe with both ends close-on-exec and above 2, so that a dup2 onto
    /// 0, 1 or 2 cannot overwrite another source descriptor.
    private static (int child, int parent) MakePipe(bool childReads) {
        int* fds = stackalloc int[2];
        if (pipe2(fds, O_CLOEXEC) != 0) {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        int read = AboveStdio(fds[0]);
        int write = AboveStdio(fds[1]);
        return childReads ? (read, write) : (write, read);
    }

    private static int AboveStdio(int fd) {
        if (fd > 2) return fd;
        int moved = fcntl(fd, F_DUPFD_CLOEXEC, 3);
        int error = Marshal.GetLastPInvokeError();
        close(fd);
        if (moved < 0) throw new Win32Exception(error);
        return moved;
    }

    private static AnonymousPipeClientStream ParentStream(int fd, PipeDirection direction) =>
        new AnonymousPipeClientStream(direction, new SafePipeHandle(fd, ownsHandle: true));

    private static void CloseIfOpen(int fd) {
        if (fd >= 0) close(fd);
    }

    private static void Check(int errno) {
        if (errno != 0) throw new Win32Exception(errno);
    }

    /// The exception <c>Process.Start</c> raises for the same failure, so that
    /// `(std run)` reports both backends the same way.
    private static Win32Exception StartFailure(string program, int errno) =>
        new(errno, $"An error occurred trying to start process '{program}' with working directory " +
                   $"'{Environment.CurrentDirectory}'. {Marshal.GetPInvokeErrorMessage(errno)}");

    /// The program to execute, found as <c>Process.Start</c> finds it on
    /// Unix: a rooted path as is; else next to our executable, then in the
    /// current directory, then in each directory of <c>PATH</c>. Null when
    /// it is not found.
    private static string? ResolvePath(string program) {
        if (program.Length == 0) return null;
        if (Path.IsPathRooted(program)) return program;
        if (Environment.ProcessPath is { } exe) {
            try {
                string beside = Path.Combine(Path.GetDirectoryName(exe)!, program);
                if (File.Exists(beside)) return beside;
            } catch (ArgumentException) {
            }
        }
        string here = Path.Combine(Directory.GetCurrentDirectory(), program);
        if (File.Exists(here)) return here;
        if (Environment.GetEnvironmentVariable("PATH") is not { } searchPath) return null;
        foreach (string dir in searchPath.Split(':', StringSplitOptions.RemoveEmptyEntries)) {
            string candidate = Path.Combine(dir, program);
            if (IsExecutable(candidate)) return candidate;
        }
        return null;
    }

    private static bool IsExecutable(string path) {
        if (!File.Exists(path)) return false;
        fixed (byte* p = NulTerminated(path)) {
            return access(p, X_OK) == 0;
        }
    }

    private static byte[] NulTerminated(string s) {
        var bytes = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, bytes);
        return bytes;
    }

    /// A NULL-terminated array of NUL-terminated strings in one native block.
    [NonUserCode]
    private struct NativeStrings {
        private List<byte[]>? items;
        private byte* block;

        public void Add(ReadOnlySpan<byte> utf8) {
            var b = new byte[utf8.Length + 1];
            utf8.CopyTo(b);
            (items ??= new()).Add(b);
        }

        public void Add(string s) => (items ??= new()).Add(NulTerminated(s));

        public byte** Build() {
            var list = items ?? new List<byte[]>();
            nuint pointers = (nuint)((list.Count + 1) * sizeof(byte*));
            nuint total = pointers;
            foreach (var b in list) total += (nuint)b.Length;
            block = (byte*)NativeMemory.Alloc(total);
            byte** table = (byte**)block;
            byte* at = block + pointers;
            for (int i = 0; i < list.Count; i++) {
                table[i] = at;
                list[i].CopyTo(new Span<byte>(at, list[i].Length));
                at += list[i].Length;
            }
            table[list.Count] = null;
            return table;
        }

        public void Free() {
            if (block != null) NativeMemory.Free(block);
            block = null;
        }
    }
}

/// <summary>
/// Collects the exit status of every <see cref="NativeChild"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>One SIGCHLD registration, made before the first spawn. It does not
/// cancel the runtime's own handling, which <c>Process</c> needs.</item>
/// <item>Each SIGCHLD calls <c>waitpid(pid, WNOHANG)</c> for each tracked
/// child. It never calls <c>waitpid(-1)</c>, which would reap children that
/// <c>Process</c> started.</item>
/// <item>A child is also checked when it is tracked, because it can exit
/// before that.</item>
/// </list>
/// </remarks>
[NonUserCode]
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class Reaper {
    private static readonly object gate = new();
    private static readonly Dictionary<int, NativeChild> live = new();
    private static PosixSignalRegistration? registration;

    internal static void EnsureInstalled() {
        lock (gate) {
            registration ??= PosixSignalRegistration.Create(PosixSignal.SIGCHLD, [NonUserCode] (_) => PollAll());
        }
    }

    internal static void Track(NativeChild child) {
        lock (gate) {
            live[child.Pid] = child;
        }
        if (child.TryReap()) {
            lock (gate) {
                live.Remove(child.Pid);
            }
        }
    }

    private static void PollAll() {
        NativeChild[] children;
        lock (gate) {
            if (live.Count == 0) return;
            children = live.Values.ToArray();
        }
        foreach (var child in children) {
            if (child.TryReap()) {
                lock (gate) {
                    live.Remove(child.Pid);
                }
            }
        }
    }
}
