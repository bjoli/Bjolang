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

/// Compiling one source file, end to end.
///
/// Lifted out of `Program` so that a compilation is a function rather than a
/// process. `compileDependencyOutOfProcess` used to be the only way to build an
/// imported module, because the compiler's module-level state was shared and
/// unstacked; `Session` makes that state explicit, so the same work can now
/// happen here, and `Program` is left holding the command line and nothing
/// else.
module Bjolang.Build

open Bjolang
open System.IO

/// The value a runtime setting takes: `true` or `false`, or a whole number.
/// A `Mode` is given as `true` or `false` too, and written as 1 or 0, which
/// is what its property takes. A `Count` is from 1, and a `Millis` a number
/// of milliseconds from 0.
type RuntimeSettingKind =
    | Flag
    | Count
    | Mode
    | Millis

/// The .NET runtime settings a program may set, by the name that `--runtime`
/// and a manifest's `(runtime ...)` give them, with the `configProperties` key
/// of the runtimeconfig that each one is.
let runtimeSettings: (string * (string * RuntimeSettingKind)) list =
    [ "gc-server", ("System.GC.Server", Flag)
      "gc-concurrent", ("System.GC.Concurrent", Flag)
      "gc-heap-count", ("System.GC.HeapCount", Count)
      "gc-dynamic-adaptation", ("System.GC.DynamicAdaptationMode", Mode)
      "tiered-compilation", ("System.Runtime.TieredCompilation", Flag)
      "tiered-pgo", ("System.Runtime.TieredPGO", Flag)
      "call-counting-delay", ("System.Runtime.TieredCompilation.CallCountingDelayMs", Millis)
      "invariant-globalization", ("System.Globalization.Invariant", Flag) ]

/// `name=value`, as `--runtime` takes it. The value of a flag is `true` or
/// `false`, and that of a count a whole number from 1. Answers the name and
/// the value as the runtimeconfig writes it.
let parseRuntimeSetting (text: string) : Result<string * string, string> =
    let known = runtimeSettings |> List.map fst |> String.concat ", "

    match text.Split('=', 2) with
    | [| name; value |] ->
        match List.tryFind (fun (n, _) -> n = name) runtimeSettings with
        | None -> Error $"--runtime: '%s{name}' is not a runtime setting. The settings are: %s{known}."
        | Some(_, (_, (Flag | Mode))) ->
            match value with
            | "true" | "false" -> Ok(name, value)
            | _ -> Error $"--runtime: %s{name} is true or false, not '%s{value}'."
        | Some(_, (_, Count)) ->
            match System.Int32.TryParse value with
            | true, n when n >= 1 -> Ok(name, string n)
            | _ -> Error $"--runtime: %s{name} is a whole number from 1, not '%s{value}'."
        | Some(_, (_, Millis)) ->
            match System.Int32.TryParse value with
            | true, n when n >= 0 -> Ok(name, string n)
            | _ -> Error $"--runtime: %s{name} is a number of milliseconds from 0, not '%s{value}'."
    | _ -> Error $"--runtime: '%s{text}' is not name=value. The settings are: %s{known}."

/// The settings the runtimeconfig gets: those given, and the defaults that
/// differ from .NET's own, sorted by name.
///
/// One default: a program with server GC gets `gc-dynamic-adaptation` off,
/// unless it says otherwise. The adaptation (DATAS) picks the number of GC
/// heaps at run time from the share of time spent in GC. A program with many
/// fibers allocates fast, so DATAS gives it many heaps, and each pause then
/// waits for more GC threads. On `bench/service` on 24 hardware threads it
/// chose 22 heaps, every fourth millisecond was a pause, and p99.9 latency
/// was 6.5 ms. Off, p99 went from 3.1 to 1.9 ms. The cost is memory: the
/// heaps have a fixed size, and the process took 370 MB in place of 120 MB.
/// See BjolangRuntime/Cml/design.md, "GC pauses are the tail".
///
/// The other default: `call-counting-delay` is 0 unless the program says
/// otherwise. .NET first runs a method as quick, unoptimized code, and counts
/// its calls only after a delay of 100 ms in which no new method was compiled.
/// A program that runs for less than a second spends much of its time in that
/// slow code. Measured on Advent of Code solutions: 0.28 s became 0.15 s, and
/// 0.20 s became 0.08 s. The delay keeps a program that starts up for a long
/// time from optimizing code it runs only during startup. Such a program can
/// set .NET's default back with `call-counting-delay=100`.
let withRuntimeDefaults (settings: (string * string) list) : (string * string) list =
    let says name = settings |> List.exists (fun (n, _) -> n = name)

    let serverGc =
        settings |> List.exists (fun (n, v) -> n = "gc-server" && v = "true")

    let defaults =
        [ if serverGc && not (says "gc-dynamic-adaptation") then
              "gc-dynamic-adaptation", "false"
          if not (says "call-counting-delay") then
              "call-counting-delay", "0" ]

    defaults @ settings |> List.sortBy fst

/// A program's runtime settings and the defaults, as the properties the host
/// reads: each `configProperties` key with its value as JSON writes it.
let runtimeProperties (settings: (string * string) list) : (string * string) list =
    withRuntimeDefaults settings
    |> List.map (fun (name, value) ->
        let key, kind = runtimeSettings |> List.find (fun (n, _) -> n = name) |> snd

        let written =
            match kind, value with
            | Mode, "true" -> "1"
            | Mode, _ -> "0"
            | _ -> value

        key, written)

/// Where `--aot` puts a program's native executable: beside the source, with
/// no extension. On Windows that name is the `.exe` the .NET host runs, so
/// there it is `<name>.native.exe`.
let nativePath (exePath: string) : string =
    if System.OperatingSystem.IsWindows() then
        Path.ChangeExtension(exePath, ".native.exe")
    else
        Path.ChangeExtension(exePath, null)

/// The runtime identifier of this machine, as Native AOT needs it: the
/// portable one, such as `linux-x64`. A distribution's own, such as
/// `fedora.43-x64`, has no ILCompiler package.
let private portableRid () : string =
    let os =
        if System.OperatingSystem.IsWindows() then "win"
        elif System.OperatingSystem.IsMacOS() then "osx"
        else "linux"

    let arch =
        match System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture with
        | System.Runtime.InteropServices.Architecture.Arm64 -> "arm64"
        | System.Runtime.InteropServices.Architecture.X86 -> "x86"
        | _ -> "x64"

    $"%s{os}-%s{arch}"

/// What a compilation is told, once the command line has been read.
type Options =
    { IsLibrary: bool
      Debug: bool
      /// `--runtime`: the runtime settings of a program, as `parseRuntimeSetting`
      /// answers them, sorted by name. Written into the program's runtimeconfig
      /// and its build record. A library has no runtimeconfig, and ignores them.
      Runtime: (string * string) list
      /// `--aot`: a program is also published as a Native AOT executable, at
      /// `nativePath`. A library ignores it.
      Aot: bool
      /// `--aot-cpu`: the instruction sets the native executable may use, as
      /// ILCompiler's `IlcInstructionSet` takes them: `native`, or a level such
      /// as `x86-64-v3`. `None` is ILCompiler's baseline CPU. Only `--aot`
      /// reads it.
      AotCpu: string option
      /// `--aot-keep-packages`: the package assemblies that the program's own
      /// assemblies reference are TrimmerRootAssembly, kept whole. Off, they
      /// are trimmed like the rest. Only `--aot` reads it.
      AotKeepPackages: bool
      /// `--emit-cs`: where the generated C# is written, or nowhere. Unlike
      /// `Debug`, which only changes how the C# is compiled: the C# of an
      /// optimized build is as readable as that of a debug one, so this is for
      /// when you mean to read it. A build you step through usually wants no
      /// files left in the working directory.
      EmitCs: string option
      /// `--dump-ast`: where the typed AST that code generation was given is
      /// written, or nowhere.
      DumpAst: string option
      /// `--emit-cs-beside`: each input's C# beside it, as `<name>.out.cs`.
      /// What a batch says instead of `EmitCs`, which names one file for
      /// inputs that each have their own.
      EmitCsBeside: bool

      /// Run the frontend and stop, without generating or emitting anything.
      ///
      /// A dependency is still built, because checking a module against an
      /// import means reading that import's metadata and the metadata is in the
      /// `.dll`. What is skipped is the checked file's own backend.
      Check: bool }

/// A build of a library on the way to something else: nothing dumped, nothing
/// checked only, optimized.
let dependencyOptions: Options =
    { IsLibrary = true
      Debug = false
      Runtime = []
      Aot = false
      AotCpu = None
      AotKeepPackages = false
      EmitCs = None
      DumpAst = None
      EmitCsBeside = false
      Check = false }

/// Where `--emit-cs-beside` puts an input's C#.
let besidePath (inputFilePath: string) = Path.ChangeExtension(Path.GetFullPath inputFilePath, ".out.cs")


/// What a finished build was built from, written beside the source as
/// `<source>.bjobuild`.
///
/// A driver such as `bjo` has to decide whether to compile at all before it
/// starts a compiler, because starting one costs time whatever the answer turns
/// out to be. Deciding that means knowing the file's whole source closure and
/// every module it links, and only the compiler knows those: an `include` is a
/// path inside a form and an import is a module path resolved against the
/// installation. A driver that worked them out from the text itself could
/// disagree with the compiler, for example by following imports only one edge
/// deep or by missing an `include`.
///
/// So the build records what it read, and the driver compares timestamps.
/// One line per fact, `key value`, keys repeating.
///
/// A path is relative to the record's directory when the two share a
/// directory below the root, and absolute otherwise. See
/// `BuildRecord.relativeTo`.
///
///
///     mode     release | debug — what this build produced, since the two are
///              different code and a driver asking for one must not be handed
///              the other
///     output   the `.exe` or `.dll` that was produced. A file with no `main`
///              is a library whether or not `--lib` was passed, so which one it
///              is cannot be told from the command line
///     compiler the compiler that produced it. A `.dll` carries metadata in the
///              compiler's own format, so a rebuilt compiler invalidates every
///              artefact it ever wrote
///     source   a `.bjo` or `.protobjo` the build read, absolute
///     dep      an assembly the output links, absolute: its modules and the
///              runtime alike. The runtime belongs here because a program is
///              compiled against its API and only resolves it at run time, so a
///              rebuilt runtime is a program built against something that is no
///              longer there — a missing method rather than a failed build
///     roots    the roots file the build resolved module paths against, when
///              one was given. It says which directory each package name means,
///              so editing it compiles the same source against other code. The
///              `dep` paths in the record do not show that: they are the ones
///              it chose last time, and they still exist
///     link     for an executable: `link <assembly name> <path>`, one per
///              assembly the program loads through its resolver — modules,
///              runtime assemblies and NuGet assemblies. `bjo publish` copies
///              these and writes the `.bjolinks` table the resolver reads
///     native   for an executable: `native <key> <path>`, one per native
///              library the program's unmanaged resolver can load
///     runtime  for an executable: `runtime <name>=<value>`, one per
///              `--runtime` setting written into its runtimeconfig
///     aot      for an executable built with `--aot`: the path of its native
///              executable
///     aot-cpu  for an executable built with `--aot` and `--aot-cpu`: the
///              instruction sets it was built for
///     aot-keep-packages  for an executable built with `--aot` and
///              `--aot-keep-packages`: `yes`
///     written  the output's last-write time, in ticks. A record whose output
///              has been written since belongs to another build, and the
///              compiler does not trust it
///     interface  for a library: a digest of what an importer is compiled
///              against. See `BuildRecord`
///     interface-file  alone on its line: the build wrote the output's
///              interface file (`Bjolang.Runtime.BjoInterfaceFile`). A record
///              whose interface file is gone describes no build
///     interface-of  `interface-of <digest> <path>`, one per linked module, as
///              this build saw it. This is the compiler's early cutoff: a
///              module whose interface did not change does not make its
///              importers stale, even though its code did
///     facts    alone on its line, and then `fact-source <path>` for each file
///              the module itself is made of and `fact-import <form>` for each
///              import form it writes, on one line. These save the staleness
///              check from tokenizing the source: while no `fact-source` is
///              newer than the output, the module's own text cannot have
///              changed in a way that matters. Absent when an import form
///              cannot be written on one line
///
/// The mode is first and alone on its line so that reading just the head of the
/// file answers the cheapest question.
let private writeBuildRecord
    (options: Options)
    (inputFilePath: string)
    (outputFilePath: string)
    (linked: string list)
    (links: (string * string) list)
    (natives: (string * string) list)
    (iface: string option)
    (interfaceFile: bool)
    =
    try
        // The modules in `linked` are already transitive: a dependency's own
        // dependencies are linked rather than imported, and are added to the
        // same set. So the sources behind each one need no walk of their own.
        // Each contributes the closure of the `.bjo` beside it, when there is
        // one; a runtime assembly or a prebuilt `.dll` has no source and is
        // judged by its own timestamp.
        let sources =
            linked
            |> List.collect (fun dll ->
                let bjoPath = Path.ChangeExtension(dll, ".bjo")

                if File.Exists bjoPath then
                    Pipeline.sourceClosure bjoPath
                else
                    [])
            |> List.append (Pipeline.sourceClosure inputFilePath)
            |> List.map Path.GetFullPath
            |> List.distinct
            |> List.sort

        let compilerPath =
            match Paths.compilerAssembly.Value with
            | "" -> []
            | loc -> [ $"compiler %s{Path.GetFullPath loc}" ]

        // Read from `Paths` rather than from the options, so that a dependency
        // this build compiled on the way records the same file: it was resolved
        // against the same packages, and its record decides its own staleness.
        let rootsLine =
            match Paths.rootsFile () with
            | Some path -> [ $"roots %s{path}" ]
            | None -> []

        // The same argument as the roots line, and the same file: what a
        // package declares is an input of every module in it, so a declaration
        // removed from a manifest makes the modules that used it stale rather
        // than leaving them built against a framework they may no longer name.
        let frameworksLine =
            match Frameworks.declarationFilePath () with
            | Some path when Frameworks.appliesTo inputFilePath -> [ $"frameworks %s{path}" ]
            | _ -> []

        // What this module's package declared, written down so that a record
        // says what it was built under rather than only which file said so.
        let frameworkLines =
            Frameworks.declaredFor inputFilePath
            |> Set.toList
            |> List.sort
            |> List.map (fun name -> $"framework %s{name}")

        // The `--nuget` directory, so that a driver can tell when a build moves
        // to or from having packages, and its two lists as inputs, so that a
        // changed restore makes the build stale.
        let nugetLines =
            match NuGetRefs.directory () with
            | Some dir when NuGetRefs.appliesTo inputFilePath ->
                $"nuget %s{dir}" :: (NuGetRefs.listFiles () |> List.map (fun f -> $"nuget-list %s{f}"))
            | _ -> []

        // A program's runtime settings. The build writes them into the
        // runtimeconfig, and no source changes when a manifest changes them,
        // so a driver compares these lines to decide that the program is stale.
        let runtimeLines =
            if Path.GetExtension(outputFilePath: string) = ".exe" then
                options.Runtime |> List.map (fun (name, value) -> $"runtime %s{name}=%s{value}")
            else
                []

        // A program built with `--aot`: where its native executable is. A
        // driver compares this line to the manifest the same way as the
        // runtime lines, and runs the native file when it is there.
        let aotLines =
            if options.Aot && Path.GetExtension(outputFilePath: string) = ".exe" then
                [ $"aot %s{nativePath (Path.GetFullPath outputFilePath)}"
                  match options.AotCpu with
                  | Some cpu -> $"aot-cpu %s{cpu}"
                  | None -> ()
                  if options.AotKeepPackages then "aot-keep-packages yes" ]
            else
                []

        // The interfaces of the linked modules as this build saw them, for
        // `Pipeline`'s staleness check. A module that publishes macros has
        // none, and its code runs inside this compile — so neither it nor
        // anything it links may be judged by interface. One linked module with
        // no record at all and the build cannot know what that one links, so
        // none is.
        let interfaceLines =
            let runtime = Paths.runtimeAssemblies |> List.map Path.GetFullPath |> Set.ofList

            let modules =
                linked
                |> List.map Path.GetFullPath
                |> List.distinct
                |> List.filter (runtime.Contains >> not)
                |> List.map (fun dll -> dll, BuildRecord.ofArtefact dll)

            if modules |> List.exists (snd >> Option.isNone) then
                []
            else
                let judgedByTime =
                    modules
                    |> List.collect (fun (dll, r) ->
                        match r with
                        | Some r when r.Interface.IsNone -> dll :: r.Deps
                        | _ -> [])
                    |> Set.ofList

                modules
                |> List.choose (fun (dll, r) ->
                    match r |> Option.bind (fun r -> r.Interface) with
                    | Some hash when not (judgedByTime.Contains dll) -> Some $"interface-of %s{hash} %s{dll}"
                    | _ -> None)

        let ownLines =
            [ $"written %d{File.GetLastWriteTimeUtc(outputFilePath).Ticks}" ]
            @ (iface |> Option.map (fun h -> $"interface %s{h}") |> Option.toList)
            @ (if interfaceFile then [ "interface-file" ] else [])

        let lines =
            [ $"""mode %s{if options.Debug then "debug" else "release"}"""
              $"output %s{Path.GetFullPath outputFilePath}" ]
            @ compilerPath
            @ rootsLine
            @ frameworksLine
            @ frameworkLines
            @ nugetLines
            @ runtimeLines
            @ aotLines
            @ (sources |> List.map (fun s -> $"source %s{s}"))
            @ (linked |> List.map Path.GetFullPath |> List.distinct |> List.sort |> List.map (fun d -> $"dep %s{d}"))
            @ (links |> List.distinct |> List.sort |> List.map (fun (name, path) -> $"link %s{name} %s{Path.GetFullPath path}"))
            @ (natives |> List.distinct |> List.sort |> List.map (fun (key, path) -> $"native %s{key} %s{Path.GetFullPath path}"))
            @ ownLines
            @ interfaceLines
            @ Pipeline.factLines inputFilePath

        let recordPath = Path.GetFullPath(Path.ChangeExtension(inputFilePath, ".bjobuild"))
        AtomicFile.writeLines recordPath (BuildRecord.toWritten (Path.GetDirectoryName recordPath) lines)
    with ex ->
        // A record that could not be written costs a rebuild next time and
        // nothing else, which is not worth failing a build that succeeded.
        Diagnostics.progress $"Could not write the build record: %s{ex.Message}"


/// Runs `fileName args` to completion, with `env` added to its environment,
/// and hands back what it said.
///
/// Output is captured rather than inherited by every caller here: each either
/// passes the child's diagnostics on with context of its own, or is a
/// sub-compilation whose errors name another file entirely.
let private runProcess (fileName: string) (args: string) (env: (string * string) list) : int * string * string =
    let psi = System.Diagnostics.ProcessStartInfo(fileName, args)
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true

    for (key, value) in env do
        psi.Environment[key] <- value

    let p = System.Diagnostics.Process.Start psi
    // Drained before waiting. A child that fills a pipe buffer blocks on the
    // write, and a parent waiting on exit never empties it — which is a
    // deadlock, not a slow build.
    let stdout = p.StandardOutput.ReadToEnd()
    let stderr = p.StandardError.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, stdout, stderr

// ---------------------------------------------------------------------------
// ReadyToRun
// ---------------------------------------------------------------------------
//
// A module of the standard library is precompiled with crossgen2 after it is
// built, so that a program JIT-compiles less of it at start. Measured on 17
// Advent of Code days: 2.53 s became 2.27 s in total, 11 to 20 ms on each
// short program, and a program that ran for a second ran as fast as before.
// With tiered compilation on, the JIT compiles a hot method again with full
// optimization, so the precompiled code only replaces the first tier.
//
// `bjo` and its modules are precompiled too, because most `bjo` commands end
// before the JIT has paid for itself. Measured: `bjo help` took 56 ms and takes
// 43 ms, and `bjo fmt` of a file of 4,000 lines took 0.30 s and takes 0.20 s,
// of which 0.06 s is tiered PGO being off (see `build_bjo` in bjo/bjo).
//
// Each assembly is compiled alone, not as one version bubble with the others.
// A bubble lets them inline each other, but its code is only valid with the
// exact assemblies it was compiled with, and it was no faster when measured.
//
// The runtime's assemblies need no step here: the compiler is published with
// ReadyToRun, and its directory has precompiled copies of them, which
// `Paths.runtimeDir` names.
//
// `BJOLANG_NO_R2R=1` turns both off (see `Paths.readyToRun`).

/// The NuGet package cache: `NUGET_PACKAGES`, or `~/.nuget/packages`.
let private nugetPackagesDir () : string =
    match System.Environment.GetEnvironmentVariable "NUGET_PACKAGES" with
    | null | "" ->
        Path.Combine(System.Environment.GetFolderPath System.Environment.SpecialFolder.UserProfile, ".nuget", "packages")
    | dir -> dir

/// The crossgen2 that the compiler's own ReadyToRun publish restored, if it
/// is there: the package for this machine, at the version of the running
/// runtime, or else the newest one of the same major version. A prerelease
/// version (11.0.0-rc.3.26522.148) counts as its numeric part, and the
/// running runtime's own version, read from its directory, is matched
/// whole. Returns the executable and the package version.
///
/// Looked for in `NUGET_PACKAGES` and in `~/.nuget/packages`: a build can set
/// `NUGET_PACKAGES` to a cache of its own, which the compiler's publish did
/// not restore into.
let private crossgen2: Lazy<(string * string) option> =
    lazy
        (let home = Path.Combine(System.Environment.GetFolderPath System.Environment.SpecialFolder.UserProfile, ".nuget", "packages")
         let running = System.Environment.Version
         // The shared framework's directory is named by its full version.
         let runningName = Path.GetFileName(Path.GetDirectoryName(typeof<obj>.Assembly.Location))

         let numeric (name: string) =
             match System.Version.TryParse(name.Split('-').[0]) with
             | true, v -> Some v
             | _ -> None

         let versions =
             [ nugetPackagesDir (); home ]
             |> List.distinct
             |> List.map (fun packages -> Path.Combine(packages, "microsoft.netcore.app.crossgen2." + portableRid ()))
             |> List.filter Directory.Exists
             |> List.collect (fun dir ->
                 Directory.GetDirectories dir
                 |> Array.choose (fun d ->
                     match numeric (Path.GetFileName d) with
                     | Some v when v.Major = running.Major -> Some(v, d)
                     | _ -> None)
                 |> Array.toList)
             |> List.sortByDescending fst

         let chosen =
             match versions |> List.tryFind (fun (_, d) -> Path.GetFileName d = runningName) with
             | Some found -> Some found
             | None ->
                 match versions |> List.tryFind (fun (v, _) -> v = running) with
                 | Some found -> Some found
                 | None -> List.tryHead versions

         chosen
         |> Option.bind (fun (_, d) ->
             [ "crossgen2"; "crossgen2.exe" ]
             |> List.map (fun name -> Path.Combine(d, "tools", name))
             |> List.tryFind File.Exists
             |> Option.map (fun exe -> exe, Path.GetFileName d)))

/// Precompiles `input` into `output` with crossgen2.
/// - References: `references` that exist, and the shared framework's
///   implementation. `frameworkGlobs` adds more, as `dir/*.dll` patterns.
/// - Returns true when `output` was written. On a failure, writes nothing,
///   prints why, and returns false: the IL assembly runs the same.
let private precompileTo (input: string) (output: string) (references: string list) (frameworkGlobs: string list) : bool =
    match crossgen2.Value with
    | None -> false
    | Some(exe, _) ->
        // The implementation of the framework, not its reference assemblies:
        // crossgen2 needs `System.Private.CoreLib`, which only the runtime has.
        let frameworkDir = Path.GetDirectoryName(typeof<obj>.Assembly.Location)

        let os =
            if System.OperatingSystem.IsWindows() then "windows"
            elif System.OperatingSystem.IsMacOS() then "osx"
            else "linux"

        let arch = (portableRid ()).Split('-') |> Array.last

        let refs =
            references
            |> List.filter File.Exists
            |> List.map (fun r -> $"-r \"%s{r}\"")
            |> String.concat " "

        let globs =
            Path.Combine(frameworkDir, "*.dll") :: frameworkGlobs
            |> List.map (fun g -> $"-r \"%s{g}\"")
            |> String.concat " "

        let args =
            $"\"%s{input}\" -o \"%s{output}\" -O --targetos %s{os} --targetarch %s{arch} %s{globs} %s{refs}"

        let exitCode, stdout, stderr =
            Timing.phase "readytorun" (fun () -> runProcess exe args [])

        if exitCode = 0 && File.Exists output then
            true
        else
            try File.Delete output with _ -> ()

            let said =
                (stderr + "\n" + stdout).Split('\n')
                |> Array.map (fun l -> l.Trim())
                |> Array.filter (fun l -> l <> "")
                |> Array.tryHead
                |> Option.defaultValue $"exit code %d{exitCode}"

            Diagnostics.progress $"Note: %s{Path.GetFileName input} is not precompiled with ReadyToRun: %s{said}"
            false

/// Precompiles `dll` in place, against `references` and the shared framework.
/// A failure leaves the IL assembly as it is.
let private precompile (dll: string) (references: string list) : unit =
    let output = dll + ".r2r"

    if precompileTo dll output references [] then
        AtomicFile.move output dll

// ---------------------------------------------------------------------------
// ReadyToRun copies of NuGet packages
// ---------------------------------------------------------------------------
//
// `bjo` restores a project's packages, then runs
// `--precompile-packages <dir> <inputs>`, with the restore's directory:
//
//   <inputs>        written by bjo: one line per package assembly, `r2r` or
//                   `il`, a tab, and its path in the NuGet cache
//   <dir>/r2r.txt   written here: one line per assembly, its path in the
//                   NuGet cache, a tab, and the path of its copy. `NuGetRefs`
//                   loads the copy instead
//
// The copies are in `$XDG_CACHE_HOME/bjolang/r2r/<rid>/<crossgen2 version>/`,
// at the same path below it as the original has below the NuGet cache. Thus a
// package's assemblies stay side by side, and `bjo publish` lays them out as
// it lays out the NuGet cache.
//
// - Every assembly gets a copy, also when it is not precompiled (`il`, a
//   failed crossgen2, or an assembly that already has native code), and its
//   `.pdb` beside it when the package has one.
// - Each copy has a `.source` file beside it: the mode and a SHA-256 of the
//   original. A copy whose `.source` matches is used again, also after a
//   failure, so a failure is not tried again on each restore.
// - The NuGet cache itself is never written to.
// - Without crossgen2, r2r.txt is empty, and the originals are loaded.

/// The root of the ReadyToRun copies for this machine and crossgen2.
let private packageCacheDir (crossgenVersion: string) : string =
    let cache =
        match System.Environment.GetEnvironmentVariable "XDG_CACHE_HOME" with
        | null | "" ->
            Path.Combine(System.Environment.GetFolderPath System.Environment.SpecialFolder.UserProfile, ".cache")
        | dir -> dir

    Path.Combine(cache, "bjolang", "r2r", portableRid (), crossgenVersion)

/// Whether `dll` already has native code: it was published with ReadyToRun.
let private hasNativeCode (dll: string) : bool =
    try
        use stream = File.OpenRead dll
        use pe = new System.Reflection.PortableExecutable.PEReader(stream)
        let cor = pe.PEHeaders.CorHeader
        not (isNull cor) && cor.ManagedNativeHeaderDirectory.Size > 0
    with _ ->
        false

/// The implementation directories of the shared frameworks besides
/// `Microsoft.NETCore.App`, at the running major version, as `dir/*.dll`. A
/// package built against ASP.NET Core needs them as references.
let private otherFrameworkGlobs () : string list =
    let core = Path.GetDirectoryName(typeof<obj>.Assembly.Location)
    let shared = Path.GetDirectoryName(Path.GetDirectoryName core)
    let major = System.Environment.Version.Major

    if not (Directory.Exists shared) then
        []
    else
        Directory.GetDirectories shared
        |> Array.filter (fun d -> Path.GetFileName d <> "Microsoft.NETCore.App")
        |> Array.choose (fun framework ->
            Directory.GetDirectories framework
            |> Array.choose (fun d ->
                match System.Version.TryParse((Path.GetFileName d).Split('-').[0]) with
                | true, v when v.Major = major -> Some(v, d)
                | _ -> None)
            |> Array.sortByDescending fst
            |> Array.tryHead
            |> Option.map (fun (_, d) -> Path.Combine(d, "*.dll")))
        |> Array.toList

/// Whether `path` is a managed assembly with no native code yet.
let private isPlainIL (path: string) : bool =
    try
        use stream = File.OpenRead path
        use pe = new System.Reflection.PortableExecutable.PEReader(stream)
        let cor = pe.PEHeaders.CorHeader
        not (isNull cor) && cor.ManagedNativeHeaderDirectory.Size = 0
    with _ ->
        false

/// `--precompile-published <dir>`: precompiles the Bjolang modules of a
/// program that `bjo publish` copied to `dir`, in place.
/// - Precompiles each plain IL assembly under `app/` and `packages/`, and the
///   program's `.exe` in `dir` itself.
/// - Leaves the rest as it is: `runtime/` and `lib/` are precompiled already,
///   and `external/` holds the NuGet packages, which `precompilePackages`
///   precompiled unless a package said `(precompile #f)`.
/// - References every assembly in `dir`.
/// - Does nothing with `BJOLANG_NO_R2R`. A failure leaves the IL, with a note.
/// - Returns a process exit code.
let precompilePublished (dir: string) : int =
    if Paths.readyToRun then
        let under sub =
            let d = Path.Combine(dir, sub)
            if Directory.Exists d then Directory.GetFiles(d, "*.dll", SearchOption.AllDirectories) |> Array.toList
            else []

        let programs = Directory.GetFiles(dir, "*.exe") |> Array.toList
        let targets = under "app" @ under "packages" @ programs |> List.filter isPlainIL
        let references = Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories) |> Array.toList
        let globs = otherFrameworkGlobs ()

        if not targets.IsEmpty then
            printfn $"Precompiling %d{targets.Length} published modules with ReadyToRun..."

        targets
        |> List.toArray
        |> Array.Parallel.iter (fun target ->
            let output = target + ".r2r"
            if precompileTo target output (programs @ references) globs then AtomicFile.move output target)

    0

/// `--precompile-packages <dir> <inputs>`: fills the cache from the `inputs`
/// file and writes `<dir>/r2r.txt`. Returns a process exit code. See above.
let precompilePackages (dir: string) (inputsFile: string) : int =
    let mapFile = Path.Combine(dir, "r2r.txt")

    let inputs =
        if File.Exists inputsFile then
            File.ReadAllLines inputsFile
            |> Array.choose (fun line ->
                match line.Split('\t') with
                | [| mode; path |] when path <> "" -> Some((mode = "r2r"), path)
                | _ -> None)
            |> Array.toList
        else
            []

    let packages = Path.GetFullPath(nugetPackagesDir ()).TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar

    let mapped =
        match crossgen2.Value with
        | None -> []
        | Some(_, version) ->
            let root = packageCacheDir version
            let references = inputs |> List.map snd
            let globs = otherFrameworkGlobs ()

            let jobs =
                inputs
                |> List.filter (fun (_, path) -> Path.GetFullPath(path).StartsWith(packages, System.StringComparison.Ordinal))
                |> List.map (fun (wanted, path) ->
                    let full = Path.GetFullPath path
                    let copy = Path.Combine(root, full.Substring packages.Length)
                    let hash = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes full))
                    let stamp = (if wanted then "r2r " else "il ") + hash
                    let current = File.Exists copy && File.Exists(copy + ".source") && File.ReadAllText(copy + ".source") = stamp
                    full, copy, wanted, stamp, current)

            let work = jobs |> List.filter (fun (_, _, _, _, current) -> not current)

            if not work.IsEmpty then
                let n = work |> List.filter (fun (_, _, wanted, _, _) -> wanted) |> List.length
                let noun = if n = 1 then "assembly" else "assemblies"

                if n > 0 then
                    printfn $"Precompiling %d{n} NuGet %s{noun} with ReadyToRun, once per version..."

            work
            |> List.toArray
            |> Array.Parallel.iter (fun (full: string, copy: string, wanted: bool, stamp: string, _) ->
                Directory.CreateDirectory(Path.GetDirectoryName copy) |> ignore
                let temp = copy + "." + System.Guid.NewGuid().ToString("N") + ".tmp"

                let compiled =
                    wanted && not (hasNativeCode full) && precompileTo full temp references globs

                if not compiled then File.Copy(full, temp, true)
                AtomicFile.move temp copy

                // The symbols still match: a ReadyToRun image keeps the IL and
                // its debug directory.
                let pdb = Path.ChangeExtension(full, ".pdb")
                if File.Exists pdb then AtomicFile.copy pdb (Path.ChangeExtension(copy, ".pdb"))

                File.WriteAllText(copy + ".source", stamp))

            jobs |> List.map (fun (full, copy, _, _, _) -> full + "\t" + copy)

    let text = String.concat "\n" (List.sort mapped)

    if not (File.Exists mapFile) || File.ReadAllText mapFile <> text then
        File.WriteAllText(mapFile, text)

    0

/// Whether `outputFilePath` is a module of the installed standard library.
let private isStandardLibraryOutput (outputFilePath: string) =
    let lib = Paths.libDir.TrimEnd Path.DirectorySeparatorChar + string Path.DirectorySeparatorChar
    Path.GetFullPath(outputFilePath).StartsWith(lib, System.StringComparison.Ordinal)

/// Whether `outputFilePath` is `bjo` or one of its modules: an assembly directly
/// in the `bjo` directory of this installation.
let private isToolOutput (outputFilePath: string) =
    Path.GetDirectoryName(Path.GetFullPath outputFilePath) = Path.Combine(Paths.root, "bjo")


/// The C# for a checked program. Also keeps the sections of its interface file,
/// which `writeInterfaceFile` writes once the assembly is built.
///
/// Shared with the REPL, which is the reason it is a function. An entry is
/// imported by the entries after it, so it has to publish its bindings the same
/// way a library does — through `Exports.metadata` and nothing else. A REPL
/// that built its own view of "what entry 3 defined" would be a second answer
/// to a question the compiler already answers, and the two would drift.
let private lastInterface = Compilation.Per<string option>((fun () -> None))

/// The sections of the interface file (`Bjolang.Runtime.BjoInterfaceFile`) the
/// last `generateSource` produced: the metadata and the docs. `None` for an
/// executable that publishes neither.
let private lastInterfaceFile = Compilation.Per<(byte[] * string) option>((fun () -> None))

/// Writes the interface file of the assembly at `assemblyPath`, which the last
/// `generateSource` produced, or removes the one an earlier build left.
/// - The assembly must be in its final form: the file records its MVID.
/// - Returns whether a file was written.
let writeInterfaceFile (assemblyPath: string) : bool =
    match lastInterfaceFile.Value with
    | Some(metadata, docs) ->
        Bjolang.Runtime.BjoInterfaceFile.Write(assemblyPath, metadata, docs)
        true
    | None ->
        Bjolang.Runtime.BjoInterfaceFile.Delete assemblyPath
        false

let generateSource
    (env: TypedAST.Env)
    (typedAst: TypedAST.TDecl list)
    (dllDeps: string list)
    (declaredMacros: string list)
    (declaredPatternMacros: string list)
    (declaredHashMacros: string list)
    (declaredClauseMacros: string list)
    (declaredAccMacros: string list)
    (inputFilePath: string)
    (isLibrary: bool)
    : string =
    // Only a library records what it links. An executable is the end of the
    // chain: nothing imports it, so nothing needs to find the assemblies
    // behind it.
    let metadata =
        { Exports.metadata env typedAst declaredMacros declaredPatternMacros declaredHashMacros declaredClauseMacros declaredAccMacros inputFilePath isLibrary with
            Deps = if isLibrary then dllDeps |> List.map Pipeline.dependencyEntry else []
            // The shared frameworks a type was actually resolved from while
            // this module was compiled, plus what its imports recorded. An
            // executable publishes none — nothing imports it — and its own set
            // goes into the runtimeconfig instead.
            Frameworks = if isLibrary then Frameworks.usedHere () else [] }

    let code = Timing.phase "codegen" (fun () -> Codegen.generateProgram env metadata dllDeps inputFilePath typedAst)
    let serialized = ModuleMetadata.serialize Pipeline.readPublished metadata
    let docs = Docs.published.Value

    // Every library has one, so that the staleness check can take a missing
    // file for a module to rebuild (`Pipeline.upToDateAgainst`).
    lastInterfaceFile.Value <-
        if isLibrary || ModuleMetadata.hasInterface metadata docs then
            Some((if ModuleMetadata.isEmpty metadata then [||] else serialized), docs)
        else
            None

    // What an importer is compiled against: the metadata, and the defaults the
    // C# compiler copies into its call sites. See `BuildRecord.Record.Interface`
    // for why a library with macros has none.
    lastInterface.Value <-
        if isLibrary && metadata.Macros.IsEmpty && metadata.PatternMacros.IsEmpty && metadata.HashMacros.IsEmpty && metadata.ClauseMacros.IsEmpty && metadata.AccMacros.IsEmpty then
            let defaults = List.rev Codegen.emittedConstantDefaults.Value
            let defaultsText = System.Text.Encoding.UTF8.GetBytes(String.concat "\n" ("" :: defaults))
            Some(BuildRecord.digestBytes (Array.append serialized defaultsText))
        else
            None

    code

/// Makes the runtime assemblies and the NuGet packages' runtime assemblies
/// reflectable, which has to happen *before* anything is type-checked.
///
/// `Type.GetType` searches the core library and the compiler's own assembly,
/// neither of which knows about Bjoml — so without this,
/// `(import/class (Chan (: Bjoml.Channel)))` fails at the import with "cannot
/// find the .NET type", and the concurrency runtime is linkable but not
/// nameable. `registerAssemblyFile` is idempotent and swallows nothing: an
/// assembly that is present but unloadable is a real problem and says so.
///
/// A package is loaded from its runtime assembly rather than the one the C#
/// compile references, because `Assembly.LoadFrom` refuses reference
/// assemblies.
let private loadReferencedAssemblies () =
    Timing.phase "load runtime assemblies" (fun () ->
        for assemblyPath in Paths.runtimeAssemblies do
            if File.Exists assemblyPath then
                DotNetInterop.registerAssemblyFile assemblyPath

        for assemblyPath in NuGetRefs.runtimeAssemblies () do
            DotNetInterop.registerAssemblyFile assemblyPath)

/// Compiles `inputFilePath`. Answers a process exit code.
let compile (options: Options) (inputFilePath: string) : int =
    try
        loadReferencedAssemblies ()

        Diagnostics.progress $"Compiling %s{inputFilePath}"

        // Which package's framework declarations apply, and a fresh record of
        // what this module actually used. One process compiles many modules —
        // a batch, a dependency, a REPL entry — and each answers for itself.
        Frameworks.startModule inputFilePath

        let result = Timing.phase "front end (all)" (fun () -> Pipeline.runFrontend (not options.Check) inputFilePath)

        // Anything the frontend collected after its own last report, printed
        // before a line of C# is generated.
        Diagnostics.report ()

        if options.Check then
            // The frontend is the whole of a check. Returning here is what keeps
            // `--check` away from a C# compiler: `generateSource` is below this,
            // and every backend is below that.
            match result with
            | Some _ when not (Diagnostics.hasErrors ()) -> 0
            | _ ->
                if Diagnostics.hasErrors () then
                    let n = Diagnostics.count ()
                    printfn $"""%d{n} error%s{if n = 1 then "" else "s"}."""

                1
        else

        match result with
        // A phase gate answers `None`, so a checked program that still has an
        // error recorded against it got there by a pass that carried on
        // regardless. It fails the build rather than reaching codegen: the
        // placeholder bindings a failed declaration leaves behind make the
        // declarations after it check against something nobody wrote.
        | Some _ when Diagnostics.hasErrors () ->
            printfn "Compilation failed."
            1
        | Some (env, typedAst, dllDeps, declaredMacros, declaredPatternMacros, declaredHashMacros, declaredClauseMacros, declaredAccMacros) ->
            // A source file with no `main` is a library whether or not `--lib`
            // was passed: an entry point would call a method that does not
            // exist, and a C# `Exe` without a `Main` does not link at all.
            let isLibrary = options.IsLibrary || not (NameMap.containsKey (Name.ofString "main") env.Bindings)
            let extension = if isLibrary then ".dll" else ".exe"
            let outputFilePath = Path.ChangeExtension(inputFilePath, extension)

            // Without tiered compilation, the precompiled code of the runtime
            // and the standard library is never compiled again, so a hot loop
            // in them runs it for the whole run. Measured: a program that ran
            // for 1.1 s with the JIT alone took 1.4 s. The host can not be
            // told to skip only these assemblies' precompiled code.
            if not isLibrary
               && Paths.readyToRun
               && options.Runtime |> List.contains ("tiered-compilation", "false") then
                eprintfn
                    "Warning: tiered-compilation is off, so this program runs the precompiled (ReadyToRun) code of the runtime and the standard library without compiling it again, and is slower: 1.1 s became 1.4 s on one program. Build the standard library with BJOLANG_NO_R2R=1 for this program, or leave tiered compilation on."

            Diagnostics.progress (sprintf "Compilation succeeded. %d declarations." typedAst.Length)
            
            let csCode =
                let texts = List.map Name.text

                generateSource
                    env
                    typedAst
                    dllDeps
                    (texts declaredMacros)
                    (texts declaredPatternMacros)
                    (texts declaredHashMacros)
                    (texts declaredClauseMacros)
                    (texts declaredAccMacros)
                    inputFilePath
                    isLibrary

            // `--emit-cs-beside` on its own, without a batch to turn it into a
            // path, is the same for one input.
            let csDumpPath =
                match options.EmitCs with
                | Some path -> Some path
                | None when options.EmitCsBeside -> Some(besidePath inputFilePath)
                | None -> None

            options.DumpAst |> Option.iter (fun path -> File.WriteAllText(path, sprintf "%A" typedAst))
            
            // Whether `main` is a bjoroutine, in which case the entry point has
            // to drive a fiber to call it. There are two ways a program starts
            // fibers: this one, and `bjo`, which does not suspend and so can be
            // called from an ordinary `main`.
            //
            // `main` takes the arguments as a `(Vec string)`, shaped by
            // `Pipeline.shapeEntryPoint` and checked by
            // `Pipeline.checkEntryPoint`. Its result is inferred, and is asked
            // about below.
            let mainIsBjoroutine =
                match NameMap.tryFind (Name.ofString "main") env.Bindings with
                | Some b ->
                    let (TypedAST.Scheme(_, _, t)) = b.Scheme

                    match t with
                    | TypedAST.TFun(_, _, TypedAST.EAsync) -> true
                    | _ -> false
                | None -> false

            let mainModuleClass = Naming.qualifiedModuleClassName inputFilePath

            // Every module dependency is on disk: `Pipeline` resolved each one
            // to a file it had just read or just built, and an import it cannot
            // resolve is now an error there. One missing here therefore means
            // the artefact was deleted while this build was running — reported,
            // because dropping it silently is what produced executables that
            // failed at run time naming an assembly nobody wrote.
            match dllDeps |> List.filter (File.Exists >> not) with
            | [] -> ()
            | missing ->
                failwithf
                    $"""These assemblies were linked but are not there: %s{String.concat ", " missing}. Something removed them while the build was running."""

            // Everything this program links against, where it really lives.
            // Nothing is ever copied next to the output: an assembly has one
            // home, and a program built from it points back at that home.
            //
            // The runtime half is still filtered rather than checked, because
            // the compiler already treats a missing runtime assembly as
            // something to carry on without: `compile` registers the ones that
            // exist and says nothing about the rest, and an installation short
            // one of them fails when the program reaches what it needed.
            let linkedAssemblies =
                ((Paths.runtimeAssemblies |> List.filter File.Exists) @ dllDeps)
                |> List.map Path.GetFullPath
                |> List.distinct

            // The shared frameworks this module is compiled against: what its
            // package declared, and what its imports were built against. Kept
            // apart from `linkedAssemblies` on purpose — these are *reference*
            // assemblies the C# compile needs, not files the program links, and
            // the build record has no business naming a hundred and fifty of
            // them.
            let compileAgainst = Frameworks.compileAgainst () |> Set.toList |> List.sort

            let frameworkReferenceFiles =
                compileAgainst
                |> List.collect (fun framework ->
                    match Frameworks.referenceDir framework with
                    | Some dir -> Directory.GetFiles(dir, "*.dll") |> Array.toList
                    | None -> [])
                |> List.distinct

            // The NuGet packages' compile assets. Like the framework's, these
            // are references only: the running program loads the packages'
            // runtime assemblies through the resolver below.
            let packageReferenceFiles = NuGetRefs.compileReferences ()

            // The directories the running program has to probe to find those
            // assemblies. The default load context only looks beside the
            // executable, so the entry point installs a resolver that looks
            // here instead.
            let probeDirs =
                linkedAssemblies
                |> List.map Path.GetDirectoryName
                |> List.distinct

            // Map the dependencies by their internal assembly name rather than their filename,
            // because the .NET runtime loads assemblies by their internal name. This prevents conflicts
            // if multiple dependencies happen to output a file named `set.dll`.
            let moduleAssemblyPairs =
                dllDeps
                |> List.map Path.GetFullPath
                |> List.distinct
                |> List.map (fun path -> Naming.assemblyName path, path)

            // A package assembly lives in the NuGet cache, in a directory of
            // its own, so it is found by name like a module rather than by
            // probing.
            let resolvedByName = moduleAssemblyPairs @ NuGetRefs.runtimeByName ()

            // A package's native libraries, for the running program's
            // `DllImport`s. The default probing looks beside the program and
            // beside the importing assembly, and the files are in neither.
            let nativeLibraries = NuGetRefs.nativeLibraries ()

            let nativeResolverCode =
                if nativeLibraries.IsEmpty then ""
                else
                    let literals items =
                        items
                        |> List.map (fun (s: string) -> "@\"" + s.Replace("\"", "\"\"") + "\"")
                        |> String.concat ", "

                    // The same reduction as `NuGetRefs.nativeKey`.
                    "        var nativeKeys = new string[] { " + literals (nativeLibraries |> List.map fst) + " };\n" +
                    "        var nativePaths = new string[] { " + literals (nativeLibraries |> List.map snd) + " };\n" +
                    "        System.Runtime.Loader.AssemblyLoadContext.Default.ResolvingUnmanagedDll += (assembly, name) => {\n" +
                    "            var key = System.Text.RegularExpressions.Regex.Replace(System.IO.Path.GetFileName(name), @\"(\\.dll|\\.dylib|\\.so(\\.[0-9]+)*)$\", \"\");\n" +
                    "            if (key.StartsWith(\"lib\", System.StringComparison.Ordinal)) key = key.Substring(3);\n" +
                    "            for (int i = 0; i < nativeKeys.Length; i++) {\n" +
                    "                if (nativeKeys[i] == key) return System.Runtime.InteropServices.NativeLibrary.Load(nativePaths[i]);\n" +
                    "            }\n" +
                    "            return System.IntPtr.Zero;\n" +
                    "        };\n"

            // A published program (`bjo publish`) has `<program>.bjolinks`
            // beside it: one line per assembly or native library, `link` or
            // `native`, its name, and its path relative to the program, all
            // separated by tabs. When the table is there it is the only place
            // anything is loaded from, so a published program never falls back
            // on the absolute paths of the tree it was built in. A Native AOT
            // executable has no assembly location; its table is found from
            // the process path, `main` -> `main.bjolinks`.
            //
            // Both resolvers handle `AppDomain.AssemblyResolve` rather than
            // `AssemblyLoadContext.Resolving`. The runtime checks an assembly
            // that a `Resolving` handler returns against the requested name
            // with a culture-aware comparison, which starts ICU: about 6 ms of
            // a program's start-up. It does not check one from
            // `AssemblyResolve`. The handlers take the simple name, the text
            // before the first comma of the full name.
            let publishedResolverCode =
                """    private static bool InstallPublishedResolver() {
        var self = typeof(BjolangEntryPoint).Assembly.Location;
        if (string.IsNullOrEmpty(self)) self = System.Environment.ProcessPath;
        if (string.IsNullOrEmpty(self)) return false;
        var table = System.IO.Path.ChangeExtension(self, ".bjolinks");
        if (!System.IO.File.Exists(table)) return false;
        var baseDir = System.IO.Path.GetDirectoryName(self);
        var managed = new System.Collections.Generic.Dictionary<string, string>();
        var native = new System.Collections.Generic.Dictionary<string, string>();
        foreach (var line in System.IO.File.ReadAllLines(table)) {
            var parts = line.Split('\t');
            if (parts.Length != 3) continue;
            var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, parts[2]));
            if (parts[0] == "link") managed[parts[1]] = full;
            else if (parts[0] == "native") native[parts[1]] = full;
        }
        System.AppDomain.CurrentDomain.AssemblyResolve += (sender, args) => {
            var name = args.Name;
            var comma = name.IndexOf(',');
            if (comma >= 0) name = name.Substring(0, comma);
            return managed.TryGetValue(name, out var found) ? System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(found) : null;
        };
        System.Runtime.Loader.AssemblyLoadContext.Default.ResolvingUnmanagedDll += (assembly, name) => {
            var key = System.Text.RegularExpressions.Regex.Replace(System.IO.Path.GetFileName(name), @"(\.dll|\.dylib|\.so(\.[0-9]+)*)$", "");
            if (key.StartsWith("lib", System.StringComparison.Ordinal)) key = key.Substring(3);
            return native.TryGetValue(key, out var found) ? System.Runtime.InteropServices.NativeLibrary.Load(found) : System.IntPtr.Zero;
        };
        return true;
    }
"""

            let resolverCode =
                if isLibrary || (probeDirs.IsEmpty && resolvedByName.IsEmpty && nativeLibraries.IsEmpty) then ""
                else
                    let literals items =
                        items
                        |> List.map (fun (s: string) -> "@\"" + s.Replace("\"", "\"\"") + "\"")
                        |> String.concat ", "

                    let dirLiterals = literals probeDirs
                    let nameLiterals = literals (resolvedByName |> List.map fst)
                    let pathLiterals = literals (resolvedByName |> List.map snd)
                    let rootPrefix = Naming.moduleNamespaceRoot + "."

                    "    private static readonly string[] BjolangProbeDirs = new string[] { " + dirLiterals + " };\n" +
                    "    private static readonly string[] BjolangModuleNames = new string[] { " + nameLiterals + " };\n" +
                    "    private static readonly string[] BjolangModulePaths = new string[] { " + pathLiterals + " };\n" +
                    publishedResolverCode +
                    "    private static void InstallAssemblyResolver() {\n" +
                    "        if (InstallPublishedResolver()) return;\n" +
                    "        System.AppDomain.CurrentDomain.AssemblyResolve += (sender, args) => {\n" +
                    "            var context = System.Runtime.Loader.AssemblyLoadContext.Default;\n" +
                    "            var name = args.Name;\n" +
                    "            var comma = name.IndexOf(',');\n" +
                    "            if (comma >= 0) name = name.Substring(0, comma);\n" +
                    "            var libOverride = System.Environment.GetEnvironmentVariable(\"BJOLANG_LIB\");\n" +
                    "            if (!string.IsNullOrEmpty(libOverride) && name.StartsWith(\"" + rootPrefix + "\", System.StringComparison.Ordinal)) {\n" +
                    "                var relative = name.Substring(" + string rootPrefix.Length + ").Replace('.', System.IO.Path.DirectorySeparatorChar) + \".dll\";\n" +
                    "                var overridden = System.IO.Path.Combine(libOverride, relative);\n" +
                    "                if (System.IO.File.Exists(overridden)) return context.LoadFromAssemblyPath(overridden);\n" +
                    "            }\n" +
                    "            for (int i = 0; i < BjolangModuleNames.Length; i++) {\n" +
                    "                if (BjolangModuleNames[i] == name && System.IO.File.Exists(BjolangModulePaths[i]))\n" +
                    "                    return context.LoadFromAssemblyPath(BjolangModulePaths[i]);\n" +
                    "            }\n" +
                    "            foreach (var dir in BjolangProbeDirs) {\n" +
                    "                var candidate = System.IO.Path.Combine(dir, name + \".dll\");\n" +
                    "                if (System.IO.File.Exists(candidate)) return context.LoadFromAssemblyPath(candidate);\n" +
                    "            }\n" +
                    "            return null;\n" +
                    "        };\n" +
                    nativeResolverCode +
                    "    }\n"

            // `Main` must not mention a single type from a linked assembly:
            // the JIT would then load that assembly before the resolver is in
            // place. All real work is in `Run`, which is not compiled until it
            // is called.
            //
            // A bjoroutine `main` returns a `ValueTask<T>`, a description of
            // work rather than its result, so the entry point has to run it.
            // `RunToCompletion` starts the body on this thread and blocks until
            // it finishes. That is safe here and nowhere else: it may not be
            // called from a pool thread, and the thread `Main` runs on is the
            // one thread in the process that is certainly not one.
            //
            // `main` runs inside a root cancellation scope, so a `(spawn ...)`
            // at the top level of `main` has a parent. Without it the outermost
            // spawn in a program would be one that nothing waits for, and the
            // process could exit with fibers still running.
            //
            // Two wrappers rather than one, because an ordinary `main` cannot
            // suspend, so only the drain needs a fiber. Overloading the one
            // name would be ambiguous at a `main` that returns a
            // `ValueTask<T>`: both would fit.
            //
            // Whether `main` answers an `int`, which is the exit code; the rest
            // of the exit code rules are beside `callMain` below.
            let mainReturnsInt =
                match NameMap.tryFind (Name.ofString "main") env.Bindings with
                | Some b ->
                    let (TypedAST.Scheme(_, _, t)) = b.Scheme

                    match Unification.prune env.Registry t with
                    | TypedAST.TFun(_, ret, _) ->
                        (match Unification.prune env.Registry ret with
                         | TypedAST.TCon(name, []) -> Name.text name = TypedAST.TypeConstants.Int32Name
                         | _ -> false)
                    | _ -> false
                | None -> false

            // A `main` whose result no expression fixes, such as one that ends
            // in `panic!` or returns `(list)`, is generic in it. Nothing reads
            // that result, so the entry point takes each type variable at
            // `object`. `checkEntryPoint` has refused constraints on `main`.
            let mainTypeArgs =
                match NameMap.tryFind (Name.ofString "main") env.Bindings with
                | Some b ->
                    let vars = TypedAST.schemeTypeVars b.Scheme

                    if vars.IsEmpty then ""
                    else "<" + (vars |> List.map (fun _ -> "object") |> String.concat ", ") + ">"
                | None -> ""

            // The value `main` answered is the exit code. A 0 defers to
            // `Environment.ExitCode`, which .NET ignores once `Main` returns an
            // int: that is how code which is not `main`, a failed `expect` in
            // `(std simpletest)` for instance, reports that the program failed.
            let callMain (argExpr: string) =
                let main = $"%s{mainModuleClass}.main%s{mainTypeArgs}(%s{argExpr})"

                let call =
                    match mainIsBjoroutine, mainReturnsInt with
                    | true, true -> $"Bjoml.Bjo.RunToCompletion(() => BjolangRuntime.RunMainFiber(() => %s{main}))"
                    | true, false ->
                        $"Bjoml.Bjo.RunToCompletion(() => BjolangRuntime.RunMainFiber(async System.Threading.Tasks.ValueTask<int> () => {{ await %s{main}; return 0; }}))"
                    | false, true -> $"BjolangRuntime.RunMainSync(() => %s{main})"
                    | false, false -> $"BjolangRuntime.RunMainSync(() => {{ %s{main}; return 0; }})"

                $"        var exitCode = %s{call};\n        return exitCode == 0 ? System.Environment.ExitCode : exitCode;\n"

            // One call, always. `main` takes the arguments as a `(Vec string)`
            // whether or not it was written with a parameter, so there is no
            // shape of entry point to choose between — and no case in which the
            // arguments are dropped, or a placeholder is passed to a `main` that
            // cannot take one.
            let runBody =
                $"        Bjolang.Runtime.Rrb.RrbList<BjoString.Utf8String> bjoArgs = Bjolang.Runtime.Rrb.RrbList<BjoString.Utf8String>.Create(new System.ReadOnlySpan<BjoString.Utf8String>(BjolangRuntime.StringsFromClr(args)));\n" +
                callMain "bjoArgs"

            // `StartHosted`: the entry for a host that runs the process
            // itself, such as the Android app that `bjo publish --android`
            // makes.
            // - It runs `main` and returns. It does not wait for the fibers
            //   that `main` started. See `BjolangRuntime.RunMainHosted`.
            // - It installs no assembly resolver: the host loads the
            //   assemblies.
            // - A bjoroutine `main` raises NotSupportedException: it would
            //   have to block the host's thread until it completes.
            let hostedBody =
                if mainIsBjoroutine then
                    "        throw new System.NotSupportedException(\"A main that suspends cannot be started by a host. Write main with defun.\");\n"
                else
                    let main = $"%s{mainModuleClass}.main%s{mainTypeArgs}(bjoArgs)"

                    $"        Bjolang.Runtime.Rrb.RrbList<BjoString.Utf8String> bjoArgs = Bjolang.Runtime.Rrb.RrbList<BjoString.Utf8String>.Create(new System.ReadOnlySpan<BjoString.Utf8String>(BjolangRuntime.StringsFromClr(args)));\n" +
                    (if mainReturnsInt then $"        _ = BjolangRuntime.RunMainHosted(() => %s{main});\n"
                     else $"        _ = BjolangRuntime.RunMainHosted(() => {{ %s{main}; return 0; }});\n")

            let entryPointCode =
                if isLibrary then ""
                else
                    "\npublic static class BjolangEntryPoint {\n" +
                    resolverCode +
                    "    public static int Main(string[] args) {\n" +
                    (if resolverCode = "" then "" else "        InstallAssemblyResolver();\n") +
                    "        return Run(args);\n" +
                    "    }\n" +
                    "    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]\n" +
                    "    private static int Run(string[] args) {\n" +
                    runBody +
                    "    }\n" +
                    "    public static void StartHosted(string[] args) {\n" +
                    hostedBody +
                    "    }\n" +
                    "}\n"

            let fullCode = csCode + entryPointCode

            let tmpDir = Path.Combine(Path.GetTempPath(), "Bjolang_" + System.Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(tmpDir) |> ignore
            
            let projType = if isLibrary then "Library" else "Exe"

            // `Private` false keeps MSBuild from copying the referenced
            // assemblies into the output directory. They are resolved from
            // where they were built, at runtime, by the entry point's resolver.
            //
            // Generated from `linkedAssemblies` rather than written out, so the
            // set of runtime assemblies is stated once, in `Paths`. It used to
            // be spelled here as well, which is how a newly added one — Bjoml —
            // could be on the resolver's probe path and still not be referenced
            // at compile time.
            // A module is referenced by its assembly name, and the C# compiler
            // resolves a name to one file. Keyed by path, so that two
            // dependencies which both produce `utils.dll` stay two entries;
            // `assemblyNameOf` maps each path back to its own name.
            let moduleAssemblyNames =
                moduleAssemblyPairs |> List.map (fun (name, path) -> path, name) |> Map.ofList

            // `copied` is for a Native AOT publish: ILCompiler compiles only
            // the references that would be copied into the output, so there
            // every one has to be.
            let referenceItem (copied: bool) (name: string) (dllPath: string) =
                let privateValue = if copied then "true" else "false"
                $"    <Reference Include=\"{name}\">\n      <HintPath>{dllPath}</HintPath>\n      <Private>{privateValue}</Private>\n    </Reference>"

            let assemblyNameOf (dllPath: string) =
                match Map.tryFind dllPath moduleAssemblyNames with
                | Some name -> name
                | None -> Path.GetFileNameWithoutExtension dllPath

            let dllReferences =
                linkedAssemblies
                |> List.map (fun dllPath -> referenceItem false (assemblyNameOf dllPath) dllPath)
                |> String.concat "\n"

            let packageReferences =
                packageReferenceFiles
                |> List.map (fun dllPath -> referenceItem false (Path.GetFileNameWithoutExtension dllPath) dllPath)
                |> String.concat "\n"
                
            // MSBuild is told the *framework*, not its files: it then supplies
            // the reference pack and writes a runtimeconfig naming it, which is
            // the one thing this backend does for itself — the generated file
            // is moved into place below rather than written here.
            let frameworkReferences =
                compileAgainst
                |> List.map (fun name -> $"    <FrameworkReference Include=\"{name}\" />")
                |> String.concat "\n"

            let csprojContent = $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>{projType}</OutputType>
    <TargetFramework>{Paths.targetFramework}</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>annotations</Nullable>
    <Features>runtime-async=on</Features>
  </PropertyGroup>
  <ItemGroup>
{frameworkReferences}
{dllReferences}
{packageReferences}
  </ItemGroup>
</Project>"""
            File.WriteAllText(Path.Combine(tmpDir, "Project.csproj"), csprojContent)
            File.WriteAllText(Path.Combine(tmpDir, "Program.cs"), fullCode)
            csDumpPath |> Option.iter (fun path -> File.WriteAllText(path, fullCode))
            
            let outDir = Path.GetFullPath(if System.String.IsNullOrWhiteSpace(Path.GetDirectoryName(outputFilePath)) then "." else Path.GetDirectoryName(outputFilePath))

            // A library is named by its hashed module key, which is unique
            // across the tree. An executable is named after its file: nothing
            // imports it, so nothing can collide with it.
            let assemblyName =
                if isLibrary then
                    Naming.assemblyName outputFilePath
                else
                    Path.GetFileNameWithoutExtension outputFilePath
            
            Diagnostics.progress "Invoking C# Compiler..."

            // The two files the host needs beside an executable.
            //
            // Written by whichever backend produced the assembly, so a program
            // cannot tell whether a process, an in-process library or MSBuild
            // built it.
            let writeHostFiles (targetPath: string) =
                if not isLibrary then
                    let assemblyBaseName = Path.GetFileNameWithoutExtension(targetPath)
                    let runtimeConfigPath = Path.ChangeExtension(targetPath, ".runtimeconfig.json")

                    // What the program's host has to load: the core
                    // framework, plus whatever the entry module turned out to
                    // use, its own resolutions and everything its imports
                    // recorded.
                    //
                    // One framework is written as `framework`, which keeps the
                    // file byte-for-byte what it was before shared frameworks
                    // existed. Two or more use `frameworks`, a different key and
                    // not a repetition of the same one.
                    let frameworkPart =
                        match Frameworks.usedHere () with
                        | [] ->
                            "    \"framework\": {\n      \"name\": \"Microsoft.NETCore.App\",\n      \"version\": \"" + Paths.frameworkVersion + "\"\n    }"
                        | extra ->
                            let entry (name: string) =
                                "      { \"name\": \"" + name + "\", \"version\": \"" + Paths.frameworkVersion + "\" }"

                            let entries =
                                (Frameworks.coreFramework :: extra)
                                |> List.distinct
                                |> List.map entry
                                |> String.concat ",\n"

                            "    \"frameworks\": [\n" + entries + "\n    ]"

                    // The `--runtime` settings and the defaults that differ
                    // from .NET's. Every program has at least one of those.
                    let settingsPart =
                        match runtimeProperties options.Runtime with
                        | [] -> ""
                        | properties ->
                            let property (key, written) = "      \"" + key + "\": " + written

                            ",\n    \"configProperties\": {\n"
                            + (properties |> List.map property |> String.concat ",\n")
                            + "\n    }"

                    let runtimeConfigContent =
                        "{\n  \"runtimeOptions\": {\n    \"tfm\": \"" + Paths.targetFramework + "\",\n"
                        + frameworkPart
                        + settingsPart
                        + "\n  }\n}"

                    AtomicFile.writeText runtimeConfigPath runtimeConfigContent

                    // The manifest names only the program itself. Listing a
                    // dependency here would make the host demand a copy of it
                    // beside the executable — an asset path in a deps.json is
                    // always resolved against the application directory, which
                    // is exactly what forced the standard library to be
                    // duplicated into every output directory. The entry point's
                    // resolver loads them from where they live instead.
                    let depsJson =
                        "{\n  \"runtimeTarget\": { \"name\": \".NETCoreApp,Version=v10.0\", \"signature\": \"\" },\n  \"compilationOptions\": {},\n  \"targets\": {\n    \".NETCoreApp,Version=v10.0\": {\n      \""
                        + assemblyBaseName
                        + "/1.0.0\": {\n        \"runtime\": { \""
                        + assemblyBaseName
                        + ".dll\": {} }\n      }\n    }\n  },\n  \"libraries\": {\n    \""
                        + assemblyBaseName
                        + "/1.0.0\": { \"type\": \"project\", \"serviceable\": false, \"sha512\": \"\" }\n  }\n}"
                    let depsJsonPath = Path.ChangeExtension(targetPath, ".deps.json")
                    AtomicFile.writeText depsJsonPath depsJson

            // Roslyn as a library, in this process.
            //
            // Only when something has committed the process to it; see
            // `CSharpEmit.preferInProcess`. A single-file build has not,
            // because `csc -shared` beats a cold in-process Roslyn, and the two
            // do not produce the same bytes, so mixing them in one build would
            // make a module's assembly depend on how it was reached.
            //
            // `None` falls through to `csc`, which falls through to MSBuild.
            let tryInProcessCompile () =
                if not (CSharpEmit.inProcessPreferred ()) then
                    None
                else
                    try
                        let targetPath = Path.GetFullPath(outputFilePath)

                        let emitOptions: CSharpEmit.Options =
                            { AssemblyName = assemblyName
                              Target = if isLibrary then CSharpEmit.Library else CSharpEmit.Executable
                              Optimize = not options.Debug
                              EmitPdb = true
                              // The framework's reference assemblies are
                              // references like any other here. All three
                              // backends have to agree on the set, which is
                              // why this is the same list csc and MSBuild get.
                              References = linkedAssemblies @ frameworkReferenceFiles @ packageReferenceFiles }

                        match CSharpEmit.emitToFile emitOptions fullCode targetPath with
                        | [] ->
                            writeHostFiles targetPath
                            Diagnostics.progress $"Successfully built %s{outputFilePath}"
                            try Directory.Delete(tmpDir, true) with | _ -> ()
                            Some 0
                        | errors ->
                            // Printed, not swallowed. These are diagnostics
                            // about generated C#, so they are a compiler bug
                            // rather than a program error either way — but a
                            // silent fall-through to `csc` produced the same
                            // errors a second later with no account of the
                            // first attempt.
                            printfn "C# compilation reported:"
                            for e in errors do printfn "%s" e

                            // A failed binding check is the result: `csc`
                            // does not check, so falling through would build.
                            if DotNetInterop.DocId.checkBinding then Some 1 else None
                    with ex ->
                        // Roslyn missing, or a reference pack that is not
                        // where it should be. Environmental, so it falls
                        // through rather than failing the build.
                        printfn $"In-process C# compilation unavailable (%s{ex.Message}); falling back."
                        None

            // `csc` itself, run from the SDK's `csc.dll`: a process, but not an
            // MSBuild evaluation.
            let tryFastCompile () =
                try
                    let loc = typeof<obj>.Assembly.Location
                    let dotnetRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(loc), "..", "..", ".."))
                    let sdkDir = Path.Combine(dotnetRoot, "sdk")
                    if not (Directory.Exists(sdkDir)) then None
                    else
                        // Where an SDK keeps it. The SDK is chosen by its
                        // version:
                        // - one whose major version is the runtime's, so that
                        //   the C# language version is the one that goes with
                        //   the reference assemblies;
                        // - then the newest, a release before a prerelease of
                        //   the same version.
                        // The search of the whole SDK tree below cost ~20 ms
                        // on every build, and is the fallback for a layout
                        // that is not this one.
                        let atUsualPlace =
                            let runtimeMajor = System.Environment.Version.Major

                            let versionOf (dir: string) =
                                let name = Path.GetFileName dir
                                let release = name.Split('-').[0]

                                match System.Version.TryParse release with
                                | true, v -> Some(v, not (name.Contains '-'))
                                | _ -> None

                            Directory.GetDirectories sdkDir
                            |> Array.choose (fun dir ->
                                let csc = Path.Combine(dir, "Roslyn", "bincore", "csc.dll")

                                match versionOf dir with
                                | Some(v, isRelease) when File.Exists csc -> Some((v.Major = runtimeMajor, v, isRelease), csc)
                                | _ -> None)
                            |> Array.sortByDescending fst
                            |> Array.tryHead
                            |> Option.map snd

                        let cscFile =
                            match atUsualPlace with
                            | Some _ -> atUsualPlace
                            | None -> Directory.GetFiles(sdkDir, "csc.dll", SearchOption.AllDirectories) |> Array.tryHead

                        match cscFile with
                        | None -> None
                        | Some cscDll ->
                            let target = if isLibrary then "library" else "exe"
                            let runtimeDir = Path.GetDirectoryName(loc)

                            // Reference assemblies, not the implementation ones.
                            //
                            // `typeof<obj>.Assembly.Location` sits in the shared
                            // framework, where the core library is
                            // `System.Private.CoreLib` — an implementation
                            // detail. An assembly compiled against it records a
                            // dependency on it by name, and anything that later
                            // consumes that assembly through the ordinary
                            // reference assemblies cannot resolve the types its
                            // signatures mention: a trait whose associated type
                            // is a tuple fails with "the type '(, )' is defined
                            // in an assembly that is not referenced". That is
                            // exactly the MSBuild path this function falls back
                            // to, so the two builds have to agree on which
                            // assemblies they mean.
                            let bclDir =
                                let refPack =
                                    Path.Combine(
                                        dotnetRoot,
                                        "packs",
                                        "Microsoft.NETCore.App.Ref",
                                        Path.GetFileName(runtimeDir),
                                        "ref"
                                    )

                                if Directory.Exists refPack then
                                    // One target-framework directory inside.
                                    match Directory.GetDirectories(refPack) |> Array.tryHead with
                                    | Some tfmDir -> tfmDir
                                    | None -> runtimeDir
                                else
                                    runtimeDir

                            let bclRefs =
                                Timing.phase "gather BCL references" (fun () ->
                                    Directory.GetFiles(bclDir, "*.dll")
                                    |> Array.map (fun p -> $"\"-r:{p}\"")
                                    |> String.concat " ")
                            
                            let userRefs =
                                (linkedAssemblies @ frameworkReferenceFiles @ packageReferenceFiles)
                                |> List.map (fun p -> $"\"-r:{p}\"")
                                |> String.concat " "
                                
                            let csFile = Path.Combine(tmpDir, "Program.cs")
                            let targetPath = Path.GetFullPath(outputFilePath)

                            // csc names the assembly after the output file. A
                            // library is named by its hashed module key and its
                            // file is not, so the library is compiled into the
                            // temporary directory under the assembly name and
                            // copied to its destination afterwards.
                            let cscOutPath =
                                if isLibrary then
                                    Path.Combine(tmpDir, assemblyName + ".dll")
                                else
                                    targetPath
                            // Optimization is not free to leave off: without
                            // `-optimize+` Roslyn marks the assembly as
                            // debuggable, which tells the JIT to leave it
                            // alone, and the same generated C# then runs
                            // several times slower. It is off only under `-d`,
                            // where stepping through the code matters more than
                            // how fast it runs.
                            // Symbols in both configurations. `#line` maps the
                            // generated C# back to the Bjolang it came from,
                            // and a stack trace can only follow that mapping if
                            // there is a pdb to carry it. Portable symbols cost
                            // a file beside the output and nothing at run time —
                            // `-optimize+` still applies.
                            let codeGenArgs =
                                if options.Debug then "-optimize- -debug:portable" else "-optimize+ -debug:portable"

                            // `-shared` hands the compilation to a VBCSCompiler
                            // server, started on first use and kept alive
                            // between invocations. What that saves is Roslyn's
                            // JIT and the parse of ~150 reference assemblies,
                            // which a fresh `csc` process pays every time and
                            // is most of what a small build costs. The server
                            // keys its cache on the reference set, so builds
                            // that link the same standard library share it.
                            //
                            // Deliberately not the default when
                            // `BJOLANG_NO_CSC_SERVER` is set: a stale server
                            // holding an old reference is a class of failure
                            // with no good diagnostic, and the way out of one
                            // has to not require editing the compiler.
                            let shared =
                                match System.Environment.GetEnvironmentVariable "BJOLANG_NO_CSC_SERVER" with
                                | null | "" | "0" -> "-shared"
                                | _ -> ""

                            // `-deterministic`, without which unchanged source
                            // does not produce an unchanged `.dll`: Roslyn
                            // stamps a fresh MVID and a timestamp into every
                            // assembly it emits unless told not to. Without it,
                            // two builds of the same file differed, so "the same
                            // module compiles to the same bytes however it was
                            // reached" could not be tested.
                            //
                            // On its own it changes nothing here. The generated
                            // C# lives in a temporary directory named after a
                            // fresh GUID, and `-debug:portable` records the path
                            // of the source it came from, so the file it is
                            // deterministic about is different every build.
                            // `-pathmap` maps that directory to a fixed spelling,
                            // the same one the in-process path uses.
                            //
                            // The replacement has to be non-empty: csc rejects
                            // `-pathmap:x=` as a bad argument, and a rejected
                            // argument is not an error the user sees. It fails
                            // the whole `csc` attempt, which falls back to
                            // MSBuild, which builds successfully and
                            // non-deterministically.
                            let pathMap =
                                $"-pathmap:\"{tmpDir}{Path.DirectorySeparatorChar}={CSharpEmit.generatedSourceRoot}\""

                            // `-nullable:annotations`, not `enable`: the same
                            // annotations in the assembly, without the flow
                            // analysis that makes nullable warnings. Nothing
                            // reads those warnings, and the analysis was 12% of
                            // csc's time on the prelude.
                            // `-features:runtime-async=on`: every bjoroutine is an
                            // `async ValueTask<T>` method that the runtime
                            // suspends and resumes
                            // (`BjolangRuntime/Cml/Fiber.cs`).
                            let cscArgs = $"exec \"{cscDll}\" -noconfig -nullable:annotations -features:runtime-async=on -deterministic {pathMap} {shared} {codeGenArgs} -target:{target} -out:\"{cscOutPath}\" \"{csFile}\" {userRefs} {bclRefs}"

                            let exitCode, stdout, stderr =
                                Timing.phase "csc" (fun () -> runProcess "dotnet" cscArgs [])

                            // csc ran and said no. Print what it said.
                            //
                            // Returning `None` here falls back to the MSBuild
                            // path, which is right — the two builds can differ,
                            // and one that fails here may still succeed there.
                            // But the diagnostics used to be dropped on the
                            // floor, and MSBuild's are not always the same
                            // ones: a program whose real fault was a type error
                            // was reported as "does not contain a static
                            // 'Main'", which is a description of a consequence
                            // three steps removed from the cause.
                            //
                            // Only reached when csc actually started. Failing
                            // to *find* csc returns earlier, so this never
                            // reports an environmental miss as a program error.
                            if exitCode <> 0 then
                                printfn "C# compilation reported:"
                                if not (System.String.IsNullOrWhiteSpace stdout) then printfn "%s" (stdout.TrimEnd())
                                if not (System.String.IsNullOrWhiteSpace stderr) then printfn "%s" (stderr.TrimEnd())

                            if exitCode = 0 then
                                // Both the `.dll` and the `.pdb` go to the
                                // final output directory: the pdb carries the
                                // `#line` mapping a stack trace needs.
                                if cscOutPath <> targetPath then
                                    AtomicFile.copy cscOutPath targetPath
                                    let builtPdb = Path.ChangeExtension(cscOutPath, ".pdb")

                                    if File.Exists builtPdb then
                                        AtomicFile.copy builtPdb (Path.ChangeExtension(targetPath, ".pdb"))

                                // Both configurations emit symbols now, so the
                                // pdb is kept: it is what carries the `#line`
                                // mapping into a stack trace, and without it a
                                // trace names generated methods and no source
                                // at all. `-optimize+` still applies.
                                writeHostFiles targetPath
                                Diagnostics.progress $"Successfully built %s{outputFilePath}"
                                try Directory.Delete(tmpDir, true) with | _ -> ()
                                Some 0
                            else
                                None
                with _ -> None

            // One record whichever backend produced the assembly: which of the
            // three it was is not an input of the build.
            let buildStatus =
                match tryInProcessCompile () |> Option.orElseWith tryFastCompile with
                | Some code -> code
                | None ->
                    let projPath = Path.Combine(tmpDir, "Project.csproj")
                    let configuration = if options.Debug then "Debug" else "Release"

                    let exitCode, stdout, stderr =
                        runProcess
                            "dotnet"
                            $"build \"%s{projPath}\" -c %s{configuration} -o \"%s{outDir}\" /p:AssemblyName=%s{assemblyName}"
                            []

                    // MSBuild's own report, which used to go straight to the
                    // console. Passed on either way: on success it is the build
                    // log, and on failure it is the only account of what went
                    // wrong.
                    if not (System.String.IsNullOrWhiteSpace stdout) then printfn "%s" (stdout.TrimEnd())
                    if not (System.String.IsNullOrWhiteSpace stderr) then printfn "%s" (stderr.TrimEnd())

                    if exitCode = 0 then
                        let generatedDll = Path.Combine(outDir, assemblyName + ".dll")
                        if System.IO.File.Exists(generatedDll) && Path.GetFullPath(generatedDll) <> Path.GetFullPath(outputFilePath) then
                            AtomicFile.move generatedDll outputFilePath

                        let genRuntimeConfig = Path.Combine(outDir, assemblyName + ".runtimeconfig.json")
                        let outRuntimeConfig = Path.ChangeExtension(outputFilePath, ".runtimeconfig.json")
                        if System.IO.File.Exists(genRuntimeConfig) && Path.GetFullPath(genRuntimeConfig) <> Path.GetFullPath(outRuntimeConfig) then
                            AtomicFile.move genRuntimeConfig outRuntimeConfig

                        Diagnostics.progress $"Successfully built %s{outputFilePath}"
                        try Directory.Delete(tmpDir, true) with | _ -> ()
                        0
                    else
                        printfn "C# Compilation failed."
                        // Leave tmpDir for debugging
                        printfn $"Temp directory: %s{tmpDir}"
                        1

            // `--aot`: the same C#, published as a Native AOT executable at
            // `nativePath`, after the ordinary build, which stays because the
            // build record, `bjo publish` and a debugger all use the `.exe`.
            //
            // ILCompiler compiles the program and every assembly it links into
            // one native file, so nothing is resolved at run time and the
            // generated resolver is never called. A runtime setting is built
            // into the file, because there is no runtimeconfig.
            let publishNative () =
                let aotDir = Path.Combine(Path.GetTempPath(), "Bjolang_aot_" + System.Guid.NewGuid().ToString("N"))
                Directory.CreateDirectory aotDir |> ignore

                // ILCompiler finds a reference by its file name, and a module's
                // file is named after its source while its assembly has the
                // module's key: `common.dll` holds `BjoMod.<dir>.common`. So
                // each one is copied under its assembly's name.
                let refsDir = Path.Combine(aotDir, "refs")
                Directory.CreateDirectory refsDir |> ignore

                let aotReferences =
                    linkedAssemblies
                    |> List.map (fun dllPath ->
                        let name = assemblyNameOf dllPath
                        let copy = Path.Combine(refsDir, name + ".dll")
                        File.Copy(dllPath, copy, true)
                        referenceItem true name copy)
                    |> String.concat "\n"

                // The runtime settings, as a native executable takes them. The
                // GC reads its own options, not the host's properties: server
                // GC is another GC linked in, and the others are `runtimeopt`
                // values, a count in hex as in a DOTNET_ variable. The tiered
                // compilation settings are of the JIT, which is not there.
                let settings = withRuntimeDefaults options.Runtime
                let valueOf name = settings |> List.tryFind (fun (n, _) -> n = name) |> Option.map snd
                let bit value = if value = "true" then "1" else "0"

                let serverGc =
                    if valueOf "gc-server" = Some "true" then
                        "    <ServerGarbageCollection>true</ServerGarbageCollection>"
                    else
                        ""

                let gcOptions =
                    [ match valueOf "gc-concurrent" with
                      | Some v -> "gcConcurrent", bit v
                      | None -> ()
                      match valueOf "gc-heap-count" with
                      | Some v -> "GCHeapCount", (int v).ToString("x")
                      | None -> ()
                      match valueOf "gc-dynamic-adaptation" with
                      | Some v -> "GCDynamicAdaptationMode", bit v
                      | None -> () ]
                    |> List.map (fun (name, value) -> $"    <IlcArg Include=\"--runtimeopt:%s{name}=%s{value}\" />")

                let switches =
                    runtimeProperties options.Runtime
                    |> List.filter (fun (key, _) -> key = "System.Globalization.Invariant")
                    |> List.map (fun (key, value) ->
                        $"    <RuntimeHostConfigurationOption Include=\"%s{key}\" Value=\"%s{value}\" />")

                // The fiber trace is a feature switch, and ILCompiler reads a
                // switch set here as a constant, so the trace's hooks are not
                // compiled in. A field set from the environment is a test at
                // every rendezvous in a native build, where the JIT, with no
                // switch, makes it a constant. `FiberTrace.SupportedSwitch`.
                let noFiberTrace =
                    "    <RuntimeHostConfigurationOption Include=\"Bjolang.FiberTrace.IsSupported\" Value=\"false\" Trim=\"true\" />"

                let hostOptions = gcOptions @ switches @ [ noFiberTrace ] |> String.concat "\n"

                // The packages' implementation assemblies, not what the C#
                // compile references: those can be a package's reference
                // assemblies (Avalonia's `ref/`), whose types lack what is
                // not public. ILCompiler compiles what it is given, so a call
                // to such a member, through an interface, finds no code and
                // the runtime fails fast, with no message.
                let packageImplementations =
                    NuGetRefs.implementationAssemblies ()
                    |> List.map (fun dllPath -> referenceItem true (Path.GetFileNameWithoutExtension dllPath) dllPath)
                    |> String.concat "\n"

                // With `--aot-keep-packages`, the package assemblies that the
                // program's own assemblies reference are kept whole, as the
                // Android build keeps them. Code that finds a .NET member by
                // name at run time (`add-event-handler!`) needs it: the trimmer
                // cannot see the member. Packages that only other packages use
                // are trimmed either way.
                let referencedNames (dllPath: string) =
                    try
                        use stream = File.OpenRead dllPath
                        use pe = new System.Reflection.PortableExecutable.PEReader(stream)
                        let md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader pe
                        [ for h in md.AssemblyReferences -> md.GetString(md.GetAssemblyReference(h).Name) ]
                    with _ -> []

                let packageNames =
                    NuGetRefs.implementationAssemblies ()
                    |> List.map (fun p -> System.Reflection.AssemblyName.GetAssemblyName(p).Name)
                    |> Set.ofList

                let keptWhole =
                    if not options.AotKeepPackages then "" else
                    (Path.GetFullPath outputFilePath :: linkedAssemblies)
                    |> List.collect referencedNames
                    |> List.filter packageNames.Contains
                    |> List.distinct
                    |> List.sort
                    |> List.map (fun name -> $"    <TrimmerRootAssembly Include=\"%s{name}\" />")
                    |> String.concat "\n"

                // Without it ILCompiler targets a baseline CPU: on x86-64 that
                // has SSE2 and no AVX, so `Vector<T>` is 128 bits wide.
                let instructionSet =
                    match options.AotCpu with
                    | Some cpu -> $"    <IlcInstructionSet>%s{cpu}</IlcInstructionSet>"
                    | None -> ""

                // The trim analysis warns about the resolver, which an AOT
                // program does not use. Its output is shown only when the
                // publish fails, so that a working build stays quiet.
                let aotProject = $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>{Paths.targetFramework}</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>annotations</Nullable>
    <Features>runtime-async=on</Features>
    <PublishAot>true</PublishAot>
    <OptimizationPreference>Speed</OptimizationPreference>
    <SuppressTrimAnalysisWarnings>true</SuppressTrimAnalysisWarnings>
    <AssemblyName>{assemblyName}</AssemblyName>
{serverGc}
{instructionSet}
  </PropertyGroup>
  <ItemGroup>
{frameworkReferences}
{aotReferences}
{packageImplementations}
{keptWhole}
{hostOptions}
  </ItemGroup>
</Project>"""

                let projectPath = Path.Combine(aotDir, "Native.csproj")
                File.WriteAllText(projectPath, aotProject)
                File.WriteAllText(Path.Combine(aotDir, "Program.cs"), fullCode)
                let publishDir = Path.Combine(aotDir, "out")
                Diagnostics.progress "Publishing the Native AOT executable..."

                let exitCode, stdout, stderr =
                    Timing.phase "native aot" (fun () ->
                        runProcess
                            "dotnet"
                            $"publish \"%s{projectPath}\" -c Release -r %s{portableRid ()} -o \"%s{publishDir}\" --nologo"
                            [])

                let built =
                    Path.Combine(publishDir, (if System.OperatingSystem.IsWindows() then assemblyName + ".exe" else assemblyName))

                if exitCode = 0 && File.Exists built then
                    let target = nativePath (Path.GetFullPath outputFilePath)
                    AtomicFile.move built target
                    Diagnostics.progress $"Successfully built %s{target}"
                    try Directory.Delete(aotDir, true) with | _ -> ()
                    0
                else
                    if not (System.String.IsNullOrWhiteSpace stdout) then printfn "%s" (stdout.TrimEnd())
                    if not (System.String.IsNullOrWhiteSpace stderr) then printfn "%s" (stderr.TrimEnd())
                    printfn "The Native AOT publish failed. Native AOT needs clang or gcc, and the ILCompiler package from NuGet."
                    printfn $"Temp directory: %s{aotDir}"
                    1

            let buildStatus =
                if buildStatus = 0 && options.Aot && not isLibrary then publishNative () else buildStatus

            // Only after a build that succeeded. A failed one leaves whatever
            // was there before, and a record naming an artefact that was never
            // produced is worse than none: the driver would compare timestamps
            // against a file from an older build and find it current.
            if buildStatus = 0 then
                // What the program's resolver loads, for `bjo publish`. The
                // runtime assemblies are found by probing their directory, so
                // they are added under their own names; a library has no
                // resolver and records none.
                let links, natives =
                    if isLibrary then
                        [], []
                    else
                        let runtime =
                            Paths.runtimeAssemblies
                            |> List.filter File.Exists
                            |> List.map (fun path -> Path.GetFileNameWithoutExtension path, path)

                        resolvedByName @ runtime, nativeLibraries

                // Before the record, which keeps the assembly's timestamp: a
                // new checksum in it is a write.
                PdbNames.rewrite (Path.GetFullPath outputFilePath)

                // After the PDB patch, which renames fields in the assembly:
                // crossgen2 compiles that assembly, and keeps its pointer to
                // the PDB. Not a debug build, which is for stepping through.
                let precompiled =
                    (isLibrary && isStandardLibraryOutput outputFilePath) || isToolOutput outputFilePath

                if precompiled && not options.Debug && Paths.readyToRun then
                    precompile (Path.GetFullPath outputFilePath) linkedAssemblies

                // After every rewrite of the assembly: the file records its MVID.
                let interfaceFile = writeInterfaceFile (Path.GetFullPath outputFilePath)

                writeBuildRecord options inputFilePath outputFilePath linkedAssemblies links natives lastInterface.Value interfaceFile

            buildStatus
        | None ->
            printfn "Compilation failed."
            1
    with ex ->
        Diagnostics.reportFailure ex
        printfn "Compilation failed."
        1

// ---------------------------------------------------------------------------
// Building an imported module
// ---------------------------------------------------------------------------

/// The modules whose builds are already in flight, above this one.
///
/// Two spellings of one thing, because there are two ways the recursion can
/// travel. In-process it is the list; out-of-process it has to be the
/// environment, since each compiler process has a module graph of its own and
/// the in-process check cannot see past it. Without either, `a.bjo` importing
/// `b.bjo` importing `a.bjo` recurses until something gives out.
///
/// The variable cannot be retired while the out-of-process path exists, even
/// though one process now normally holds the whole graph: a build that falls
/// back to it, or a compiler invoked by one that did, still needs the chain to
/// cross the boundary. It becomes dead the day that path is deleted.
let private buildChainVariable = "BJOLANG_BUILD_CHAIN"

let private inFlight = Compilation.PerList<string>()

let private buildChain () =
    let inherited =
        match System.Environment.GetEnvironmentVariable buildChainVariable with
        | null | "" -> []
        | v -> v.Split(';') |> Array.toList |> List.filter (fun s -> s <> "")

    inherited @ List.ofSeq inFlight

/// The command-line options a child compiler needs to see the same packages and
/// frameworks as this one.
///
/// A child process does not inherit them, and a module built without them would
/// be compiled against other packages than the module importing it. Used by the
/// out-of-process dependency build and by graph-build workers, so both forward
/// the same options.
let forwardedArguments () : string list =
    (match Paths.rootsFile () with
     | Some path -> [ "--roots"; path ]
     | None -> [])
    @ (match Frameworks.declarationFilePath () with
       | Some path -> [ "--frameworks"; path ]
       | None -> [])
    @ (match NuGetRefs.directory () with
       | Some dir -> [ "--nuget"; dir ]
       | None -> [])

/// Refuses a module that is imported from a module it is itself building.
let private checkNotCyclic (chain: string list) (bjoPath: string) =
    if List.contains bjoPath chain then
        failwithf
            "Import Error: '%s' is imported from a module it is itself building. Import chain: %s"
            (Path.GetFileName bjoPath)
            ((chain @ [ bjoPath ]) |> List.map Path.GetFileName |> String.concat " -> ")

/// Compiles an imported `.bjo` to a `.dll`, in a process of its own.
///
/// The original arrangement, kept as a fallback. A sub-compilation shares
/// `Gensym`'s counter and the macro table with the compilation that asked for
/// it — module-level state, none of it stacked — and a process boundary was the
/// cheapest correct isolation. `Session.isolated` is the same guarantee without
/// the process, and this is what to fall back to when a build that used to work
/// stops: if `BJOLANG_OUT_OF_PROCESS_DEPS=1` fixes it, the fault is state that
/// was not moved.
let private compileDependencyOutOfProcess (bjoPath: string) : string =
    let dllPath = Path.ChangeExtension(bjoPath, ".dll")
    let chain = buildChain ()
    checkNotCyclic chain bjoPath

    printfn $"Building imported module %s{Path.GetFileName bjoPath}"

    let self = Paths.compilerAssembly.Value

    // What this process was told about packages and frameworks, forwarded.
    let inherited =
        forwardedArguments () |> List.map (fun a -> $" \"{a}\"") |> String.concat ""

    let fileName, args =
        if System.String.IsNullOrEmpty self then
            // Published as a native host: the process itself is the compiler.
            System.Environment.ProcessPath, $"--lib{inherited} \"{bjoPath}\""
        else
            "dotnet", $"exec \"{self}\" --lib{inherited} \"{bjoPath}\""

    let exitCode, stdout, stderr =
        Timing.phase "dependency build (out of process)" (fun () ->
            runProcess fileName args [ buildChainVariable, String.concat ";" (chain @ [ bjoPath ]) ])

    if exitCode <> 0 || not (File.Exists dllPath) then
        // The dependency's own diagnostics, passed through. They name its file
        // and its lines, which is where the fault is.
        failwithf
            "Import Error: could not build '%s', which is imported here.\n%s%s"
            (Path.GetFileName bjoPath)
            (if System.String.IsNullOrWhiteSpace stdout then "" else stdout.TrimEnd() + "\n")
            (if System.String.IsNullOrWhiteSpace stderr then "" else stderr.TrimEnd())

    dllPath

/// Compiles an imported `.bjo` to a `.dll`, here.
///
/// `Session.isolated` is what makes this legal: the sub-compilation starts from
/// the state a fresh process would have — an empty macro table, a `Gensym`
/// counter at zero — and the outer compilation gets its own back afterwards.
/// The counter matters most. It is what keeps a module's `.dll` byte-identical
/// however much was built before it, which is what a timestamp-based staleness
/// cache is worth anything on top of.
///
/// A dependency that builds successfully says nothing: its logs are hidden so
/// that the console holds the module the user asked for. If it fails, its
/// diagnostics are printed, naming the dependency's own file and lines.
///
/// The C# backend is not changed by any of this. A dependency emits the way
/// everything else in the process emits — see `CSharpEmit.preferInProcess` —
/// so that removing the process boundary does not quietly change which compiler
/// produced a module's `.dll`.
let private compileDependencyInProcess (bjoPath: string) : string =
    let dllPath = Path.ChangeExtension(bjoPath, ".dll")
    checkNotCyclic (buildChain ()) bjoPath

    printfn $"Building imported module %s{Path.GetFileName bjoPath}"

    inFlight.Add bjoPath
    let narrating = Diagnostics.verbose.Value
    Diagnostics.verbose.Value <- false

    let exitCode =
        try
            Timing.phase "dependency build (in process)" (fun () ->
                // Never `Check`: what the importing module needs from this one
                // is the `.dll`, and checking it would produce nothing to read.
                Session.isolated (fun () ->
                    compile dependencyOptions bjoPath))
        finally
            Diagnostics.verbose.Value <- narrating
            inFlight.RemoveAt(inFlight.Count - 1)

    if exitCode <> 0 || not (File.Exists dllPath) then
        failwithf
            "Import Error: could not build '%s', which is imported here."
            (Path.GetFileName bjoPath)

    dllPath

/// After a wait for the lock of a module: whether it still has to be built.
/// The compiler that held the lock has most likely built it.
let private stillStale (bjoPath: string) : bool =
    try not (Pipeline.isCurrent bjoPath) with _ -> true

/// `backend`, while this process holds the lock of the module. Another compiler
/// can build the same module at the same time; see `ModuleLock`.
let private underModuleLock (backend: string -> string) (bjoPath: string) : string =
    let built = ref (Path.ChangeExtension(bjoPath, ".dll"))

    ModuleLock.withLock bjoPath (fun () -> stillStale bjoPath) (fun () ->
        built.Value <- backend bjoPath
        0)
    |> ignore

    built.Value

/// Installs the backend `Pipeline` reaches for when an import names a `.bjo`.
///
/// In-process by default. `BJOLANG_OUT_OF_PROCESS_DEPS=1` puts the process
/// boundary back, which is the escape hatch for exactly one class of bug: state
/// that belongs to a compilation and was not moved into `Session`, which shows
/// up as a module that compiles alone and not after another one.
let installDependencyBackend () =
    let backend =
        match System.Environment.GetEnvironmentVariable "BJOLANG_OUT_OF_PROCESS_DEPS" with
        | null | "" | "0" -> compileDependencyInProcess
        | _ -> compileDependencyOutOfProcess

    Pipeline.compileLibrary <- underModuleLock backend

// ---------------------------------------------------------------------------
// Several root files in one process
// ---------------------------------------------------------------------------

/// What one of a batch's input files became.
type BatchResult =
    { /// The full path. The caller may have written a relative path, or one
      /// with `..` in it, and still has to match the answer to the file it
      /// asked about.
      File: string
      /// The exit code this file would have had if it had been compiled alone.
      Status: int
      /// The `.exe` or `.dll` that was built, or "" if none was.
      Artifact: string
      /// Everything the file wrote, stdout and stderr together. A test that
      /// expects a particular error message reads this.
      Output: string }

/// A string as JSON.
///
/// Written by hand rather than with `System.Text.Json`: four fields go out and
/// quoting is the only part that takes any care. Non-ASCII characters are left
/// as they are, because the report is written and read as UTF-8.
let private jsonString (s: string) : string =
    let sb = System.Text.StringBuilder()
    sb.Append '"' |> ignore

    for c in s do
        match c with
        | '"' -> sb.Append "\\\"" |> ignore
        | '\\' -> sb.Append "\\\\" |> ignore
        | '\n' -> sb.Append "\\n" |> ignore
        | '\r' -> sb.Append "\\r" |> ignore
        | '\t' -> sb.Append "\\t" |> ignore
        | c when c < ' ' -> sb.AppendFormat("\\u{0:x4}", int c) |> ignore
        | c -> sb.Append c |> ignore

    sb.Append '"' |> ignore
    sb.ToString()

/// One JSON line per file, in the order the files were compiled.
///
/// Lines rather than an array, so that a reader can take what a batch finished
/// before it died halfway. The caller knows which files it asked for, so it can
/// build the missing ones itself.
let private writeReport (path: string) (results: BatchResult list) : unit =
    let line (r: BatchResult) =
        "{\"file\":" + jsonString r.File
        + ",\"status\":" + string r.Status
        + ",\"artifact\":" + jsonString r.Artifact
        + ",\"output\":" + jsonString r.Output
        + "}"

    let text = (results |> List.map line |> String.concat "\n") + "\n"

    if path = "-" then
        System.Console.Out.Write text
    else
        File.WriteAllText(path, text)

/// How many files a batch needs before emitting in-process is cheaper than
/// handing each one to `csc`.
///
/// Measured on this compiler: Roslyn's warm-up costs about 810 ms, and the
/// first emit waits for ~354 ms of that plus ~215 ms of its own. Each emit
/// after it costs ~15 ms. `csc -shared` costs ~80 ms every time, whatever the
/// number of files. The two are close just under ten files, and a batch smaller
/// than that loses by going in-process.
let private inProcessThreshold = 10

/// What compiling `inputFilePath` left behind.
///
/// A root file becomes one or the other: with no `main` it is built as a
/// library. `.exe` is asked about first, so that a `.dll` left by an earlier
/// build does not answer for a program.
let private artifactOf (inputFilePath: string) : string =
    let candidates =
        [ Path.ChangeExtension(inputFilePath, ".exe")
          Path.ChangeExtension(inputFilePath, ".dll") ]

    match candidates |> List.tryFind File.Exists with
    | Some path -> Path.GetFullPath path
    | None -> ""

/// Compiles many root files in one process.
///
/// What this saves is not code generation but everything around it. Measured on
/// this compiler, a cold process costs about 490 ms before it does anything
/// (host start-up, JIT of the whole frontend, the reflection over the runtime
/// assemblies), and each module after that about 70 ms. A suite that starts a
/// compiler per file pays the first figure per file.
///
/// Each file runs in `Session.isolated`, for the same reason a dependency does:
/// it has to compile as if it were the first thing the process saw. That is the
/// only reason a batch is allowed to exist. Without `Session` it would be a way
/// for file 3 to inherit file 2's macro table.
///
/// What is not reset between files is what `Session` deliberately leaves alone:
/// loaded assemblies and `DotNetInterop`'s type cache. A file that pulls in a
/// .NET assembly therefore makes it visible to the rest of the batch. That
/// already happens between a module and its dependencies, but here it can reach
/// files that have nothing to do with each other.
let batch (options: Options) (ifStale: bool) (files: string list) : BatchResult list =
    // Roslyn in-process, but only when there are enough files to share its
    // start-up cost. `CSharpEmit.preferInProcess` warns against mixing backends
    // within one build; nothing is mixed here, because the choice is made before
    // the first file and holds for all of them. Not under `--check`, which
    // leaves no assembly to generate: warming Roslyn up there would load a
    // compiler that is never called.
    if files.Length >= inProcessThreshold && not options.Check then
        CSharpEmit.preferInProcess ()

    // Once for the whole batch. `compile` does it again for each file, but the
    // call is idempotent and only the first one costs anything.
    loadReferencedAssemblies ()

    // Each file imports the prelude, and its metadata is read and its
    // declarations are checked once for the whole batch: see
    // `Pipeline.cacheLoadedModules` and `Inference.checkModulesKept`. The
    // staleness check traverses each standard-library module once too.
    // - Each file still compiles to what it compiles to alone.
    // - `BJOLANG_BATCH_NO_CACHE=1` turns both caches off. If that fixes a file
    //   that fails only in a batch, the fault is in what the caches keep.
    let cache = System.Environment.GetEnvironmentVariable "BJOLANG_BATCH_NO_CACHE" <> "1"
    Pipeline.cacheLoadedModules.Value <- cache
    Inference.cacheCheckedModules.Value <- cache

    // See `Pipeline.memoStandardLibrary`.
    Pipeline.memoStandardLibrary.Value <-
        cache
        && (options.Check || ifStale || not (files |> List.exists (Path.GetFullPath >> Pipeline.isStandardLibrary)))

    files
    |> List.map (fun file ->
        let fullPath = Path.GetFullPath file

        // A batch is given no file to dump into — `--emit-cs-beside` puts each
        // input's C# beside it — so the options hold for every file as they are.
        let fileOptions = options

        let compileOne () =
            // Each file starts with an empty collector. It is process-global
            // and a batch reuses the process, so without this file 3's errors
            // are still recorded when file 4 is judged, and something that is
            // not in file 4 stops it before code generation.
            Diagnostics.reset ()

            try
                if ifStale then
                    // The question is whether a current `.dll` exists, not
                    // whether to compile. One that is current is left alone, and
                    // one that a later file in the list imports is built here and
                    // is current by the time its turn comes.
                    Pipeline.ensureLibrary fullPath |> ignore
                    0
                else
                    compile fileOptions fullPath
            with ex ->
                // `compile` catches its own exceptions; `ensureLibrary`
                // throws. A file that could not be built is an answer about
                // that file, not the end of the batch.
                Diagnostics.reportFailure ex
                1

        let status, output = Diagnostics.captured (fun () -> Session.isolated compileOne)

        { File = fullPath
          Status = status
          Artifact = artifactOf fullPath
          Output = output })

/// Runs a batch, writes the report and answers with the process's exit code.
///
/// The exit code says only whether everything passed. Which file did not, and
/// what it said, is in the report; a batch of error tests expects a non-zero
/// code and does not care which file gave it.
let runBatch (options: Options) (ifStale: bool) (reportPath: string option) (files: string list) : int =
    let results = batch options ifStale files

    match reportPath with
    | Some path -> writeReport path results
    | None ->
        // Each file's diagnostics are captured so that a report can carry them.
        // With no report to write they go where they would have gone had the
        // files been compiled one at a time — otherwise a batch started from a
        // terminal answers "1 failed" and not one word about what failed.
        for r in results do
            if not (System.String.IsNullOrWhiteSpace r.Output) then
                printfn "%s" (r.Output.TrimEnd())

    let failed = results |> List.filter (fun r -> r.Status <> 0)

    // To stderr, so that `--report -` can take stdout.
    eprintfn "Batch: %d files, %d failed." results.Length failed.Length

    if failed.IsEmpty then 0 else 1

// ---------------------------------------------------------------------------
// A worker for a graph build
// ---------------------------------------------------------------------------

/// Builds libraries for a graph build until stdin ends.
///
/// Reads one source path per line on stdin, compiles it as a library, and
/// writes one JSON line to stdout with `file`, `status` and `output`. The
/// process stays alive between modules so that the compiler's start-up cost is
/// paid once per worker rather than once per module.
///
/// The worker does not decide what to build. `BuildGraph` sends a module only
/// when everything it imports is built, so the import walk inside `compile`
/// finds every dependency current and builds nothing itself. That is what makes
/// it safe to run several workers at once.
///
/// Each module is compiled the way a single `--lib` compilation would compile
/// it: in `Session.isolated`, and through the same C# backend. In-process
/// Roslyn and the SDK's `csc` produce different bytes (see
/// `CSharpEmit.preferInProcess`), so using the same backend means a module
/// comes out identical whichever worker builds it.
///
/// The JSON lines go to the stdout the process started with.
/// `Diagnostics.captured` redirects the console while a module compiles and
/// restores it afterwards, so nothing else writes there.
let runWorker () : int =
    loadReferencedAssemblies ()

    // Turns off the step-by-step narration of a successful compile. Warnings
    // and errors are still printed, and the graph build shows them.
    Diagnostics.verbose.Value <- false

    let reply = System.Console.Out

    let rec serve () =
        match System.Console.In.ReadLine() with
        | null -> 0
        | line when line.Trim() = "" -> serve ()
        | line ->
            let fullPath = Path.GetFullPath(line.Trim())

            let compileOne () =
                Diagnostics.reset ()

                try
                    ModuleLock.withLock fullPath (fun () -> stillStale fullPath) (fun () ->
                        compile dependencyOptions fullPath)
                with ex ->
                    Diagnostics.reportFailure ex
                    1

            let status, output = Diagnostics.captured (fun () -> Session.isolated compileOne)

            reply.WriteLine(
                "{\"file\":" + jsonString fullPath
                + ",\"status\":" + string status
                + ",\"output\":" + jsonString output
                + "}"
            )

            reply.Flush()
            serve ()

    serve ()
