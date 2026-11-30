// One job of job control: the commands of a form in one process group.

using System.Runtime.Versioning;
using static Bjolang.Runtime.Spawn.SpawnNative;

namespace Bjolang.Runtime.Spawn;

/// <summary>
/// The commands of one form, in one process group.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Lifecycle: <see cref="Begin"/>, then one start per command with
/// <see cref="RunStart.SetJob"/>, then <see cref="Finish"/>, or
/// <see cref="Abort"/> when a command did not start.</item>
/// <item>The first command's pid is the group id. The commands are tracked
/// by the reaper only from <see cref="Finish"/> on, so the leader stays
/// unreaped and its group exists until every command has joined it.</item>
/// <item>A job started in the foreground gets the terminal before
/// <c>exec</c>. Without <c>addtcsetpgrp_np</c> the parent hands it over
/// after the leader starts, and <see cref="Finish"/> sends SIGCONT for any
/// command that read the terminal too early and stopped.</item>
/// <item>The state: done when every command has exited, stopped when none
/// runs and one is stopped, else running.</item>
/// <item>Nothing is sent to a job that is done. While a command is
/// unreaped, the group id cannot be reused.</item>
/// </list>
/// </remarks>
[NonUserCode]
[SupportedOSPlatform("linux")]
public sealed class NativeJob {
    private readonly JobControl control;
    private readonly bool foreground;
    private readonly object gate = new();
    private readonly List<NativeChild> children = new();
    private int pgid;
    private bool finished;
    private bool continueAtFinish;
    private bool waitedInForeground;
    private byte[]? savedModes;
    private JobStatus status = JobStatus.Running;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private NativeJob(JobControl control, bool foreground) {
        this.control = control;
        this.foreground = foreground;
    }

    /// Starts a job. A foreground job saves our terminal modes now, before
    /// its first command can change them.
    public static NativeJob Begin(JobControl control, bool foreground) {
        if (foreground) control.SaveOurModes();
        return new NativeJob(control, foreground);
    }

    /// The process group id; 0 until the first command has started.
    public int Id {
        get { lock (gate) { return pgid; } }
    }

    public JobStatus Status {
        get { lock (gate) { return Compute(); } }
    }

    /// The group plan of the next command: a new group for the first, the
    /// job's group for the rest. The terminal descriptor goes with the first
    /// command of a foreground job.
    internal (int Group, int TtyFd) NextLaunch() {
        lock (gate) {
            return pgid == 0 ? (0, foreground ? control.TtyFd : -1) : (pgid, -1);
        }
    }

    internal unsafe void Added(NativeChild child) {
        bool leader;
        lock (gate) {
            leader = pgid == 0;
            if (leader) pgid = child.Pid;
            child.StateChanged = OnChildChanged;
            children.Add(child);
        }
        if (leader && foreground && AddTcSetPgrp == null) {
            control.SetForeground(child.Pid);
            lock (gate) {
                continueAtFinish = true;
            }
        }
    }

    /// Every command has started. Tracks them, and from now on the state
    /// is computed.
    public void Finish() {
        NativeChild[] all;
        bool sendContinue;
        lock (gate) {
            finished = true;
            all = children.ToArray();
            sendContinue = continueAtFinish;
        }
        Reaper.TrackAll(all);
        if (sendContinue) Continue();
        Refresh();
    }

    /// A command did not start. Kills the commands that did, tracks them so
    /// they are reaped, and takes the terminal back from a foreground job.
    public void Abort() {
        NativeChild[] all;
        int group;
        lock (gate) {
            finished = true;
            all = children.ToArray();
            group = pgid;
        }
        if (group > 0) kill(-group, SIGKILL);
        Reaper.TrackAll(all);
        if (foreground) control.TakeBack();
        Refresh();
    }

    /// Sends <paramref name="signal"/> to the job's group, unless the job is
    /// done.
    public void Signal(int signal) {
        lock (gate) {
            if (pgid == 0 || Compute().Kind == JobStatus.DoneKind) return;
            kill(-pgid, signal);
        }
    }

    /// Continues a stopped job without giving it the terminal. Does nothing
    /// for a job that is not stopped.
    public void Background() {
        lock (gate) {
            if (Compute().Kind != JobStatus.StoppedKind) return;
        }
        Continue();
    }

    /// Gives the job the terminal and its saved modes, continues it if it is
    /// stopped, and waits until it stops or is done. Then the terminal and
    /// our modes come back, also when the wait is cancelled.
    ///
    /// The first call for a job started in the foreground does not continue
    /// it: a stop before that call is the user's Ctrl-Z, and is returned.
    public async Task<JobStatus> ForegroundAsync(CancellationToken cancel) {
        try {
            JobStatus now;
            bool first;
            lock (gate) {
                now = Compute();
                first = foreground && !waitedInForeground;
                waitedInForeground = true;
            }
            if (now.Kind == JobStatus.DoneKind) return now;
            if (first && now.Kind == JobStatus.StoppedKind) return now;

            byte[]? modes;
            lock (gate) {
                modes = savedModes;
            }
            if (modes is not null) control.SetModes(modes);
            control.SetForeground(Id);
            if (now.Kind == JobStatus.StoppedKind) Continue();

            while (true) {
                Task next;
                lock (gate) {
                    now = Compute();
                    if (now.Kind != JobStatus.RunningKind) return now;
                    next = changed.Task;
                }
                await next.WaitAsync(cancel).ConfigureAwait(false);
            }
        } finally {
            control.SetForeground(control.OurGroup);
            bool stopped;
            lock (gate) {
                stopped = Compute().Kind == JobStatus.StoppedKind;
            }
            byte[]? jobModes = stopped ? control.GetModes() : null;
            lock (gate) {
                savedModes = jobModes;
            }
            control.RestoreOurModes();
        }
    }

    /// Marks each stopped command as running, then sends SIGCONT. In that
    /// order, so that a stop right after the signal is not overwritten.
    private void Continue() {
        lock (gate) {
            if (pgid == 0 || Compute().Kind == JobStatus.DoneKind) return;
            foreach (var child in children) child.MarkContinued();
            kill(-pgid, SIGCONT);
        }
        Refresh();
    }

    private void OnChildChanged(NativeChild child) => Refresh();

    /// Recomputes the state, and reports it when it changed.
    private void Refresh() {
        JobStatus now;
        TaskCompletionSource? wake = null;
        lock (gate) {
            now = Compute();
            if (!now.SameAs(status)) {
                status = now;
                wake = changed;
                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        if (wake is not null) {
            wake.TrySetResult();
            control.Report(this, now);
        }
    }

    // Lock order: the job's gate, then a child's.
    private JobStatus Compute() {
        if (!finished) return JobStatus.Running;
        bool running = false, stopped = false;
        int signal = 0;
        foreach (var child in children) {
            var (state, stopSignal) = child.RunState;
            if (state == ChildRun.Running) running = true;
            if (state == ChildRun.Stopped) {
                stopped = true;
                signal = stopSignal;
            }
        }
        if (running) return JobStatus.Running;
        if (stopped) return new JobStatus(JobStatus.StoppedKind, signal, []);
        var codes = new int[children.Count];
        for (int i = 0; i < codes.Length; i++) codes[i] = children[i].ExitCode;
        return new JobStatus(JobStatus.DoneKind, 0, codes);
    }
}
