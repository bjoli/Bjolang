(* This Source Code Form is subject to the terms of the Mozilla Public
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
 *)

/// The command line, and nothing else.
///
/// What a compilation *is* lives in `Build`, so that building an imported
/// module is a call rather than a process.
module Bjolang.Program

open Bjolang
open System.IO

/// Ends the process with `code`, or, in a server, ends the compile: see
/// `Serve.ExitRequested`. Shadows `exit` for the rest of this file, so that a
/// rejected argument does not end a server.
let private exit (code: int) : 'a =
    if Serve.serving then raise (Serve.ExitRequested code) else Operators.exit code

type CompilerOptions =
    { /// The files named on the command line, in the order they appeared.
      ///
      /// A list rather than an `option`, because a batch takes many. Outside
      /// of `--batch`, more than one is still an error.
      InputFiles: string list
      IsLibrary: bool
      Debug: bool
      Repl: bool
      /// Compile all input files in this process instead of one each.
      Batch: bool
      /// Skip the input files that already have a current `.dll`. Implies
      /// library building: the question `Pipeline.ensureLibrary` answers is whether a
      /// library needs to be rebuilt.
      IfStale: bool
      /// File to read additional input files from, one per line.
      FilesFrom: string option
      /// File to write the batch's report to. `-` means stdout.
      Report: string option
      /// `--emit-cs`: where the generated C# goes.
      EmitCs: string option
      /// `--dump-ast`: where the typed AST goes.
      DumpAst: string option
      /// `--emit-cs-beside`: each input's C# beside it.
      EmitCsBeside: bool
      /// Run the frontend over each input and stop, generating nothing.
      Check: bool
      /// `--raises`: a check that also prints what each definition of each
      /// input can raise (`RaiseGraph.report`).
      Raises: bool

      /// The roots file `--roots` named, as it was written.
      ///
      /// Kept as the path rather than as the roots it loaded, because the build
      /// record has to name the file: what a module resolves to depends on it,
      /// and a driver comparing timestamps has to know that.
      Roots: string option

      /// The `--frameworks` file: which package declared which .NET shared
      /// framework, one TAB-separated pair per line. Kept as a path for the
      /// same reason the roots file is.
      FrameworksFile: string option

      /// `--framework`, repeatable: what a file no line of that file covers may
      /// name, which is how a single-file build declares anything at all.
      Frameworks: string list

      /// `--nuget`: the directory holding the restored packages' lists. See
      /// `NuGetRefs`.
      NuGet: string option

      /// `--runtime name=value`, repeatable: a program's .NET runtime
      /// settings, checked by `Build.parseRuntimeSetting`. The last value
      /// given for a name is the one used.
      Runtime: (string * string) list

      /// `--aot`: a program is also published as a Native AOT executable.
      Aot: bool

      /// `--aot-cpu <set>`: the instruction sets of the native executable.
      AotCpu: string option

      /// `--aot-keep-packages`: the NuGet packages the program references are
      /// kept whole instead of trimmed.
      AotKeepPackages: bool

      /// `--build-graph`: build the libraries under the inputs, files or
      /// directories, and everything they import, in parallel. See `BuildGraph`.
      BuildGraph: bool

      /// `--jobs N`: how many workers a graph build runs at most.
      Jobs: int

      /// `--dry-run`: plan a graph build and say what it would do.
      DryRun: bool
      /// `--deps-only`: a graph build leaves out the inputs themselves.
      DepsOnly: bool
      /// `--quiet`: a graph build says nothing about what was current.
      Quiet: bool

      /// `--worker`: build libraries named on stdin for a graph build. A graph
      /// build starts these processes itself; they are not meant to be run by
      /// hand.
      Worker: bool }

let defaultOptions =
    { InputFiles = []
      IsLibrary = false
      Debug = false
      Repl = false
      Batch = false
      IfStale = false
      FilesFrom = None
      Report = None
      EmitCs = None
      DumpAst = None
      EmitCsBeside = false
      Check = false
      Raises = false
      Roots = None
      FrameworksFile = None
      Frameworks = []
      NuGet = None
      Runtime = []
      Aot = false
      AotCpu = None
      AotKeepPackages = false
      BuildGraph = false
      Jobs = System.Environment.ProcessorCount
      DryRun = false
      DepsOnly = false
      Quiet = false
      Worker = false }

let printUsage () =
    printfn "Bjolang Compiler"
    printfn "Usage: bjoc [options] <source.bjo>"
    printfn "       bjoc --batch [options] <source.bjo>..."
    printfn ""
    printfn "Options:"
    printfn "  --repl      Read, evaluate and print Bjolang forms until end of input."
    printfn "              At a terminal, with line editing, completion and history."
    printfn "  --lib       Compile the source as a library (.dll) instead of an executable"
    printfn "  -d, --debug Build unoptimized, for a debugger: the program steps through"
    printfn "              its .bjo lines. Writes nothing else."
    printfn "  --aot       Also publish a program as a Native AOT executable: <name> beside"
    printfn "              the source (<name>.native.exe on Windows). It starts in a few"
    printfn "              milliseconds and needs no .NET installed. The build takes"
    printfn "              about 10 s more, and needs clang or gcc. A library ignores it."
    printfn "  --aot-cpu <set>"
    printfn "              The CPU that --aot builds for: native (this machine), or a"
    printfn "              level such as x86-64-v3 (AVX2). The default is a baseline"
    printfn "              CPU, so vectors have 128 bits. The executable fails to start"
    printfn "              on a CPU without the instructions."
    printfn "  --aot-keep-packages"
    printfn "              Keep the NuGet packages the program references whole in the"
    printfn "              --aot executable, instead of trimming them. For code that"
    printfn "              finds a .NET member by name, such as add-event-handler!."
    printfn "  --emit-cs <file>"
    printfn "              Write the generated C# to <file>, in a debug build or not."
    printfn "  --emit-cs-beside"
    printfn "              Write each input's C# beside it, as <name>.out.cs. What a"
    printfn "              batch takes instead of --emit-cs."
    printfn "  --dump-ast <file>"
    printfn "              Write the typed AST that code generation is given to <file>."
    printfn "  --check     Check for errors without generating code. Reports every error"
    printfn "              the frontend finds and writes no assembly."
    printfn "  --raises    As --check, and print the conditions each definition of each"
    printfn "              input can raise, with the path to where each starts."
    printfn "  --roots <file>"
    printfn "              Where the packages are. One directory per package name:"
    printfn "                (roots (root (bjorsec) \"/proj/.bjo/pkg/bjorsec@1.2.3/src\")"
    printfn "                       (root (myapp)   \"src\"))"
    printfn "              A relative directory is relative to the roots file. The standard"
    printfn "              library is always a set of roots and may not be named here."
    printfn "              Whoever writes this file must leave it alone when its contents"
    printfn "              have not changed: it is an input of every build made against it,"
    printfn "              so rewriting it makes everything stale."
    printfn "  --frameworks <file>"
    printfn "              Which package declared which .NET shared framework. One line per"
    printfn "              pair: the package's directory, a tab, the framework's name."
    printfn "              A module may only *name* types from a framework its own package"
    printfn "              declares; it may use values of any type that reaches it. Written"
    printfn "              by `bjo`, and left alone when unchanged for the reason above."
    printfn "  --runtime <name>=<value>"
    printfn "              A .NET runtime setting of the program, written into its"
    printfn "              runtimeconfig. Repeatable. The settings are %s." (Build.runtimeSettings |> List.map fst |> String.concat ", ")
    printfn "              gc-heap-count is a whole number from 1, and call-counting-delay"
    printfn "              milliseconds from 0; the others are true or false."
    printfn "              With gc-server=true, gc-dynamic-adaptation is false unless given."
    printfn "              call-counting-delay is 0 unless given (.NET's default is 100)."
    printfn "  --framework <name>"
    printfn "              A shared framework for every file no --frameworks line covers,"
    printfn "              which is all of them in a single-file build. Repeatable."
    printfn "  --nuget <dir>"
    printfn "              Restored NuGet packages: <dir>/compile.txt lists the assemblies"
    printfn "              the C# compile references, <dir>/runtime.txt the ones the type"
    printfn "              checker loads and the program resolves at run time. One path"
    printfn "              per line. Written by `bjo`, which restores the packages the"
    printfn "              manifest names."
    printfn "  --help      Show this help message"
    printfn ""
    printfn "Batch options:"
    printfn "  --batch     Compile every input in this one process. A cold compiler costs"
    printfn "              about half a second before it does anything; a batch pays that"
    printfn "              once rather than per file."
    printfn "  --files-from <file>"
    printfn "              Read further inputs from <file>, one path per line. Blank lines"
    printfn "              and lines starting with # are ignored."
    printfn "  --report <file>"
    printfn "              Write one JSON object per input to <file>, or to stdout for '-'."
    printfn "              Fields: file, status, artifact, output."
    printfn "  --if-stale  Build only the inputs whose .dll is out of date, as an import"
    printfn "              would. Implies --lib."
    printfn ""
    printfn "Under --batch the exit code says only whether every input compiled; which one"
    printfn "did not, and what it said, is in the report."
    printfn ""
    printfn "Graph builds:"
    printfn "  --build-graph <path>..."
    printfn "              Build the libraries under each path — a .bjo, or every .bjo"
    printfn "              below a directory — and everything they import, in parallel."
    printfn "              The order comes from the imports; a module is built when all it"
    printfn "              imports is built, and only if it is out of date or something"
    printfn "              below it was rebuilt. Directories starting with . are skipped."
    printfn "  -j, --jobs <n>"
    printfn "              At most n compilers at once. Defaults to the number of cores."
    printfn "  --dry-run   Say what a graph build would build, and what each module"
    printfn "              imports, and build nothing."
    printfn "  --deps-only Build what the given files import, and not the files: what a"
    printfn "              program's entry needs before it is compiled as a program."
    printfn "  --quiet     Say nothing about modules that were current, and give the"
    printfn "              summary only when something failed."
    printfn ""
    printfn "Compile server:"
    printfn "  A compile is sent to a compile server when one is running: a process that"
    printfn "  keeps the compiler and the checked imports loaded, which saves about 250 ms"
    printfn "  per compile. The first compile starts one and compiles in its own process."
    printfn "  A server runs one compile at a time; a compile that finds it busy runs in"
    printfn "  its own process. It exits after 10 minutes idle, or when the compiler is"
    printfn "  rebuilt. Not on Windows, and not for --repl."
    printfn "  BJOLANG_SERVE=0       Compile in this process, and start no server."
    printfn "  BJOLANG_SERVE=wait    Always compile in a server, and wait for one to start."
    printfn "  BJOLANG_SERVE_IDLE=n  Seconds a server stays without a compile."
    printfn ""
    printfn "Without -d the output is optimized; a debug build runs several times slower."

/// Reads a `--files-from` list.
///
/// Empty lines and `#` lines are skipped, so that a generated list can
/// be commented and a trailing newline does not become a file named
/// nothing.
let private readFileList (path: string) : string list =
    File.ReadAllLines path
    |> Array.map (fun line -> line.Trim())
    |> Array.filter (fun line -> line <> "" && not (line.StartsWith "#"))
    |> Array.toList

/// The text of `--dump-read`: the reader's forms, a line per node.
///
/// - Each line has the node's kind, its payload, its range as
///   `line:column-line:column`, its byte offsets as `@start-end`, and
///   `resolved` for the origin `Resolved`. It is indented by two spaces a
///   level.
/// - The compiler's reader records no offsets. `offsetOf line column` gives
///   them from the text.
/// - A fresh name `&N__M`, which `#(...)` makes, is written `&N__gK`, K by the
///   order the fresh names first appear in.
/// - `syntax-dump` in lib/std/read.bjo writes the same text. Change the two
///   together.
let private dumpSyntax (offsetOf: int -> int -> int) (forms: Bjolang.Runtime.Syntax list) : string =
    let sb = System.Text.StringBuilder()
    let fresh = System.Collections.Generic.Dictionary<string, string>()
    let freshName = System.Text.RegularExpressions.Regex(@"^&\d+__\d+$")

    let rename (name: string) =
        if not (freshName.IsMatch name) then
            name
        else
            match fresh.TryGetValue name with
            | true, renamed -> renamed
            | _ ->
                let renamed = $"%s{name.Substring(0, name.IndexOf '_')}__g%d{fresh.Count + 1}"
                fresh[name] <- renamed
                renamed

    let quote (text: string) =
        sb.Append('"') |> ignore

        for c in text do
            match c with
            | '\\' -> sb.Append("\\\\") |> ignore
            | '"' -> sb.Append("\\\"") |> ignore
            | '\n' -> sb.Append("\\n") |> ignore
            | '\t' -> sb.Append("\\t") |> ignore
            | '\r' -> sb.Append("\\r") |> ignore
            | c when c < ' ' -> sb.Append($"\\u{{%X{int c}}}") |> ignore
            | c -> sb.Append(c) |> ignore

        sb.Append('"') |> ignore

    let rec write (s: Bjolang.Runtime.Syntax) (depth: int) =
        sb.Append(' ', depth * 2) |> ignore

        match s with
        | :? Bjolang.Runtime.Syntax.SSym as x -> sb.Append("sym ") |> ignore; quote (rename x.Item1.Name)
        | :? Bjolang.Runtime.Syntax.SDatum as x -> sb.Append("datum ") |> ignore; quote x.Item1.Name
        | :? Bjolang.Runtime.Syntax.SInt as x -> sb.Append("num ") |> ignore; quote (string x.Item1)
        | :? Bjolang.Runtime.Syntax.SStr as x -> sb.Append("str ") |> ignore; quote (string x.Item1)
        | :? Bjolang.Runtime.Syntax.SChar as x -> sb.Append($"char %d{x.Item1.Value}") |> ignore
        | :? Bjolang.Runtime.Syntax.SKey as x -> sb.Append("key ") |> ignore; quote x.Item1.Name
        | :? Bjolang.Runtime.Syntax.SPunct as x -> sb.Append("punct ") |> ignore; quote (string x.Item1)
        | _ -> sb.Append("list") |> ignore

        let r = s.Range
        sb.Append($" %d{r.StartLine}:%d{r.StartColumn}-%d{r.EndLine}:%d{r.EndColumn}") |> ignore
        sb.Append($" @%d{offsetOf r.StartLine r.StartColumn}-%d{offsetOf r.EndLine r.EndColumn}") |> ignore

        if s.Origin = Bjolang.Runtime.SyntaxOrigin.Resolved then
            sb.Append(" resolved") |> ignore

        sb.Append('\n') |> ignore

        match s with
        | :? Bjolang.Runtime.Syntax.SList as list ->
            for item in list.Item1 do
                write item (depth + 1)
        | _ -> ()

    for form in forms do
        write form 0

    sb.ToString()

/// The byte offset of each line and code point column in a file's UTF-8 text,
/// as (std read) counts it:
/// - A byte order mark is before line 1, column 0.
/// - A text that is not UTF-8 is counted in the UTF-8 of its decoding.
let private byteOffsets (raw: byte[]) : int -> int -> int =
    let bom = raw.Length >= 3 && raw[0] = 0xEFuy && raw[1] = 0xBBuy && raw[2] = 0xBFuy

    let start = if bom then 3 else 0

    let bytes, first =
        try
            System.Text.UTF8Encoding(false, true).GetString(raw) |> ignore
            raw, start
        with :? System.Text.DecoderFallbackException ->
            System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(raw, start, raw.Length - start)), 0

    let lineStarts =
        [| yield first
           for i in first .. bytes.Length - 1 do
               if bytes[i] = 10uy then yield i + 1 |]

    fun line col ->
        let mutable i = lineStarts[line - 1]
        let mutable c = 0

        while c < col && i < bytes.Length do
            i <- i + 1

            while i < bytes.Length && bytes[i] &&& 0xC0uy = 0x80uy do
                i <- i + 1

            c <- c + 1

        i

let rec parseArgs (args: string list) (opts: CompilerOptions) =
    match args with
    | [] -> opts
    | "--help" :: _ ->
        printUsage ()
        exit 0
    // Undocumented: the unit solver's test driver.
    | "--solve-units" :: path :: _ ->
        Units.runSolverFile path
        exit 0
    // Undocumented: the reader's forms of each file, in the text of
    // `dumpSyntax`, after a line `== path`. (std read) writes the same text,
    // and tools/read_conformance.py compares the two.
    | "--dump-read" :: paths ->
        for path in paths do
            let text =
                try
                    Lexer.tokenize path (System.IO.File.ReadAllText path)
                    |> Pipeline.read
                    |> fst
                    |> List.map Macro.syntaxOfSExpr
                    |> dumpSyntax (byteOffsets (System.IO.File.ReadAllBytes path))
                with e ->
                    $"error: %s{e.Message}\n"

            stdout.Write $"== %s{path}\n%s{text}"

        exit 0
    // Run by bjo after a NuGet restore. See `Build.precompilePackages`.
    | "--precompile-packages" :: dir :: inputs :: _ ->
        exit (Build.precompilePackages dir inputs)
    // Run by `bjo publish` after the copy. See `Build.precompilePublished`.
    | "--precompile-published" :: dir :: _ ->
        exit (Build.precompilePublished dir)
    | "--repl" :: rest -> parseArgs rest { opts with Repl = true }
    | "--lib" :: rest -> parseArgs rest { opts with IsLibrary = true }
    | "--batch" :: rest -> parseArgs rest { opts with Batch = true }
    | "--check" :: rest -> parseArgs rest { opts with Check = true }
    | "--raises" :: rest -> parseArgs rest { opts with Check = true; Raises = true }
    | "--if-stale" :: rest -> parseArgs rest { opts with IfStale = true; IsLibrary = true }
    | "--files-from" :: path :: rest -> parseArgs rest { opts with FilesFrom = Some path }
    | "--report" :: path :: rest -> parseArgs rest { opts with Report = Some path }
    // A source file where the dump's file should be is the dump's file left
    // out, and taken as it stands it would be written over.
    | ("--emit-cs" | "--dump-ast" as flag) :: path :: _ when
        [ ".bjo"; ".bjodoc"; ".protobjo" ] |> List.contains (Path.GetExtension(path: string))
        ->
        let example = if flag = "--emit-cs" then "out.cs" else "ast.txt"
        printfn $"Error: %s{flag} would write over %s{path}. It takes the file to write to, as in %s{flag} %s{example}, before the source."
        exit 1
    | "--emit-cs" :: path :: rest when not (path.StartsWith "-") -> parseArgs rest { opts with EmitCs = Some path }
    | "--dump-ast" :: path :: rest when not (path.StartsWith "-") -> parseArgs rest { opts with DumpAst = Some path }
    // The file is not optional: a dump into a name nobody chose is a file
    // left in whatever directory the compiler happened to run in.
    | ("--emit-cs" | "--dump-ast" as flag) :: _ ->
        let example = if flag = "--emit-cs" then "out.cs" else "ast.txt"
        printfn $"Error: %s{flag} needs the file to write to, as in %s{flag} %s{example}."
        exit 1
    | "--emit-cs-beside" :: rest -> parseArgs rest { opts with EmitCsBeside = true }
    | "--roots" :: path :: rest -> parseArgs rest { opts with Roots = Some path }
    | "--frameworks" :: path :: rest -> parseArgs rest { opts with FrameworksFile = Some path }
    | "--nuget" :: dir :: rest -> parseArgs rest { opts with NuGet = Some dir }
    | "--runtime" :: setting :: rest ->
        (match Build.parseRuntimeSetting setting with
         | Ok(name, value) ->
             let others = opts.Runtime |> List.filter (fun (n, _) -> n <> name)
             parseArgs rest { opts with Runtime = (name, value) :: others |> List.sortBy fst }
         | Error message ->
             printfn $"Error: %s{message}"
             exit 1)
    // Repeatable, like an input file and for the same reason: a build declares
    // as many frameworks as it declares, and the last one is not the only one.
    | "--framework" :: name :: rest ->
        parseArgs rest { opts with Frameworks = opts.Frameworks @ [ name ] }
    | "-d" :: rest
    | "--debug" :: rest -> parseArgs rest { opts with Debug = true }
    | "--aot" :: rest -> parseArgs rest { opts with Aot = true }
    | "--aot-cpu" :: cpu :: rest when not (System.String.IsNullOrWhiteSpace cpu) && not (cpu.StartsWith "-") ->
        parseArgs rest { opts with AotCpu = Some cpu }
    | "--aot-keep-packages" :: rest -> parseArgs rest { opts with AotKeepPackages = true }
    | "--aot-cpu" :: _ ->
        printfn "Error: --aot-cpu takes the instruction sets to build for: native, or a level such as x86-64-v3."
        exit 1
    | "--build-graph" :: rest -> parseArgs rest { opts with BuildGraph = true }
    | "--dry-run" :: rest -> parseArgs rest { opts with DryRun = true }
    | "--deps-only" :: rest -> parseArgs rest { opts with DepsOnly = true }
    | "--quiet" :: rest -> parseArgs rest { opts with Quiet = true }
    | "--worker" :: rest -> parseArgs rest { opts with Worker = true }
    | ("-j" | "--jobs") :: n :: rest ->
        match System.Int32.TryParse n with
        | true, jobs when jobs > 0 -> parseArgs rest { opts with Jobs = jobs }
        | _ ->
            printfn $"Error: --jobs needs a positive number, not '%s{n}'."
            exit 1
    | arg :: rest when not (arg.StartsWith("-")) ->
        // Everything that doesn't start with '-' is an input file. The order is preserved, so
        // a batch compiles in the order the command line named the files.
        parseArgs rest { opts with InputFiles = opts.InputFiles @ [ arg ] }
    | unknown :: _ ->
        printfn $"Error: Unknown argument '%s{unknown}'"
        printUsage ()
        exit 1

let private run (argv: string array) =
    Build.installDependencyBackend ()

    let options = parseArgs (Array.toList argv) defaultOptions

    // Stale imports are built in parallel, except in a worker: a worker is
    // only given a module whose imports are built. `BJOLANG_SERIAL_DEPS=1`
    // builds them one at a time, in this process. Set either way: a server
    // runs this for each compile, and the last compile's choice is still there.
    Pipeline.buildImportsInParallel <-
        if not options.Worker && System.Environment.GetEnvironmentVariable "BJOLANG_SERIAL_DEPS" <> "1" then
            BuildGraph.buildImports options.Jobs
        else
            fun _ -> false

    // Before anything is resolved, and before the REPL, a batch or a check:
    // see `ProjectInputs.install`. A framework that is not installed is said
    // once, here, rather than as a type error on the first name that could not
    // be found, which would name the type and not the reason.
    match ProjectInputs.install options.Roots options.FrameworksFile options.Frameworks options.NuGet with
    | Ok() -> ()
    | Error message ->
        printfn $"%s{message}"
        exit 1

    if options.Repl then
        Repl.run ()
    elif options.Worker then
        Build.runWorker ()
    else

    let inputFiles =
        match options.FilesFrom with
        | Some path when not (File.Exists path) ->
            printfn $"Error: File list '%s{path}' not found."
            exit 1
        | Some path -> options.InputFiles @ readFileList path
        | None -> options.InputFiles

    // Handled before the file checks below, because a graph build's inputs may
    // be directories. `BuildGraph.run` reports missing inputs itself.
    if options.BuildGraph then
        if inputFiles.IsEmpty then
            printfn "Error: --build-graph needs at least one file or directory."
            exit 1

        BuildGraph.run inputFiles options.Jobs options.DryRun options.DepsOnly options.Quiet
    else

    if inputFiles.IsEmpty then
        printfn "Error: No input file specified."
        printUsage ()
        exit 1

    match inputFiles |> List.filter (File.Exists >> not) with
    | [] -> ()
    | missing ->
        for path in missing do
            printfn $"Error: Source file '%s{path}' not found."

        exit 1

    // Both of these ask for a build product from a mode that produces none.
    // Refused rather than ignored: silently dropping one of the two would leave
    // whoever passed them waiting for a file that is never written.
    if options.Check && (options.EmitCs.IsSome || options.EmitCsBeside || options.DumpAst.IsSome) then
        printfn "Error: --check generates no code, so there is nothing for --emit-cs, --emit-cs-beside or --dump-ast to write."
        exit 1

    // One file for many inputs would hold whichever was compiled last.
    if options.Batch && (options.EmitCs.IsSome || options.DumpAst.IsSome) then
        printfn "Error: --emit-cs and --dump-ast name one file, and a batch compiles many. Use --emit-cs-beside for each input's C# beside it."
        exit 1

    // A server keeps the standard-library sources it found current for one
    // compile, and only for a compile that rebuilds none of them: see
    // `Pipeline.memoStandardLibrary`. A batch decides this for itself.
    if Serve.serving && inputFiles |> List.exists (Path.GetFullPath >> Pipeline.isStandardLibrary) then
        Pipeline.memoStandardLibrary.Value <- false

    if options.Raises then
        for path in inputFiles do
            RaiseGraph.reportFor.Add(System.IO.Path.GetFullPath path) |> ignore

    if options.Check && options.IfStale then
        printfn "Error: --check builds nothing, so --if-stale has no .dll to judge as stale."
        exit 1

    let buildOptions: Build.Options =
        { IsLibrary = options.IsLibrary
          Runtime = options.Runtime
          Aot = options.Aot
          AotCpu = options.AotCpu
          AotKeepPackages = options.AotKeepPackages
          Debug = options.Debug
          EmitCs = options.EmitCs
          DumpAst = options.DumpAst
          EmitCsBeside = options.EmitCsBeside
          Check = options.Check }

    if options.Batch then
        Build.runBatch buildOptions options.IfStale options.Report inputFiles
    else
        match inputFiles with
        | [ inputFilePath ] -> Build.compile buildOptions inputFilePath
        | _ ->
            printfn "Error: Multiple input files specified. Use --batch to compile them together."
            exit 1

/// Runs one compile of a server, as `main` would run it in a process of its
/// own.
///
/// - The compile runs in a compilation context of its own, so that each
///   per-compilation value and setting starts as in a new process. What is
///   kept between compiles is what `--batch` keeps between files: the read
///   and checked imports (see `Pipeline.cacheLoadedModules` and
///   `Inference.checkModulesKept`).
/// - The process-wide state that a compile changes is reset here.
/// - An exception that would have ended the process is printed as .NET prints
///   it, with .NET's exit code for it.
let private serveOne (args: string[]) : int =
    Compilation.inNew (fun () ->
        Diagnostics.reset ()
        RaiseGraph.reportFor.Clear()
        Pipeline.forgetCurrentStandardLibrary ()
        Timing.restart ()
        let backend = CSharpEmit.inProcessPreferred ()

        try
            try
                run args
            with
            | Serve.ExitRequested code -> code
            | ex ->
                eprintfn $"Unhandled exception. %O{ex}"
                134
        finally
            Timing.report ()
            System.Console.Out.Flush()
            System.Console.Error.Flush()
            CSharpEmit.restorePreference backend)

/// Runs a compile server on `socketPath`: see `Serve`.
///
/// - The server keeps imports between compiles as a batch does.
/// - Before its first compile it checks an empty file, which compiles the
///   frontend and reads and checks the prelude.
let private runServer (socketPath: string) (nuget: string) : int =
    Pipeline.cacheLoadedModules.Value <- true
    Inference.cacheCheckedModules.Value <- true
    Pipeline.memoStandardLibrary.Value <- true

    let warm () =
        let dir = Directory.CreateTempSubdirectory "bjolang-serve-warm"

        try
            let file = Path.Combine(dir.FullName, "warm.bjo")
            File.WriteAllText(file, "")
            serveOne [| "--check"; file |] |> ignore
        finally
            dir.Delete true

    let request (r: Serve.Request) = serveOne r.Args
    Serve.serve socketPath nuget warm request

[<EntryPoint>]
let main argv =
    match Serve.tryForward argv with
    | Some code -> code
    | None ->
        match argv with
        | [| "--serve"; socketPath; nuget |] -> Operators.exit (runServer socketPath nuget)
        | _ ->
            try
                run argv
            finally
                Timing.report ()
