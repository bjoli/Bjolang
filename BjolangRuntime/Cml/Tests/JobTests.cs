/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at http://mozilla.org/MPL/2.0/.
 *
 * As a special exception to the Mozilla Public License, version 2.0, if you
 * compile your application source code and portions of this software are
 * embedded into the generated object code or executable form as a normal
 * consequence of the compilation process (such as inline functions,
 * templates, generics, or macros), you may redistribute such embedded portions
 * in such object code or executable form without complying with the source code
 * availability requirements or notice obligations of Section 3 of the MPL 2.0.
 */

using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using Bjolang.Runtime.Spawn;
using BjoString;
using static Bjoml.Tests.Harness;

namespace Bjoml.Tests;

/// <summary>
/// Job control: process groups, the terminal, stops and continues.
/// </summary>
/// <remarks>
/// Each test runs one probe in its own session under <c>script(1)</c>, so a
/// signal to a process group can never reach the test runner. The probe
/// prints <c>key: value</c> lines, and the test looks for them.
/// </remarks>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public static class JobTests
{
    public static void RunAll()
    {
        Section("job control");
        if (!RunChild.Native || !SpawnTests.CanRunProbes)
        {
            Console.WriteLine("  (skipped: needs the native backend and script(1))");
            return;
        }
        Run("a foreground job has the terminal, and gives it back", Foreground, timeoutMs: 60_000);
        Run("the same without addtcsetpgrp_np", ForegroundFallback, timeoutMs: 60_000);
        Run("Ctrl-Z stops a job, and it continues in the foreground", StopAndContinue, timeoutMs: 60_000);
        Run("a stopped job keeps its terminal modes, and we keep ours", Modes, timeoutMs: 60_000);
        Run("a background job that reads the terminal stops, and reads it in the foreground",
            BackgroundRead, timeoutMs: 60_000);
        Run("a job that is done before the foreground call", FastJob, timeoutMs: 60_000);
        Run("a leader whose stdin is not the terminal still gets it", RedirectedLeader, timeoutMs: 60_000);
        Run("a stage that does not start ends the job and returns the terminal", PartialStart,
            timeoutMs: 60_000);
        Run("stop, continue and exit are each seen", StopContinueExit, timeoutMs: 60_000);
        Run("a signal to a job reaches its grandchildren", Grandchildren, timeoutMs: 60_000);
        Run("a done job takes no signals", DoneJob, timeoutMs: 60_000);
        Run("every stage joins the group when the leader exits first", LeaderExitsFirst, timeoutMs: 60_000);
        Run("job changes are kept only once asked for", ChangesOptIn, timeoutMs: 60_000);
        Run("job control needs the native backend", ProcessBackend, timeoutMs: 60_000);
    }

    // ---- the tests -------------------------------------------------------

    private static void Expect(string output, params string[] lines)
    {
        foreach (var line in lines)
        {
            Assert(output.Contains(line), $"'{line}' in:\n{output}");
        }
    }

    private static void Foreground() =>
        Expect(SpawnTests.RunProbe("foreground"), "in-job: owns", "state: done 0", "ours: owns");

    private static void ForegroundFallback() =>
        Expect(SpawnTests.RunProbe("foreground", "", ("BJOLANG_RUN_NO_TCSETPGRP_NP", "1")),
               "in-job: owns", "state: done 0", "ours: owns");

    private static void StopAndContinue() =>
        Expect(SpawnTests.RunProbe("stop"),
               "first: stopped 20", "ours-after-stop: owns", "back", "second: done 0", "ours: owns");

    private static void Modes() =>
        Expect(SpawnTests.RunProbe("modes"),
               "first: stopped 19", "ours-after-stop: echo", "in-job: -echo", "second: done 0",
               "ours-after-done: echo");

    private static void BackgroundRead() =>
        Expect(SpawnTests.RunProbe("bgread", "hello\n\u0004"),
               "change: stopped 21", "hello", "foreground: done 0", "ours: owns");

    private static void FastJob() =>
        Expect(SpawnTests.RunProbe("fast"), "state: done 0", "ours: owns", "modes: echo");

    private static void RedirectedLeader() =>
        Expect(SpawnTests.RunProbe("redirected"), "in-job: owns", "state: done 0", "ours: owns");

    private static void PartialStart() =>
        Expect(SpawnTests.RunProbe("partial"), "start: 2", "group-gone: True", "ours: owns");

    private static void StopContinueExit() =>
        Expect(SpawnTests.RunProbe("stopexit"), "tracked: stopped 19", "end: done 7");

    private static void Grandchildren() =>
        Expect(SpawnTests.RunProbe("grandchildren"), "grandchild-gone: True");

    private static void DoneJob() =>
        Expect(SpawnTests.RunProbe("donejob"), "state: done 0", "signals: ignored");

    private static void LeaderExitsFirst() =>
        Expect(SpawnTests.RunProbe("leaderfirst"), "one-group: 50 of 50");

    private static void ChangesOptIn() =>
        Expect(SpawnTests.RunProbe("optin"), "kept-before: 0", "after-asking: done 0");

    private static void ProcessBackend() =>
        Expect(SpawnTests.RunProbe("claim", "", ("BJOLANG_RUN_BACKEND", "process")), "claim: unsupported");

    // ---- the probes, run inside the pseudo-terminal ------------------------

    // `/proc/<pid>/stat`, fields 5 and 8: the process group and the
    // terminal's foreground group.
    private const string OwnsTerminal =
        "awk '{print ($5 == $8) ? \"owns\" : \"not\"}' /proc/$$/stat";

    internal static int Probe(string name)
    {
        try
        {
            switch (name)
            {
                case "claim": return ProbeClaim();
                case "foreground": return ProbeForeground();
                case "stop": return ProbeStop();
                case "modes": return ProbeModes();
                case "bgread": return ProbeBackgroundRead();
                case "fast": return ProbeFast();
                case "redirected": return ProbeRedirected();
                case "partial": return ProbePartial();
                case "stopexit": return ProbeStopExit();
                case "grandchildren": return ProbeGrandchildren();
                case "donejob": return ProbeDoneJob();
                case "leaderfirst": return ProbeLeaderFirst();
                case "optin": return ProbeOptIn();
                default:
                    Say("probe", $"unknown {name}");
                    return 2;
            }
        }
        catch (Exception e)
        {
            Say("probe-failed", e.ToString());
            return 1;
        }
    }

    private static void Say(string key, string value)
    {
        Console.Out.WriteLine($"{key}: {value}");
        Console.Out.Flush();
    }

    private static RunStart Cmd(string program, params string[] args)
    {
        var start = RunStart.Create(Utf8String.FromUtf16(program));
        foreach (var a in args) RunStart.AddArgument(start, Utf8String.FromUtf16(a));
        return start;
    }

    private static string Describe(JobStatus s) => s.Kind switch
    {
        JobStatus.RunningKind => "running",
        JobStatus.StoppedKind => $"stopped {s.Signal}",
        _ => "done " + string.Join(" ", s.Codes),
    };

    /// A one-command job whose stdin and stdout are the terminal.
    private static NativeJob Job(JobControl jc, bool foreground, RunStart start)
    {
        var job = NativeJob.Begin(jc, foreground);
        RunChild.Start(RunStart.SetJob(RunStart.SetEnds(start, true, true), job), false);
        job.Finish();
        return job;
    }

    private static JobStatus Foreground(NativeJob job) => job.ForegroundAsync(default).GetAwaiter().GetResult();

    private static void SayOwner(string key, JobControl jc) =>
        Say(key, SpawnNativeView.ForegroundGroup(jc) == jc.OurGroup ? "owns" : "not");

    private static void SayEcho(string key, JobControl jc) =>
        Say(key, SpawnNativeView.Echo(jc) ? "echo" : "-echo");

    private static int ProbeClaim()
    {
        try
        {
            JobControl.Claim();
            Say("claim", "ok");
        }
        catch (NotSupportedException)
        {
            Say("claim", "unsupported");
        }
        return 0;
    }

    private static int ProbeForeground()
    {
        var jc = JobControl.Claim();
        var job = Job(jc, true, Cmd("sh", "-c", $"printf 'in-job: '; {OwnsTerminal}"));
        Say("state", Describe(Foreground(job)));
        SayOwner("ours", jc);
        return 0;
    }

    private static int ProbeStop()
    {
        var jc = JobControl.Claim();
        var job = Job(jc, true, Cmd("sh", "-c", "kill -TSTP $$; echo back"));
        Say("first", Describe(Foreground(job)));
        SayOwner("ours-after-stop", jc);
        Say("second", Describe(Foreground(job)));
        SayOwner("ours", jc);
        return 0;
    }

    private static int ProbeModes()
    {
        var jc = JobControl.Claim();
        var job = Job(jc, true, Cmd("sh", "-c",
            "stty -echo; kill -STOP $$; printf 'in-job: '; " +
            "stty -a | tr ' ;' '\\n\\n' | grep -x -e echo -e -echo"));
        Say("first", Describe(Foreground(job)));
        SayEcho("ours-after-stop", jc);
        Say("second", Describe(Foreground(job)));
        SayEcho("ours-after-done", jc);
        return 0;
    }

    private static int ProbeBackgroundRead()
    {
        var jc = JobControl.Claim();
        // Asked before the start: changes are kept from the first call on.
        var next = jc.NextChangeAsync(default);
        var job = Job(jc, false, Cmd("cat"));
        var change = next.GetAwaiter().GetResult();
        Say("change", Describe(change.Status));
        Say("foreground", Describe(Foreground(job)));
        SayOwner("ours", jc);
        return 0;
    }

    private static int ProbeFast()
    {
        var jc = JobControl.Claim();
        var job = Job(jc, true, Cmd("true"));
        Thread.Sleep(200);
        Say("state", Describe(Foreground(job)));
        SayOwner("ours", jc);
        SayEcho("modes", jc);
        return 0;
    }

    private static int ProbeRedirected()
    {
        var jc = JobControl.Claim();
        var job = NativeJob.Begin(jc, true);
        // Stdin is a pipe, as with `from-file`; stdout is the terminal.
        var child = RunChild.Start(
            RunStart.SetJob(RunStart.SetEnds(Cmd("sh", "-c", $"printf 'in-job: '; {OwnsTerminal}"), false, true), job),
            false);
        child.Input.Dispose();
        job.Finish();
        Say("state", Describe(Foreground(job)));
        SayOwner("ours", jc);
        return 0;
    }

    private static int ProbePartial()
    {
        var jc = JobControl.Claim();
        var job = NativeJob.Begin(jc, true);
        var first = RunChild.Start(RunStart.SetJob(RunStart.SetEnds(Cmd("sleep", "10"), true, false), job), false);
        try
        {
            RunChild.StartAfter(
                RunStart.SetJob(RunStart.SetEnds(Cmd("no-such-program-bjo-job"), false, true), job), first, false);
            Say("start", "started");
        }
        catch (Win32Exception e)
        {
            Say("start", e.NativeErrorCode.ToString());
            job.Abort();
        }
        int group = job.Id;
        bool gone = false;
        for (int i = 0; i < 100 && !gone; i++)
        {
            gone = !SpawnNativeView.GroupExists(group);
            if (!gone) Thread.Sleep(20);
        }
        Say("group-gone", gone.ToString());
        SayOwner("ours", jc);
        return 0;
    }

    private static int ProbeStopExit()
    {
        var jc = JobControl.Claim();
        var job = NativeJob.Begin(jc, false);
        var child = RunChild.Start(
            RunStart.SetJob(RunStart.SetEnds(Cmd("sh", "-c", "kill -STOP $$; exit 7"), false, false), job), false);
        child.Input.Dispose();
        // Not tracked yet: wait until the child has stopped, so that the
        // first `waitpid` sees the stop.
        for (int i = 0; i < 250 && SpawnNativeView.ProcessState(job.Id) != 'T'; i++) Thread.Sleep(20);
        job.Finish();
        Say("tracked", Describe(job.Status));
        job.Background();
        child.WaitForExitAsync(default).Wait(5000);
        for (int i = 0; i < 250 && job.Status.Kind != JobStatus.DoneKind; i++) Thread.Sleep(20);
        Say("end", Describe(job.Status));
        return 0;
    }

    private static int ProbeGrandchildren()
    {
        var jc = JobControl.Claim();
        string pidFile = Path.Combine(Path.GetTempPath(), $"bjo-job-grandchild-{Environment.ProcessId}");
        var job = NativeJob.Begin(jc, false);
        var child = RunChild.Start(
            RunStart.SetJob(RunStart.SetEnds(Cmd("sh", "-c", $"sleep 30 & echo $! > '{pidFile}'; wait"), false, false),
                            job), false);
        child.Input.Dispose();
        job.Finish();
        for (int i = 0; i < 250 && !File.Exists(pidFile); i++) Thread.Sleep(20);
        Thread.Sleep(100);
        int grandchild = int.Parse(File.ReadAllText(pidFile).Trim());
        File.Delete(pidFile);
        job.Signal(15);
        bool gone = false;
        for (int i = 0; i < 250 && !gone; i++)
        {
            gone = !Directory.Exists($"/proc/{grandchild}") || SpawnNativeView.ProcessState(grandchild) == 'Z';
            if (!gone) Thread.Sleep(20);
        }
        Say("grandchild-gone", gone.ToString());
        return 0;
    }

    private static int ProbeDoneJob()
    {
        var jc = JobControl.Claim();
        var job = NativeJob.Begin(jc, false);
        var child = RunChild.Start(RunStart.SetJob(Cmd("true"), job), false);
        child.Input.Dispose();
        job.Finish();
        child.WaitForExitAsync(default).Wait(5000);
        Say("state", Describe(job.Status));
        job.Signal(9);
        job.Background();
        Say("signals", "ignored");
        return 0;
    }

    private static int ProbeLeaderFirst()
    {
        var jc = JobControl.Claim();
        int same = 0;
        for (int round = 0; round < 50; round++)
        {
            var job = NativeJob.Begin(jc, false);
            var first = RunChild.Start(RunStart.SetJob(Cmd("true"), job), false);
            first.Input.Dispose();
            Thread.Sleep(5);
            var second = RunChild.StartAfter(RunStart.SetJob(Cmd("sleep", "0.2"), job), first, false);
            var third = RunChild.StartAfter(RunStart.SetJob(Cmd("cat"), job), second, false);
            bool oneGroup = SpawnNativeView.GroupOf(second) == job.Id && SpawnNativeView.GroupOf(third) == job.Id;
            job.Finish();
            third.Output.Dispose();
            third.WaitForExitAsync(default).Wait(5000);
            if (oneGroup) same++;
        }
        Say("one-group", $"{same} of 50");
        return 0;
    }

    private static int ProbeOptIn()
    {
        var jc = JobControl.Claim();
        for (int i = 0; i < 100; i++)
        {
            var job = NativeJob.Begin(jc, false);
            var child = RunChild.Start(RunStart.SetJob(Cmd("true"), job), false);
            child.Input.Dispose();
            job.Finish();
            child.WaitForExitAsync(default).Wait(5000);
        }
        Thread.Sleep(100);
        Say("kept-before", jc.PendingChanges.ToString());
        var next = jc.NextChangeAsync(default);
        var last = NativeJob.Begin(jc, false);
        var lastChild = RunChild.Start(RunStart.SetJob(Cmd("true"), last), false);
        lastChild.Input.Dispose();
        last.Finish();
        Say("after-asking", Describe(next.GetAwaiter().GetResult().Status));
        return 0;
    }
}

/// Reads process and terminal state for the job probes.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class SpawnNativeView
{
    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int tcgetpgrp(int fd);

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int tcgetattr(int fd, byte[] termios);

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int kill(int pid, int signal);

    public static int ForegroundGroup(JobControl jc) => tcgetpgrp(jc.TtyFd);

    /// ECHO is bit 0x8 of `c_lflag`, the fourth 32-bit field of `termios`.
    public static bool Echo(JobControl jc)
    {
        var t = new byte[1024];
        tcgetattr(jc.TtyFd, t);
        return (BitConverter.ToUInt32(t, 12) & 0x8) != 0;
    }

    public static bool GroupExists(int group) => kill(-group, 0) == 0;

    /// The state letter of `/proc/<pid>/stat`, or '?' when it is gone.
    public static char ProcessState(int pid) => Field(pid, 3)?[0] ?? '?';

    public static int GroupOf(RunChild child)
    {
        int pid = ((NativeChild)child).Pid;
        return int.TryParse(Field(pid, 5), out int g) ? g : -1;
    }

    // Fields after the command name, which is in parentheses and may hold spaces.
    private static string? Field(int pid, int field)
    {
        try
        {
            string stat = File.ReadAllText($"/proc/{pid}/stat");
            var rest = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return rest[field - 3];
        }
        catch (IOException)
        {
            return null;
        }
    }
}
