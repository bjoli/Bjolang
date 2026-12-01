// Job control for a shell: the terminal on fd 0, process groups, and the
// state of each job.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Bjolang.Runtime.Spawn.SpawnNative;

namespace Bjolang.Runtime.Spawn;

/// <summary>
/// The terminal of this process, claimed for job control.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>One per process. <see cref="Claim"/> returns the same object each
/// time.</item>
/// <item>Holds a copy of fd 0 (close-on-exec, above 2). Every terminal call
/// uses it, so a job whose first command reads a file still gets the
/// terminal.</item>
/// <item><c>tcsetpgrp</c> and <c>tcsetattr</c> run with SIGTTOU blocked on
/// the calling thread. Called from the background of the terminal, they
/// would otherwise send SIGTTOU to this process.</item>
/// <item>SIGTSTP, SIGTTIN and SIGQUIT are cancelled, so Ctrl-Z and Ctrl-\
/// at the prompt do not stop or end the shell. SIGINT is left to the
/// program.</item>
/// <item>SIGTTOU is ignored (SIG_IGN), not cancelled. The kernel then lets
/// this process write the terminal from the background, also with TOSTOP
/// set: a filter at the end of a foreground job does that. With a handler,
/// the kernel sends SIGTTOU and restarts the write, again and again.
/// Children start with the default disposition of every signal.</item>
/// <item>Children's stops raise SIGCHLD from the claim on
/// (<see cref="Reaper.ReportStops"/>).</item>
/// <item>Job changes are kept for <see cref="NextChangeAsync"/> only after
/// its first call.</item>
/// </list>
/// </remarks>
[NonUserCode]
[SupportedOSPlatform("linux")]
public sealed class JobControl {
    private static readonly object claimGate = new();
    private static JobControl? claimed;

    // Kept so the registrations are not collected, which would remove them.
    private readonly List<PosixSignalRegistration> registrations = new();
    private readonly byte[] ourModes = new byte[OpaqueSize];

    private readonly object changesGate = new();
    private readonly Queue<JobChange> changes = new();
    private bool listening;
    private TaskCompletionSource changeArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private JobControl(int ttyFd, int group) {
        TtyFd = ttyFd;
        OurGroup = group;
    }

    internal int TtyFd { get; }

    internal int OurGroup { get; }

    /// Claims the terminal on fd 0, as a shell does when it starts:
    /// - waits, stopped by SIGTTIN, until this process is in the foreground;
    /// - makes this process a group leader and the terminal's foreground
    ///   group;
    /// - saves the terminal modes as ours.
    /// Raises <see cref="NotSupportedException"/> on the <c>Process</c>
    /// backend and <see cref="IOException"/> when fd 0 is not a terminal.
    public static JobControl Claim() {
        lock (claimGate) {
            if (claimed is not null) return claimed;
            if (!RunChild.Native) {
                throw new NotSupportedException("Job control needs the posix_spawn backend of (std run).");
            }
            if (isatty(0) != 1) throw new IOException("Standard input is not a terminal.");
            int tty = fcntl(0, F_DUPFD_CLOEXEC, 3);
            if (tty < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());

            while (true) {
                int foreground = tcgetpgrp(tty);
                if (foreground < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                int ours = getpgrp();
                if (foreground == ours) break;
                kill(-ours, SIGTTIN);
            }

            int pid = Environment.ProcessId;
            // EPERM for a session leader, which is a group leader already.
            if (setpgid(0, 0) != 0 && getpgrp() != pid) {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var control = new JobControl(tty, pid);
            foreach (var signal in new[] { PosixSignal.SIGTSTP, PosixSignal.SIGTTIN, PosixSignal.SIGQUIT }) {
                control.registrations.Add(
                    PosixSignalRegistration.Create(signal, [NonUserCode] (ctx) => ctx.Cancel = true));
            }
            IgnoreSigttou();
            Reaper.ReportStops();
            if (!control.SetForeground(pid)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            control.SaveOurModes();
            claimed = control;
            return control;
        }
    }

    /// Sets the disposition of SIGTTOU to SIG_IGN for the whole process.
    private static unsafe void IgnoreSigttou() {
        byte* action = stackalloc byte[OpaqueSize];
        new Span<byte>(action, OpaqueSize).Clear();
        *(nint*)action = SIG_IGN; // the handler is the first field, in glibc and musl
        if (sigaction(SIGTTOU, action, null) != 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    /// Makes <paramref name="group"/> the terminal's foreground group.
    /// Returns false when the group is gone (<c>ESRCH</c>, <c>EPERM</c>).
    internal bool SetForeground(int group) {
        int r = 0;
        WithSigttouBlocked([NonUserCode] () => r = tcsetpgrp(TtyFd, group));
        return r == 0;
    }

    internal unsafe byte[] GetModes() {
        var modes = new byte[OpaqueSize];
        fixed (byte* p = modes) {
            tcgetattr(TtyFd, p);
        }
        return modes;
    }

    internal unsafe void SetModes(byte[] modes) {
        WithSigttouBlocked([NonUserCode] () => {
            fixed (byte* p = modes) {
                tcsetattr(TtyFd, TCSADRAIN, p);
            }
        });
    }

    internal unsafe void SaveOurModes() {
        fixed (byte* p = ourModes) {
            tcgetattr(TtyFd, p);
        }
    }

    internal void RestoreOurModes() => SetModes(ourModes);

    /// Gives the terminal back to this process and restores our modes.
    internal void TakeBack() {
        SetForeground(OurGroup);
        RestoreOurModes();
    }

    /// Runs <paramref name="action"/> with SIGTTOU blocked on this thread.
    /// The action must not suspend: the mask belongs to the thread.
    private static unsafe void WithSigttouBlocked(Action action) {
        byte* set = stackalloc byte[OpaqueSize];
        byte* old = stackalloc byte[OpaqueSize];
        sigemptyset(set);
        sigaddset(set, SIGTTOU);
        pthread_sigmask(SIG_BLOCK, set, old);
        try {
            action();
        } finally {
            pthread_sigmask(SIG_SETMASK, old, null);
        }
    }

    internal void Report(NativeJob job, JobStatus status) {
        TaskCompletionSource arrived;
        lock (changesGate) {
            if (!listening) return;
            changes.Enqueue(new JobChange(job.Id, status));
            arrived = changeArrived;
            changeArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        arrived.TrySetResult();
    }

    /// The next change of any job's state: stopped, continued or done.
    /// Changes are kept from the first call on.
    public async Task<JobChange> NextChangeAsync(CancellationToken cancel) {
        while (true) {
            Task arrived;
            lock (changesGate) {
                listening = true;
                if (changes.TryDequeue(out var change)) return change;
                arrived = changeArrived.Task;
            }
            await arrived.WaitAsync(cancel).ConfigureAwait(false);
        }
    }

    /// The number of changes kept and not yet read. For tests.
    internal int PendingChanges {
        get { lock (changesGate) { return changes.Count; } }
    }
}

/// <summary>A job's state: running, stopped (with the signal), or done (with each command's code).</summary>
[NonUserCode]
public sealed class JobStatus {
    public const int RunningKind = 0;
    public const int StoppedKind = 1;
    public const int DoneKind = 2;

    internal static readonly JobStatus Running = new(RunningKind, 0, []);

    internal JobStatus(int kind, int signal, int[] codes) {
        Kind = kind;
        Signal = signal;
        Codes = codes;
    }

    public int Kind { get; }

    /// The signal that stopped the job, for <see cref="StoppedKind"/>.
    public int Signal { get; }

    /// Each command's exit code in start order, for <see cref="DoneKind"/>.
    public int[] Codes { get; }

    internal bool SameAs(JobStatus other) => Kind == other.Kind && Signal == other.Signal;
}

/// <summary>A change of a job's state, reported by <see cref="JobControl.NextChangeAsync"/>.</summary>
[NonUserCode]
public sealed class JobChange {
    internal JobChange(int id, JobStatus status) {
        Id = id;
        Status = status;
    }

    /// The job's process group id.
    public int Id { get; }

    public JobStatus Status { get; }
}
