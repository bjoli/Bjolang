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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bjolang.Runtime.Spawn;
using BjoString;
using static Bjoml.Tests.Harness;

namespace Bjoml.Tests;

/// <summary>
/// The posix_spawn backend of <c>(std run)</c>. Skipped where the backend is
/// not used (not Linux, or <c>BJOLANG_RUN_BACKEND=process</c>).
/// </summary>
public static class SpawnTests
{
    public static void RunAll()
    {
        Section("posix_spawn backend");
        if (!RunChild.Native)
        {
            Console.WriteLine("  (skipped: the native backend is not in use here)");
            return;
        }
        Run("the native constants match the C headers", Constants);
        Run("a child sees only descriptors 0, 1 and 2", OnlyStdio);
        Run("a child gets the default SIGPIPE", DefaultSigpipe);
        Run("a child killed by a signal exits with 128 + n", Signaled);
        Run("an environment change made in .NET reaches the child", EnvironmentReachesChild);
        Run("a PATH change made in .NET is used to find the program", PathChange);
        Run("a missing program raises Win32Exception 2", Missing);
        Run("kill before exit gives 137, kill after exit does nothing", Kill);
        Run("two children share a kernel pipe", KernelPipe);
        Run("standard error is a pipe when asked for", StandardError);
        Run("200 children at once are each reaped once", ManyChildren, timeoutMs: 60_000);
        Run("Process children and native children do not lose each other's status", MixedWithProcess, timeoutMs: 30_000);
        Run("a child that uses the terminal gets its normal settings after Console reads keys",
            TerminalSettings, timeoutMs: 60_000);
    }

    private static Utf8String U(string s) => Utf8String.FromUtf16(s);

    private static RunStart Cmd(string program, params string[] args)
    {
        var start = RunStart.Create(U(program));
        foreach (var a in args) RunStart.AddArgument(start, U(a));
        return start;
    }

    private static string ReadAll(Stream s)
    {
        using var reader = new StreamReader(s, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// Runs a command with stdin closed and returns its stdout and exit code.
    private static (string output, int code) Capture(RunStart start)
    {
        var child = RunChild.Start(start, redirectErrors: false);
        child.Input.Dispose();
        string text = ReadAll(child.Output);
        child.WaitForExitAsync(CancellationToken.None).Wait();
        return (text, child.ExitCode);
    }

    private static void Constants()
    {
        var (killList, _) = Capture(Cmd("sh", "-c", "kill -l KILL; kill -l STOP; kill -l CHLD"));
        AssertEqual("9\n19\n17\n", killList, "signal numbers");
    }

    private static void OnlyStdio()
    {
        // `ls` of /proc/self/fd also lists the descriptor ls opened to read
        // the directory, so list it from a shell that opens nothing else.
        var (fds, code) = Capture(Cmd("sh", "-c", "cd /proc/self/fd && echo *"));
        AssertEqual(0, code, "exit code");
        var listed = fds.Trim().Split(' ').Select(int.Parse).OrderBy(n => n).ToArray();
        // sh may hold one more descriptor for the directory it read.
        Assert(listed.Take(3).SequenceEqual(new[] { 0, 1, 2 }), $"0, 1, 2 open: {fds}");
        Assert(listed.Length <= 4, $"no inherited descriptors: {fds}");
    }

    private static void DefaultSigpipe()
    {
        var yes = RunChild.Start(Cmd("yes"), false);
        yes.Input.Dispose();
        var head = RunChild.StartAfter(Cmd("head", "-n", "1"), yes, false);
        Assert(head.TookUpstream, "head reads yes's pipe directly");
        AssertEqual("y\n", ReadAll(head.Output), "head's output");
        head.WaitForExitAsync(CancellationToken.None).Wait();
        yes.WaitForExitAsync(CancellationToken.None).Wait();
        AssertEqual(0, head.ExitCode, "head's code");
        AssertEqual(141, yes.ExitCode, "yes is killed by SIGPIPE");
    }

    private static void Signaled()
    {
        var (_, code) = Capture(Cmd("sh", "-c", "kill -TERM $$"));
        AssertEqual(143, code, "128 + SIGTERM");
    }

    private static void EnvironmentReachesChild()
    {
        Environment.SetEnvironmentVariable("BJO_SPAWN_TEST", "räksmörgås");
        try
        {
            var (text, _) = Capture(Cmd("sh", "-c", "printf %s \"$BJO_SPAWN_TEST\""));
            AssertEqual("räksmörgås", text, "the variable");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BJO_SPAWN_TEST", null);
        }
    }

    private static void PathChange()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"bjo-spawn-{Environment.ProcessId}");
        Directory.CreateDirectory(dir);
        string tool = Path.Combine(dir, "bjo-spawn-probe");
        File.WriteAllText(tool, "#!/bin/sh\necho found\n");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string? old = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", dir + ":" + old);
        try
        {
            var (text, code) = Capture(Cmd("bjo-spawn-probe"));
            AssertEqual("found\n", text, "the probe ran");
            AssertEqual(0, code, "exit code");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", old);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void Missing()
    {
        try
        {
            RunChild.Start(Cmd("no-such-program-bjo-spawn"), false);
            Assert(false, "the start should raise");
        }
        catch (Win32Exception e)
        {
            AssertEqual(2, e.NativeErrorCode, "ENOENT");
            Assert(e.Message.Contains("no-such-program-bjo-spawn"), $"the message names the program: {e.Message}");
        }
    }

    private static void Kill()
    {
        var sleeper = RunChild.Start(Cmd("sleep", "30"), false);
        sleeper.Kill();
        Assert(sleeper.WaitForExitAsync(CancellationToken.None).Wait(5000), "killed child exits");
        AssertEqual(137, sleeper.ExitCode, "128 + SIGKILL");
        sleeper.Kill();

        var quick = RunChild.Start(Cmd("true"), false);
        quick.Input.Dispose();
        quick.WaitForExitAsync(CancellationToken.None).Wait();
        quick.Kill();
        AssertEqual(0, quick.ExitCode, "exit code is kept");
    }

    private static void KernelPipe()
    {
        var first = RunChild.Start(Cmd("printf", "b\\na\\nc\\n"), false);
        first.Input.Dispose();
        var second = RunChild.StartAfter(Cmd("sort"), first, false);
        var third = RunChild.StartAfter(Cmd("tr", "a-z", "A-Z"), second, false);
        Assert(second.TookUpstream && third.TookUpstream, "both took their upstream");
        AssertEqual("A\nB\nC\n", ReadAll(third.Output), "the pipeline's output");
        Task.WaitAll(first.WaitForExitAsync(default), second.WaitForExitAsync(default), third.WaitForExitAsync(default));
        AssertEqual(0, first.ExitCode + second.ExitCode + third.ExitCode, "all succeed");
    }

    private static void StandardError()
    {
        var child = RunChild.Start(Cmd("sh", "-c", "echo out; echo err >&2; exit 3"), redirectErrors: true);
        child.Input.Dispose();
        var errors = Task.Run(() => ReadAll(child.Errors));
        AssertEqual("out\n", ReadAll(child.Output), "stdout");
        AssertEqual("err\n", errors.Result, "stderr");
        child.WaitForExitAsync(default).Wait();
        AssertEqual(3, child.ExitCode, "exit code");
    }

    private static void ManyChildren()
    {
        var children = Enumerable.Range(0, 200)
            .Select(i => RunChild.Start(Cmd("sh", "-c", $"exit {i % 50}"), false))
            .ToArray();
        foreach (var c in children) c.Input.Dispose();
        Assert(Task.WaitAll(children.Select(c => c.WaitForExitAsync(default)).ToArray(), 50_000), "all exit");
        for (int i = 0; i < children.Length; i++)
        {
            AssertEqual(i % 50, children[i].ExitCode, $"child {i}");
        }
    }

    internal const string ProbeArgument = "--spawn-probe";

    private const string TerminalModes =
        "stty -a </dev/tty | tr ' ;' '\\n\\n' | grep -E '^-?(icanon|echo)$' | tr '\\n' ' '";

    /// Runs one probe in this process. Started by <see cref="RunProbe"/>
    /// inside a pseudo-terminal.
    internal static int Probe(string name) => name switch
    {
        "terminal" => TerminalProbe(),
        _ => OperatingSystem.IsLinux() ? JobTests.Probe(name) : 2,
    };

    /// Prints the terminal modes that two children see after
    /// <c>Console.KeyAvailable</c> has put the terminal in .NET's mode:
    /// - one whose stderr is the terminal, so it uses the terminal;
    /// - one whose stderr is a pipe, started after the first is reaped.
    private static int TerminalProbe()
    {
        _ = Console.KeyAvailable;
        Console.Out.Write("uses: ");
        Console.Out.WriteLine(Modes(redirectErrors: false));
        Console.Out.Write("after: ");
        Console.Out.WriteLine(Modes(redirectErrors: true));
        return 0;
    }

    private static string Modes(bool redirectErrors)
    {
        var child = RunChild.Start(Cmd("sh", "-c", TerminalModes), redirectErrors);
        child.Input.Dispose();
        var errors = redirectErrors ? Task.Run(() => ReadAll(child.Errors)) : Task.FromResult("");
        string text = ReadAll(child.Output).Trim();
        errors.Wait();
        child.WaitForExitAsync(default).Wait();
        return text;
    }

    /// True when <c>script(1)</c> is there to make a pseudo-terminal.
    internal static bool CanRunProbes => File.Exists("/usr/bin/script");

    /// Runs this test program as <c>--spawn-probe name</c> under
    /// <c>script(1)</c>, in a new session whose terminal is a
    /// pseudo-terminal. Returns what the probe and its children wrote to the
    /// terminal, without escape sequences and carriage returns.
    /// - <paramref name="input"/> is typed into the terminal at the start.
    /// - <paramref name="environment"/> is added to the probe's environment.
    internal static string RunProbe(string name, string input = "",
                                    params (string Name, string Value)[] environment)
    {
        string self = Environment.ProcessPath!;
        string command = Path.GetFileNameWithoutExtension(self) == "dotnet"
            ? $"'{self}' '{typeof(SpawnTests).Assembly.Location}' {ProbeArgument} {name}"
            : $"'{self}' {ProbeArgument} {name}";
        var info = new ProcessStartInfo("script", new[] { "-qec", command, "/dev/null" })
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        foreach (var (key, value) in environment) info.Environment[key] = value;
        using var script = Process.Start(info)!;
        script.StandardInput.Write(input);
        script.StandardInput.Flush();
        // .NET writes the keypad escape sequence each time it sets its mode.
        string output = System.Text.RegularExpressions.Regex.Replace(
            script.StandardOutput.ReadToEnd(), @"\x1b(\[[?0-9;]*[A-Za-z]|[=>])", "");
        script.WaitForExit();
        script.StandardInput.Close();
        return output.Replace("\r", "");
    }

    private static void TerminalSettings()
    {
        if (!CanRunProbes)
        {
            Console.WriteLine("    (skipped: no script(1) for a pseudo-terminal)");
            return;
        }
        string output = RunProbe("terminal");
        Assert(output.Contains("uses: icanon echo"), $"the child that uses the terminal: {output}");
        Assert(output.Contains("after: -icanon -echo"), $".NET's mode is back after it: {output}");
    }

    private static void MixedWithProcess()
    {
        for (int round = 0; round < 20; round++)
        {
            var native = RunChild.Start(Cmd("sh", "-c", "exit 7"), false);
            native.Input.Dispose();
            using var process = Process.Start(new ProcessStartInfo("sh", new[] { "-c", "exit 5" }))!;
            process.WaitForExit();
            Assert(native.WaitForExitAsync(default).Wait(5000), $"round {round}: native child exits");
            AssertEqual(7, native.ExitCode, $"round {round}: native code");
            AssertEqual(5, process.ExitCode, $"round {round}: Process code");
        }
    }
}
