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

/// A resident compiler process, and the client that hands it a compile.
///
/// Summary:
/// - A cold compiler spends about 250 ms before it compiles anything: the
///   runtime starts, the frontend is JIT compiled, and the prelude's
///   declarations are read and checked. A server pays that once, and keeps
///   the checked imports between compiles, as `--batch` does.
/// - `main` calls `tryForward` first. When a server for this compiler and this
///   environment is listening, the command line, the working directory and
///   the environment go to it, and its stdout, stderr and exit code come back.
///   The client starts in about 20 ms because it touches no other module.
/// - When no server is listening, the client starts one in the background and
///   compiles in its own process. The next compile goes to the server.
///
/// Rules:
/// - One compile at a time. The console, the working directory and the
///   environment belong to the process. A client that finds the server busy
///   compiles in its own process, so parallel compiles are never queued.
/// - A server is for one compiler binary, one set of `BJOLANG_*` variables and
///   one `--nuget` directory as it was restored. Several of the variables are
///   read once, when the process starts. A package's assemblies are loaded
///   into the process and cannot be unloaded, and two projects can use two
///   versions of one package. The socket name is a hash of all three, and the
///   server rejects a request whose identity differs from its own.
/// - The server runs with server GC: see `startServer`.
/// - The server exits when it has been idle for `BJOLANG_SERVE_IDLE` seconds
///   (600 by default), when the compiler binary changes, or when its working
///   set grows past 2 GB. Assemblies cannot be unloaded, so a server that
///   reloads rebuilt modules grows.
/// - A client that goes away before its compile ends (Ctrl-C) ends the server
///   process too. A compile cannot be stopped halfway in any other way.
///
/// Options:
/// - `BJOLANG_SERVE=0` turns forwarding off. Every compile then runs in its
///   own process, as before.
/// - Not forwarded: `--repl`, `--worker`, `--help` and the undocumented modes.
/// - Not on Windows.
module Bjolang.Serve

open System
open System.Collections
open System.Collections.Concurrent
open System.IO
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text
open System.Threading

/// Raised by `Program`'s `exit` while this process is a server, in place of
/// ending the process. Carries the exit code.
exception ExitRequested of int

/// Whether this process is a server. Set by `serve`.
let mutable serving = false

/// One compile, as the client sends it.
type Request =
    { Cwd: string
      Args: string[]
      Env: (string * string)[] }

/// The first byte of each frame the server sends.
module private Tag =
    /// Followed by an int32 length and that many bytes of UTF-8.
    [<Literal>]
    let Stdout = 1uy

    [<Literal>]
    let Stderr = 2uy

    /// Followed by the int32 exit code. The last frame of a compile.
    [<Literal>]
    let Exit = 3uy

    /// The server is compiling something else. The client compiles itself.
    [<Literal>]
    let Busy = 4uy

    /// The server is for another compiler or another environment, or cannot
    /// use the working directory. The client compiles itself.
    [<Literal>]
    let Refused = 5uy

[<Literal>]
let private ProtocolVersion = 1

/// The arguments that make a compile run in its own process.
let private local =
    set
        [ "--repl"
          "--worker"
          "--serve"
          "--help"
          "--dump-read"
          "--solve-units"
          "--precompile-packages"
          "--precompile-published" ]

/// `BJOLANG_*` variables that every compile reads again, so one server takes
/// any value of them. Every other `BJOLANG_*` variable is part of a server's
/// identity. Some of those are read once per process (`BJOLANG_LIB`,
/// `BJOLANG_HOME`, `BJOLANG_NO_R2R`, `BJOLANG_TIMING`,
/// `BJOLANG_FUSION_TRACE`), and a variable that is not listed here is taken to
/// be one of them.
let private perCompile =
    set
        [ "BJOLANG_BUILD_CHAIN"
          "BJOLANG_SERVE"
          "BJOLANG_SERVE_IDLE"
          "BJOLANG_SERIAL_DEPS"
          "BJOLANG_OUT_OF_PROCESS_DEPS"
          "BJOLANG_BATCH_NO_CACHE"
          "BJOLANG_NO_CSC_SERVER"
          "BJOLANG_RAW_PDB"
          "BJOLANG_NO_FUSION"
          "BJOLANG_NO_VECTORS" ]

let private compilerPath = typeof<Request>.Assembly.Location

let private variables () : (string * string)[] =
    Environment.GetEnvironmentVariables()
    |> Seq.cast<DictionaryEntry>
    |> Seq.map (fun e -> string e.Key, string e.Value)
    |> Seq.sortBy fst
    |> Seq.toArray

/// The `--nuget` directory of a command line, as a full path.
let private nugetOf (argv: string[]) : string option =
    match Array.tryFindIndex ((=) "--nuget") argv with
    | Some i when i + 1 < argv.Length -> Some(Path.GetFullPath argv[i + 1])
    | _ -> None

/// What a server is for: the compiler binary and its timestamp, the
/// `BJOLANG_*` variables that are read once per process, and the `--nuget`
/// directory with the timestamps of its lists. A server answers only requests
/// with its own.
let private identity (nuget: string option) : string =
    let sb = StringBuilder()
    sb.Append(compilerPath).Append('\n') |> ignore
    sb.Append(File.GetLastWriteTimeUtc(compilerPath).Ticks).Append('\n') |> ignore

    for (name, value) in variables () do
        if name.StartsWith "BJOLANG_" && not (perCompile.Contains name) then
            sb.Append(name).Append('=').Append(value).Append('\n') |> ignore

    match nuget with
    | None -> ()
    | Some dir ->
        sb.Append("nuget=").Append(dir).Append('\n') |> ignore

        for list in [ "runtime.txt"; "native.txt"; "r2r.txt" ] do
            let path = Path.Combine(dir, list)
            let ticks = if File.Exists path then File.GetLastWriteTimeUtc(path).Ticks else 0L
            sb.Append(list).Append('=').Append(ticks).Append('\n') |> ignore

    sb.ToString()

/// FNV-1a, 64 bits, as 16 hex digits. Names the socket; `identity` itself is
/// compared by the server, so a collision costs a refused request.
let private hash (text: string) : string =
    let mutable h = 14695981039346656037UL

    for c in text do
        h <- (h ^^^ uint64 c) * 1099511628211UL

    h.ToString "x16"

/// The directory of the sockets, readable by this user only.
let private socketDirectory () : string =
    let dir =
        match Environment.GetEnvironmentVariable "XDG_RUNTIME_DIR" with
        | null | "" -> Path.Combine(Path.GetTempPath(), $"bjolang-serve-%s{Environment.UserName}")
        | runtime when Directory.Exists runtime -> Path.Combine(runtime, "bjolang-serve")
        | _ -> Path.Combine(Path.GetTempPath(), $"bjolang-serve-%s{Environment.UserName}")

    Directory.CreateDirectory(dir, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
    |> ignore

    dir

let private socketPathFor (id: string) : string =
    Path.Combine(socketDirectory (), hash id + ".sock")

// ---------------------------------------------------------------------------
// The client
// ---------------------------------------------------------------------------

/// Starts a server for `socketPath` in the background, in a session of its
/// own where `setsid` is installed, so that Ctrl-C at the terminal does not
/// reach it. Its standard streams are pipes that this process closes: a
/// caller that reads the client's output to its end must not wait for the
/// server.
let private startServer (socketPath: string) (nuget: string option) : unit =
    try
        let host = Environment.ProcessPath
        let serveArgs = [ "--serve"; socketPath; defaultArg nuget "" ]

        let command =
            if Path.GetFileNameWithoutExtension host = "dotnet" then
                host :: compilerPath :: serveArgs
            else
                host :: serveArgs

        let command =
            if File.Exists "/usr/bin/setsid" then "/usr/bin/setsid" :: command
            elif File.Exists "/bin/setsid" then "/bin/setsid" :: command
            else command

        let psi = Diagnostics.ProcessStartInfo(List.head command)

        for arg in List.tail command do
            psi.ArgumentList.Add arg

        psi.UseShellExecute <- false

        // Server GC, unless the user chose a collector. A server is
        // long-lived, so creating a heap per core is paid once, and the
        // collections run in parallel: a check of lib/std pauses for 120 ms
        // instead of 860 ms, and takes 2.0 s instead of 2.7 s. The server
        // uses about 175 MB more. The first request replaces the server's
        // environment with the client's, so the processes the server starts
        // do not inherit the setting.
        if isNull (Environment.GetEnvironmentVariable "DOTNET_gcServer") then
            psi.Environment["DOTNET_gcServer"] <- "1"

        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        use p = Diagnostics.Process.Start psi
        p.StandardInput.Close()
        p.StandardOutput.Close()
        p.StandardError.Close()
    with _ ->
        ()

let private writeRequest (stream: Stream) (id: string) (request: Request) =
    use w = new BinaryWriter(stream, UTF8Encoding(false), true)
    w.Write ProtocolVersion
    w.Write id
    w.Write request.Cwd
    w.Write request.Args.Length

    for arg in request.Args do
        w.Write arg

    w.Write request.Env.Length

    for (name, value) in request.Env do
        w.Write name
        w.Write value

    w.Flush()

/// How a forwarded compile ended.
type private Outcome =
    /// The server ran it, with this exit code.
    | Done of int
    /// The server was compiling something else, or warming up.
    | Busy
    /// The server is for another compiler or environment.
    | Refused
    /// The connection ended before the server sent any of the compile.
    | Lost

/// Copies the server's frames to this process's stdout and stderr.
///
/// A connection that ends after some output is `Done 1`, with a line that
/// says so: the client cannot compile again without repeating that output.
let private relay (stream: Stream) : Outcome =
    let reader = new BinaryReader(stream, UTF8Encoding(false), true)
    let stdout = Console.OpenStandardOutput()
    let stderr = Console.OpenStandardError()
    let mutable wrote = false

    let lost () =
        if wrote then
            stderr.Flush()
            Console.Error.WriteLine "bjolang: the compile server stopped before the compile ended."
            Done 1
        else
            Lost

    let rec loop () =
        match stream.ReadByte() with
        | -1 -> lost ()
        | tag when tag = int Tag.Stdout || tag = int Tag.Stderr ->
            let count = reader.ReadInt32()
            let bytes = reader.ReadBytes count

            if bytes.Length < count then
                lost ()
            else
                let target = if tag = int Tag.Stdout then stdout else stderr
                target.Write(bytes, 0, bytes.Length)
                target.Flush()
                wrote <- true
                loop ()
        | tag when tag = int Tag.Exit -> Done(reader.ReadInt32())
        | tag when tag = int Tag.Busy -> Busy
        | _ -> Refused

    try
        loop ()
    with
    | :? IOException
    | :? SocketException
    | :? EndOfStreamException -> lost ()

/// Connects to `path` and runs the request there. None when nothing listens.
let private attempt (path: string) (id: string) (argv: string[]) : Outcome option =
    use socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

    let connected =
        try
            socket.Connect(UnixDomainSocketEndPoint path)
            true
        with :? SocketException ->
            false

    if not connected then
        None
    else
        use stream = new NetworkStream(socket, false)

        try
            writeRequest
                stream
                id
                { Cwd = Environment.CurrentDirectory
                  Args = argv
                  Env = variables () }

            Some(relay stream)
        with
        | :? IOException
        | :? SocketException -> Some Lost

/// How long `BJOLANG_SERVE=wait` waits for a server to take the compile.
let private waitLimit = TimeSpan.FromSeconds 60.0

/// Runs `argv` in a server, and returns its exit code.
///
/// - None means this process compiles: forwarding is off, the arguments are
///   for a local mode, or no server could take the compile. When no server is
///   listening, one is started for the next compile.
/// - With `BJOLANG_SERVE=wait`, a server always runs the compile: one is
///   started when none listens, and a busy one is asked again until it takes
///   the compile. For tests that must compare a server's builds with a
///   process's own. A server that refuses the compile, or does not take it
///   within 60 seconds, is an error.
let tryForward (argv: string[]) : int option =
    let mode = Environment.GetEnvironmentVariable "BJOLANG_SERVE"

    if OperatingSystem.IsWindows()
       || mode = "0"
       || argv.Length = 0
       || argv |> Array.exists local.Contains then
        None
    else
        let nuget = nugetOf argv
        let id = identity nuget
        let path = socketPathFor id

        if mode <> "wait" then
            try
                match attempt path id argv with
                | None ->
                    startServer path nuget
                    None
                | Some(Done code) -> Some code
                | Some _ -> None
            with
            | :? IOException
            | :? UnauthorizedAccessException -> None
        else
            let clock = Diagnostics.Stopwatch.StartNew()

            let fail (why: string) =
                Console.Error.WriteLine $"bjolang: BJOLANG_SERVE=wait, and %s{why}."
                Some 1

            let rec loop started =
                if clock.Elapsed > waitLimit then
                    fail "no compile server took the compile within 60 seconds"
                else
                    match attempt path id argv with
                    | Some(Done code) -> Some code
                    | Some Refused -> fail "the compile server refused the compile"
                    | Some Busy
                    | Some Lost ->
                        Thread.Sleep 20
                        loop started
                    | None ->
                        if not started then
                            startServer path nuget

                        Thread.Sleep 20
                        loop true

            loop false

// ---------------------------------------------------------------------------
// The server
// ---------------------------------------------------------------------------

/// A console writer whose text goes to `Target`, which the server sets to
/// the current client's frames while a compile runs.
type private Switch() =
    inherit TextWriter()
    let mutable target = TextWriter.Null

    member _.Target
        with get () = target
        and set (w: TextWriter) = target <- w

    override _.Encoding = Encoding.UTF8
    override _.Write(c: char) = target.Write c
    override _.Write(text: string) = target.Write text
    override _.Write(buffer: char[], index: int, count: int) = target.Write(buffer, index, count)
    override _.Flush() = target.Flush()

/// The frames of one connection. Stdout and stderr share it, so the client
/// gets the two in the order they were written.
type private Frames(stream: Stream) =
    let header = Array.zeroCreate<byte> 5

    member this.Send(tag: byte, bytes: byte[], count: int) =
        if count > 0 then
            lock this (fun () ->
                header[0] <- tag
                Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(Span(header, 1, 4), count)
                stream.Write(header, 0, 5)
                stream.Write(bytes, 0, count))

    member this.Exit(code: int) =
        lock this (fun () ->
            header[0] <- Tag.Exit
            Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(Span(header, 1, 4), code)
            stream.Write(header, 0, 5)
            stream.Flush())

    member this.Flush() = lock this (fun () -> stream.Flush())

/// Encodes text as UTF-8 frames of one tag. Flushes at each line end, so the
/// client shows progress as it is written.
type private FrameWriter(frames: Frames, tag: byte) =
    inherit TextWriter()
    let encoder = UTF8Encoding(false).GetEncoder()
    let mutable bytes = Array.zeroCreate<byte> 1024

    override _.Encoding = Encoding.UTF8

    override this.Write(buffer: char[], index: int, count: int) =
        lock this (fun () ->
            let needed = encoder.GetByteCount(buffer, index, count, false)

            if needed > bytes.Length then
                bytes <- Array.zeroCreate (max needed (bytes.Length * 2))

            let n = encoder.GetBytes(buffer, index, count, bytes, 0, false)
            frames.Send(tag, bytes, n)

            if Array.IndexOf(buffer, '\n', index, count) >= 0 then
                frames.Flush())

    override this.Write(c: char) = this.Write([| c |], 0, 1)

    override this.Write(text: string) =
        if not (String.IsNullOrEmpty text) then
            let chars = text.ToCharArray()
            this.Write(chars, 0, chars.Length)

    override _.Flush() = frames.Flush()

let private readRequest (stream: Stream) : int * string * Request =
    use r = new BinaryReader(stream, UTF8Encoding(false), true)
    let version = r.ReadInt32()

    if version <> ProtocolVersion then
        version, "", { Cwd = ""; Args = [||]; Env = [||] }
    else
        let id = r.ReadString()
        let cwd = r.ReadString()
        let args = Array.init (r.ReadInt32()) (fun _ -> r.ReadString())
        let env = Array.init (r.ReadInt32()) (fun _ -> r.ReadString(), r.ReadString())
        version, id, { Cwd = cwd; Args = args; Env = env }

/// Makes the process environment the client's.
let private applyEnvironment (env: (string * string)[]) =
    let wanted = dict env

    for name in variables () |> Array.map fst do
        if not (wanted.ContainsKey name) then
            Environment.SetEnvironmentVariable(name, null)

    for (name, value) in env do
        if Environment.GetEnvironmentVariable name <> value then
            Environment.SetEnvironmentVariable(name, value)

/// Above this working set, the server exits after the compile it is running.
let private memoryLimit = 2L * 1024L * 1024L * 1024L

let private idleLimit () : TimeSpan =
    match Int32.TryParse(Environment.GetEnvironmentVariable "BJOLANG_SERVE_IDLE") with
    | true, seconds when seconds > 0 -> TimeSpan.FromSeconds(float seconds)
    | _ -> TimeSpan.FromMinutes 10.0

/// Takes the lock of `socketPath`, waiting up to 3 seconds for a server that
/// is exiting. None when another server holds it.
let private takeLock (socketPath: string) : FileStream option =
    let rec attempt n =
        try
            Some(new FileStream(socketPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        with :? IOException when n > 0 ->
            Thread.Sleep 100
            attempt (n - 1)

    try
        attempt 30
    with :? IOException ->
        None

/// Serves compiles on `socketPath` until the server is idle too long, and
/// returns the process exit code.
///
/// - `nuget` is the `--nuget` directory of the compiles this server takes, or
///   "" for compiles without one.
/// - `warm` runs once before the first compile. Clients get `Busy` meanwhile.
/// - `handle` runs one compile with the console, the working directory and
///   the environment set to the client's, and returns its exit code.
/// - The lock file beside the socket is held for the life of the process. A
///   second server for the same socket exits at once, and a socket file
///   whose lock nobody holds is left over from a server that died.
let serve (socketPath: string) (nuget: string) (warm: unit -> unit) (handle: Request -> int) : int =
    serving <- true

    match takeLock socketPath with
    | None -> 0
    | Some lockFile ->
        // Kept alive for the life of the process: a registration that is
        // collected stops cancelling its signal.
        let signals =
            [ PosixSignal.SIGINT; PosixSignal.SIGQUIT; PosixSignal.SIGHUP ]
            |> List.map (fun s -> PosixSignalRegistration.Create(s, fun ctx -> ctx.Cancel <- true))

        if File.Exists socketPath then
            File.Delete socketPath

        // On every way out that runs managed code: the idle exit, a client
        // that went away (`Environment.Exit`) and SIGTERM. The socket first,
        // so that no client connects to a server that is going.
        AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
            for path in [ socketPath; socketPath + ".lock" ] do
                try
                    File.Delete path
                with _ ->
                    ())

        let listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        listener.Bind(UnixDomainSocketEndPoint socketPath)
        listener.Listen 16

        let out = new Switch()
        let err = new Switch()
        Console.SetOut out
        Console.SetError err

        let ownIdentity = identity (if nuget = "" then None else Some nuget)
        let compilerTicks = File.GetLastWriteTimeUtc(compilerPath).Ticks
        let gate = new SemaphoreSlim(1, 1)
        let work = new BlockingCollection<Socket>()
        gate.Wait()

        let accept () =
            while true do
                let conn = listener.Accept()

                if gate.Wait 0 then
                    work.Add conn
                else
                    try
                        conn.Send([| Tag.Busy |]) |> ignore
                    with _ ->
                        ()

                    conn.Dispose()

        Thread(accept, IsBackground = true).Start()

        (try
            warm ()
         with _ ->
             ())

        gate.Release() |> ignore

        let serveConnection (conn: Socket) =
            use conn = conn
            conn.ReceiveTimeout <- 10000
            use stream = new NetworkStream(conn, false)
            let version, id, request = readRequest stream

            if version <> ProtocolVersion || id <> ownIdentity || not (Directory.Exists request.Cwd) then
                stream.WriteByte Tag.Refused
            else
                conn.ReceiveTimeout <- 0
                use buffered = new BufferedStream(stream, 65536)
                let frames = Frames(buffered)
                Environment.CurrentDirectory <- request.Cwd
                applyEnvironment request.Env
                out.Target <- new FrameWriter(frames, Tag.Stdout)
                err.Target <- new FrameWriter(frames, Tag.Stderr)
                use finished = new ManualResetEventSlim(false)

                // The client sends nothing after the request, so a receive
                // that returns is the client closing the connection.
                let watch () =
                    try
                        conn.Receive(Array.zeroCreate<byte> 1) |> ignore
                    with _ ->
                        ()

                    if not finished.IsSet then
                        Environment.Exit 130

                Thread(watch, IsBackground = true).Start()

                let code =
                    try
                        handle request
                    finally
                        out.Target <- TextWriter.Null
                        err.Target <- TextWriter.Null

                finished.Set()
                frames.Exit code

        let mutable lastUsed = DateTime.UtcNow

        let rec loop () =
            let mutable conn: Socket = null

            if work.TryTake(&conn, TimeSpan.FromSeconds 2.0) then
                (try
                    serveConnection conn
                 with _ ->
                     ())

                lastUsed <- DateTime.UtcNow
                gate.Release() |> ignore

                if Environment.WorkingSet <= memoryLimit then loop ()
            else
                let compilerChanged =
                    try
                        File.GetLastWriteTimeUtc(compilerPath).Ticks <> compilerTicks
                    with _ ->
                        true

                if DateTime.UtcNow - lastUsed < idleLimit () && not compilerChanged then
                    loop ()

        loop ()
        GC.KeepAlive signals
        GC.KeepAlive lockFile
        0
