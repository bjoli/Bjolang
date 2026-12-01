// One command of `(std run)`, started by one of two backends.

using System.ComponentModel;
using System.Diagnostics;
using BjoString;

namespace Bjolang.Runtime.Spawn;

/// <summary>A program, its arguments and how it connects, collected before the start.</summary>
/// <remarks>
/// <list type="bullet">
/// <item>By default stdin and stdout are pipes to us. <see cref="SetEnds"/>
/// makes either one this process's own descriptor instead.</item>
/// <item><see cref="SetErrorsToOutput"/> makes stderr go where stdout goes:
/// the pipe to us, or this process's stdout. The caller does not also
/// redirect stderr.</item>
/// <item><see cref="SetJob"/> makes the command a member of a job: its
/// process group, its terminal, and its stop and continue states. Native
/// backend only.</item>
/// </list>
/// </remarks>
[NonUserCode]
public sealed class RunStart {
    internal Utf8String Program { get; }
    internal List<Utf8String> Arguments { get; } = new();
    internal bool InheritInput { get; private set; }
    internal bool InheritOutput { get; private set; }
    internal NativeJob? Job { get; private set; }
    internal bool ErrorsToOutput { get; private set; }

    private RunStart(Utf8String program) => Program = program;

    public static RunStart Create(Utf8String program) => new(program);

    public static RunStart AddArgument(RunStart start, Utf8String argument) {
        start.Arguments.Add(argument);
        return start;
    }

    /// Stdin (<paramref name="input"/>) and stdout (<paramref name="output"/>)
    /// are this process's, not pipes. An inherited stdin is ignored when the
    /// command reads the command before it.
    public static RunStart SetEnds(RunStart start, bool input, bool output) {
        start.InheritInput = input;
        start.InheritOutput = output;
        return start;
    }

    /// Stderr goes where stdout goes, as `2>&1` in a shell.
    public static RunStart SetErrorsToOutput(RunStart start, bool errorsToOutput) {
        start.ErrorsToOutput = errorsToOutput;
        return start;
    }

    public static RunStart SetJob(RunStart start, NativeJob job) {
        start.Job = job;
        return start;
    }
}

/// <summary>
/// A started command of <c>(std run)</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Backends: <c>posix_spawn</c> on Linux (x86-64 and arm64), and
/// <see cref="Process"/> everywhere else. <c>BJOLANG_RUN_BACKEND=process</c>
/// forces <see cref="Process"/>. The native backend is also not used when
/// this process started with SIGCHLD ignored, because the runtime then
/// reaps every child itself, nor when the runtime has no way to share the
/// terminal settings with <see cref="Process"/> (see
/// <see cref="ChildTerminal"/>).</item>
/// <item><see cref="Input"/>, <see cref="Output"/> and <see cref="Errors"/>
/// are our ends of the child's pipes. Each is the caller's to close. Each
/// raises <see cref="InvalidOperationException"/> when that end is
/// inherited, not a pipe.</item>
/// <item><see cref="StartAfter"/> connects the new child's stdin directly to
/// the upstream child's stdout when both are native. Then
/// <see cref="TookUpstream"/> is true, the new child has no
/// <see cref="Input"/>, and the upstream's <see cref="Output"/> is closed and
/// must not be read.</item>
/// <item><see cref="Kill"/> never raises.</item>
/// <item>Start failures raise <see cref="Win32Exception"/> (error 2 when the
/// program is not found) or <see cref="InvalidOperationException"/>, as
/// <see cref="Process.Start(ProcessStartInfo)"/> does.</item>
/// </list>
/// </remarks>
[NonUserCode]
public abstract class RunChild {
    private static readonly bool UseNative = ChooseNative();

    /// True when this process starts commands with <c>posix_spawn</c>.
    public static bool Native => UseNative;

    public bool TookUpstream { get; protected init; }

    public abstract Stream Input { get; }

    public abstract Stream Output { get; }

    public abstract Stream Errors { get; }

    public abstract Task WaitForExitAsync(CancellationToken cancel);

    /// The exit code; 128 + n for a child killed by signal n.
    public abstract int ExitCode { get; }

    public abstract void Kill();

    // `OperatingSystem.IsLinux()` is already part of `UseNative`. It is
    // repeated so that the platform analyzer sees the guard.
    public static RunChild Start(RunStart start, bool redirectErrors) =>
        UseNative && OperatingSystem.IsLinux()
            ? NativeChild.Launch(start, null, redirectErrors)
            : start.Job is null
                ? ProcessChild.Launch(start, redirectErrors)
                : throw new InvalidOperationException("A job needs the posix_spawn backend.");

    public static RunChild StartAfter(RunStart start, RunChild upstream, bool redirectErrors) =>
        UseNative && OperatingSystem.IsLinux() && upstream is NativeChild n && n.CanHandOverOutput
            ? NativeChild.Launch(start, n, redirectErrors)
            : Start(start, redirectErrors);

    private static unsafe bool ChooseNative() {
        if (Environment.GetEnvironmentVariable("BJOLANG_RUN_BACKEND") == "process") return false;
        if (!OperatingSystem.IsLinux()) return false;
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        if (arch != System.Runtime.InteropServices.Architecture.X64
            && arch != System.Runtime.InteropServices.Architecture.Arm64) {
            return false;
        }
        if (!ChildTerminal.Available) return false;
        try {
            // The handler is the first field of `struct sigaction` in glibc
            // and musl.
            byte* old = stackalloc byte[SpawnNative.OpaqueSize];
            if (SpawnNative.sigaction(SpawnNative.SIGCHLD, null, old) != 0) return false;
            return *(nint*)old != SpawnNative.SIG_IGN;
        } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) {
            return false;
        }
    }
}

/// <summary>A child started with <see cref="Process"/>.</summary>
[NonUserCode]
internal sealed class ProcessChild : RunChild {
    private readonly Process process;
    private readonly bool redirectErrors;
    private readonly Stream? merged;

    private ProcessChild(Process process, bool redirectErrors, Stream? merged) {
        this.process = process;
        this.redirectErrors = redirectErrors;
        this.merged = merged;
    }

    internal static ProcessChild Launch(RunStart start, bool redirectErrors) {
        // `UseShellExecute` off is what makes redirection legal, and what makes
        // the program name resolve against PATH rather than against a desktop
        // association. `ArgumentList`, not `Arguments`: an argument stays one
        // argument, whatever it contains.
        var settings = new ProcessStartInfo(start.Program.ToString()) {
            UseShellExecute = false,
            RedirectStandardInput = !start.InheritInput,
            RedirectStandardOutput = !start.InheritOutput,
            RedirectStandardError = redirectErrors || start.ErrorsToOutput,
        };
        foreach (var a in start.Arguments) settings.ArgumentList.Add(a.ToString());
        var process = Process.Start(settings)
            ?? throw new InvalidOperationException($"'{start.Program}' did not start a process.");
        Stream? merged = null;
        if (start.ErrorsToOutput && !redirectErrors) {
            merged = start.InheritOutput
                ? CopyErrorsToOurOutput(process)
                : MergeOutputs(process);
        }
        return new ProcessChild(process, redirectErrors, merged);
    }

    /// `2>&1` with a piped stdout: copies stdout and stderr into one pipe in
    /// memory, and returns its reader. The pipe ends when both streams end.
    /// When the reader stops reading, both copies stop and close the child's
    /// streams, so the child gets a broken pipe.
    private static Stream MergeOutputs(Process process) {
        var pipe = new System.IO.Pipelines.Pipe();
        var gate = new SemaphoreSlim(1, 1);
        var outCopy = CopyInto(process.StandardOutput.BaseStream, pipe.Writer, gate);
        var errCopy = CopyInto(process.StandardError.BaseStream, pipe.Writer, gate);
        _ = Task.WhenAll(outCopy, errCopy).ContinueWith(
            [NonUserCode] (_) => pipe.Writer.Complete(), TaskScheduler.Default);
        return pipe.Reader.AsStream();
    }

    /// `2>&1` with an inherited stdout: copies stderr to this process's
    /// stdout. Returns null: the child has no output stream for us.
    private static Stream? CopyErrorsToOurOutput(Process process) {
        var ours = Console.OpenStandardOutput();
        _ = CopyToOurs(process.StandardError.BaseStream, ours);
        return null;
    }

    private static async Task CopyToOurs(Stream from, Stream to) {
        try {
            await from.CopyToAsync(to).ConfigureAwait(false);
        } catch (IOException) {
            // Our stdout is closed: the child's stderr is dropped.
        } finally {
            // `to` is this process's stdout, which stays open.
            from.Dispose();
        }
    }

    /// Copies `from` into `to` a block at a time. `gate` makes the writes of
    /// two copies into one writer take turns.
    private static async Task CopyInto(Stream from, System.IO.Pipelines.PipeWriter to, SemaphoreSlim gate) {
        var buffer = new byte[8192];
        try {
            while (true) {
                int n = await from.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (n == 0) break;
                await gate.WaitAsync().ConfigureAwait(false);
                System.IO.Pipelines.FlushResult result;
                try {
                    result = await to.WriteAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
                } finally {
                    gate.Release();
                }
                if (result.IsCompleted) break;
            }
        } catch (IOException) {
            // The child's stream failed: the merged output ends here.
        } finally {
            from.Dispose();
        }
    }

    public override Stream Input => process.StandardInput.BaseStream;

    public override Stream Output => merged ?? process.StandardOutput.BaseStream;

    public override Stream Errors => redirectErrors
        ? process.StandardError.BaseStream
        : throw new InvalidOperationException("The child's standard error is inherited, not a pipe to us.");

    public override Task WaitForExitAsync(CancellationToken cancel) => process.WaitForExitAsync(cancel);

    public override int ExitCode => process.ExitCode;

    public override void Kill() {
        try {
            process.Kill();
        } catch (Exception e) when (e is InvalidOperationException or NotSupportedException or Win32Exception) {
            // Already exited, which is the ordinary case when a later stage
            // fails to start.
        }
    }
}
