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

using System.Reflection;
using System.Runtime.Loader;

namespace Bjolang.Runtime;

/// <summary>One diagnostic of an entry that did not compile.</summary>
[NonUserCode]
public sealed class ReplMessage {
    /// <summary>The message, as the REPL prints it. It can name a file and position of its own.</summary>
    public string Text { get; }
    /// <summary>The line in the entry's text, from 1, or 0 when not known.</summary>
    public int Line { get; }
    /// <summary>The column in the line, from 1, or 0 when not known.</summary>
    public int Column { get; }
    /// <summary>An error, or a warning.</summary>
    public bool IsError { get; }

    public ReplMessage(string text, int line, int column, bool isError) {
        Text = text;
        Line = line;
        Column = column;
        IsError = isError;
    }
}

/// <summary>What one entry of a hosted REPL session did.</summary>
/// <remarks>
/// <list type="bullet">
///   <item><see cref="Kind"/> says which of the other fields are set.</item>
///   <item><see cref="Output"/> is what the REPL would have written to a
///   terminal for the entry: diagnostics as text, notes, the value as
///   <c>written</c> shows it, the names defined. What the entry itself writes
///   goes to the program's ports, not here.</item>
/// </list>
/// </remarks>
[NonUserCode]
public sealed class ReplOutcome {
    /// <summary>An expression with a value: <see cref="Value"/> and <see cref="Shown"/>.</summary>
    public const int Value = 0;
    /// <summary>An expression without a value: it returned <c>unit</c> or <c>void</c>.</summary>
    public const int Done = 1;
    /// <summary>A group of definitions: <see cref="Names"/>.</summary>
    public const int Defined = 2;
    /// <summary>The entry did not read or compile: <see cref="Messages"/>.</summary>
    public const int Failed = 3;
    /// <summary>The entry raised while it ran: <see cref="Exception"/>.</summary>
    public const int Raised = 4;
    /// <summary>Nothing ran: an empty entry, or a signature that waits for its definition.</summary>
    public const int Nothing = 5;

    public int Kind { get; }
    public object? Result { get; }
    public string Shown { get; }
    public string[] Names { get; }
    public ReplMessage[] Messages { get; }
    public Exception? Exception { get; }
    public string Output { get; }

    public ReplOutcome(int kind, object? result, string shown, string[] names,
                       ReplMessage[] messages, Exception? exception, string output) {
        Kind = kind;
        Result = result;
        Shown = shown;
        Names = names;
        Messages = messages;
        Exception = exception;
        Output = output;
    }
}

/// <summary>A REPL session that a program holds. The compiler implements it.</summary>
/// <remarks>
/// <list type="bullet">
///   <item>An entry is compiled as the REPL compiles it: one assembly per
///   entry, loaded into the program's process. Later entries see the names
///   that earlier ones defined.</item>
///   <item>The entries share the program's assemblies: the runtime, the
///   standard library and the program's own modules. A value of a type the
///   program declares can go from an entry to the program.</item>
///   <item>Entries run one at a time: <see cref="Evaluate"/> holds a lock for
///   the whole process.</item>
/// </list>
/// </remarks>
public interface IReplSession : IDisposable {
    /// <summary>Compiles and runs one entry: a group of definitions, or one expression.</summary>
    ReplOutcome Evaluate(string text);
    /// <summary>Whether an entry of the session defines <paramref name="name"/>.</summary>
    bool IsBound(string name);
    /// <summary>
    /// What could be written at the end of <paramref name="text"/>, as the
    /// REPL's Tab offers it. While an entry is being evaluated, it has no
    /// candidates and <see cref="ReplCompletion.Busy"/> is true: the caller is
    /// a keystroke, and does not wait.
    /// </summary>
    ReplCompletion Complete(string text);
    /// <summary>
    /// Whether the next entry could write <paramref name="name"/>: a binding
    /// it sees (an import, an entry, a builtin) or a special form. 1 for yes,
    /// 0 for no, and -1 while an entry is being evaluated.
    /// </summary>
    int Knows(string name);
}

/// <summary>The candidates of <see cref="IReplSession.Complete"/>.</summary>
/// <remarks>
/// <list type="bullet">
///   <item><see cref="Prefix"/> is the end of the text that a candidate
///   replaces: the symbol before the end.</item>
///   <item><see cref="Names"/> are sorted. <see cref="Descriptions"/> has one
///   for each: the signature, the summary of the doc, and where the name is
///   from.</item>
///   <item><see cref="Busy"/>: an entry was being evaluated, so nothing was
///   looked up.</item>
/// </list>
/// </remarks>
[NonUserCode]
public sealed class ReplCompletion {
    public string Prefix { get; }
    public string[] Names { get; }
    public string[] Descriptions { get; }
    public bool Busy { get; }

    public ReplCompletion(string prefix, string[] names, string[] descriptions, bool busy) {
        Prefix = prefix;
        Names = names;
        Descriptions = descriptions;
        Busy = busy;
    }

    /// <summary>The completion of a session that was busy.</summary>
    public static readonly ReplCompletion WhileBusy = new("", [], [], true);
}

/// <summary>A session that <see cref="ReplHost.OpenInBackground"/> is opening.</summary>
[NonUserCode]
public sealed class ReplPending {
    internal readonly Task<(IReplSession Session, ReplOutcome First)> Opening;

    internal ReplPending(Task<(IReplSession, ReplOutcome)> opening) {
        Opening = opening;
    }
}

/// <summary>Why <see cref="ReplHost"/> could not do what it was asked.</summary>
[NonUserCode]
public sealed class ReplHostException : Exception {
    /// <summary>No compiler at the path, or no path was found.</summary>
    public const int NoCompiler = 0;
    /// <summary>The compiler is of another build than the program's runtime.</summary>
    public const int OtherBuild = 1;
    /// <summary>The compiler could not be loaded or started.</summary>
    public const int BadCompiler = 2;
    /// <summary><see cref="ReplHost.ValueAs{T}"/> of an outcome without a value.</summary>
    public const int NotAValue = 3;
    /// <summary><see cref="ReplHost.ValueAs{T}"/> of a value of another type.</summary>
    public const int WrongType = 4;

    public int Kind { get; }

    public ReplHostException(int kind, string message, Exception? inner = null) : base(message, inner) {
        Kind = kind;
    }
}

/// <summary>
/// Opens REPL sessions in this process, with the compiler loaded as a
/// library.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>The compiler is <c>Bjolang.dll</c>: the path given, else
///   <c>$BJOLANG_COMPILER</c>, else the one beside this runtime assembly
///   (<c>bin/compiler</c> holds both).</item>
///   <item>It is loaded once, into a load context of its own. An assembly the
///   program can load comes from the program, so the compiler and the entries
///   share the program's runtime. The compiler's own dependencies (FSharp.Core,
///   Roslyn) come from its directory.</item>
///   <item>The compiler must be of the build whose runtime the program runs:
///   <see cref="Open"/> raises <see cref="ReplHostException.OtherBuild"/>
///   when it is not.</item>
///   <item>A program compiled with Native AOT cannot load the compiler.</item>
/// </list>
/// </remarks>
[NonUserCode]
public static class ReplHost {
    private static readonly object loading = new();
    private static Assembly? compiler;
    private static string? compilerPath;

    /// <summary>The compiler <see cref="Open"/> takes when given none, or <c>""</c>.</summary>
    public static string DefaultCompiler() {
        var fromEnvironment = Environment.GetEnvironmentVariable("BJOLANG_COMPILER");
        if (!string.IsNullOrEmpty(fromEnvironment)) return Path.GetFullPath(fromEnvironment);
        var runtime = typeof(BjolangRuntime).Assembly.Location;
        if (string.IsNullOrEmpty(runtime)) return "";
        var beside = Path.Combine(Path.GetDirectoryName(runtime) ?? ".", "Bjolang.dll");
        return File.Exists(beside) ? beside : "";
    }

    /// <summary>Opens a session.</summary>
    /// <param name="compilerPath">The compiler's <c>Bjolang.dll</c>, or <c>""</c> for <see cref="DefaultCompiler"/>.</param>
    /// <param name="rootsFile">A package's roots file (<c>.bjo/roots</c>), for entries that import its modules, or <c>""</c>.</param>
    /// <returns>The session. Raises <see cref="ReplHostException"/>.</returns>
    public static IReplSession Open(string compilerPath, string rootsFile) {
        var path = compilerPath == "" ? DefaultCompiler() : Path.GetFullPath(compilerPath);
        if (path == "" || !File.Exists(path))
            throw new ReplHostException(ReplHostException.NoCompiler,
                path == "" ? "no Bjolang compiler: set BJOLANG_COMPILER to its Bjolang.dll"
                           : $"{path}: no such file");

        var assembly = Load(path);
        var hosting = assembly.GetType("Bjolang.Repl")?.GetMethod("OpenHosted", BindingFlags.Public | BindingFlags.Static)
            ?? throw new ReplHostException(ReplHostException.BadCompiler,
                   $"{path}: this compiler cannot be hosted (no Bjolang.Repl.OpenHosted)");
        try {
            return (IReplSession)hosting.Invoke(null, [rootsFile])!;
        } catch (TargetInvocationException e) when (e.InnerException is not null) {
            throw e.InnerException is ReplHostException r
                ? r
                : new ReplHostException(ReplHostException.BadCompiler, e.InnerException.Message, e.InnerException);
        }
    }

    /// <summary>
    /// Starts <see cref="Open"/> on a pool thread, and compiles a first entry
    /// there, so that the caller's first entry does not wait for the
    /// compiler to start: some 70 ms to open, and 550 ms for the first entry.
    /// </summary>
    /// <param name="first">The first entry, such as the session's imports. <c>"0"</c> when the caller has none.</param>
    /// <returns>At once. <see cref="Wait"/> returns the session, and <see cref="First"/> what the first entry did.</returns>
    public static ReplPending OpenInBackground(string compilerPath, string rootsFile, string first) =>
        new(Task.Run([NonUserCode] () => {
            var session = Open(compilerPath, rootsFile);
            var outcome = session.Evaluate(first);
            return (session, outcome);
        }));

    /// <summary>Waits until <see cref="OpenInBackground"/> is done.</summary>
    /// <returns>The session. Raises the <see cref="ReplHostException"/> that opening raised, each time it is called.</returns>
    public static IReplSession Wait(ReplPending pending) => Opened(pending).Session;

    /// <summary>Waits until <see cref="OpenInBackground"/> is done.</summary>
    /// <returns>What its first entry did. Raises as <see cref="Wait"/> does.</returns>
    public static ReplOutcome First(ReplPending pending) => Opened(pending).First;

    private static (IReplSession Session, ReplOutcome First) Opened(ReplPending pending) {
        try {
            return pending.Opening.GetAwaiter().GetResult();
        } catch (Exception e) when (e is not ReplHostException) {
            throw new ReplHostException(ReplHostException.BadCompiler, e.Message, e);
        }
    }

    /// <summary>Whether <see cref="OpenInBackground"/> is done, so that <see cref="Wait"/> returns at once.</summary>
    public static bool IsDone(ReplPending pending) => pending.Opening.IsCompleted;

    /// <summary><see cref="IReplSession.Evaluate"/>, for a caller that imports static methods.</summary>
    public static ReplOutcome Evaluate(IReplSession session, string text) => session.Evaluate(text);

    /// <summary><see cref="IReplSession.IsBound"/>, for a caller that imports static methods.</summary>
    public static bool IsBound(IReplSession session, string name) => session.IsBound(name);

    /// <summary><see cref="IReplSession.Complete"/>, for a caller that imports static methods.</summary>
    public static ReplCompletion Complete(IReplSession session, string text) => session.Complete(text);

    /// <summary><see cref="IReplSession.Knows"/>, for a caller that imports static methods.</summary>
    public static int Knows(IReplSession session, string name) => session.Knows(name);

    /// <summary>Ends a session and removes its entries' files. Its loaded code stays loaded.</summary>
    public static void Close(IReplSession session) => session.Dispose();

    /// <summary>
    /// The value of an outcome as a <typeparamref name="T"/>. Raises
    /// <see cref="ReplHostException"/> for an outcome without a value, or with
    /// a value of another type.
    /// </summary>
    public static T ValueAs<T>(ReplOutcome outcome) {
        if (outcome.Kind != ReplOutcome.Value)
            throw new ReplHostException(ReplHostException.NotAValue, "the entry has no value");
        if (outcome.Result is T value) return value;
        var found = outcome.Result?.GetType().FullName ?? "null";
        throw new ReplHostException(ReplHostException.WrongType,
            $"the entry's value is a {found}, not a {typeof(T).FullName}");
    }

    /// <summary>The compiler's assembly, loaded the first time.</summary>
    private static Assembly Load(string path) {
        lock (loading) {
            if (compiler is not null) {
                if (compilerPath != path)
                    throw new ReplHostException(ReplHostException.BadCompiler,
                        $"{path}: this process has loaded the compiler at {compilerPath}");
                return compiler;
            }
            try {
                compiler = new CompilerContext(path).LoadFromAssemblyPath(path);
                compilerPath = path;
                return compiler;
            } catch (Exception e) when (e is BadImageFormatException or FileLoadException or NotSupportedException) {
                throw new ReplHostException(ReplHostException.BadCompiler, $"{path}: {e.Message}", e);
            }
        }
    }

    /// <summary>
    /// The compiler's context: the program's assemblies first, then the
    /// compiler's dependencies, by its <c>.deps.json</c>.
    /// </summary>
    [NonUserCode]
    private sealed class CompilerContext : AssemblyLoadContext {
        private readonly AssemblyDependencyResolver resolver;

        public CompilerContext(string path) : base("Bjolang compiler") {
            resolver = new AssemblyDependencyResolver(path);
        }

        protected override Assembly? Load(AssemblyName name) {
            try {
                return Default.LoadFromAssemblyName(name);
            } catch (FileNotFoundException) {
            } catch (FileLoadException) {
            }
            var path = resolver.ResolveAssemblyToPath(name);
            return path is null ? null : LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string name) {
            var path = resolver.ResolveUnmanagedDllToPath(name);
            return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}
