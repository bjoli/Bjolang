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

/// Reading the build record a compile leaves beside its source, the
/// `.bjobuild` that `Build.writeBuildRecord` writes and describes.
///
/// The compiler reads it for one thing: early cutoff. A module whose import was
/// rebuilt is still current if what the import offers an importer — its
/// interface — is the same as when the module was built. The record says what
/// that was, and the import's own record says what it is now.
module Bjolang.BuildRecord

open System
open System.IO

type Record =
    { /// The artefact the build produced.
      Output: string
      /// Its last-write time when the record was written. A record whose
      /// artefact has been written since describes some other build.
      Written: int64 option
      /// This module's interface digest. A library that publishes macros has
      /// none: what an importer gets from it is code that runs during the
      /// importer's compile, which no digest of declarations covers.
      Interface: string option
      /// Whether the build wrote the artefact's interface file
      /// (`Bjolang.Runtime.BjoInterfaceFile`).
      InterfaceFile: bool
      /// Every assembly the build linked.
      Deps: string list
      /// The interface digest of each linked module as this build saw it. A
      /// linked module missing here is judged by its timestamp.
      InterfaceOf: Map<string, string>
      /// What the staleness check reads the source for, as the build found it:
      /// the files the module is made of, and its import forms as text. `None`
      /// for a record written without them.
      Facts: (string list * string list) option }

/// The record beside a source or an artefact: they share a directory and a
/// stem.
let pathFor (sourceOrArtefact: string) : string =
    Path.ChangeExtension(Path.GetFullPath sourceOrArtefact, ".bjobuild")

/// The keys whose value is a path.
let private pathKeys =
    set [ "output"; "compiler"; "roots"; "frameworks"; "nuget"; "nuget-list"; "aot"; "source"; "dep"; "fact-source" ]

/// The keys whose value is a name or a digest, a space, and a path.
let private pairKeys = set [ "link"; "native"; "interface-of" ]

/// `path` as a record in `dir` writes it.
/// - Relative to `dir` when the two share a directory below the root, so
///   that the record means the same files wherever the tree is mounted or
///   linked: `/home/u/p` and `/var/home/u/p` are one tree read two ways.
/// - Absolute otherwise, such as a .NET runtime under `/usr`.
let relativeTo (dir: string) (path: string) : string =
    let full = Path.GetFullPath path
    let dir = Path.GetFullPath dir

    let top (p: string) =
        let root = Path.GetPathRoot p
        root, p.Substring(root.Length).Split([| Path.DirectorySeparatorChar |], 2).[0]

    let fullRoot, fullTop = top full
    let dirRoot, dirTop = top dir

    if fullRoot = dirRoot && fullTop <> "" && fullTop = dirTop then
        Path.GetRelativePath(dir, full)
    else
        full

/// A path read from a record in `dir`: see `relativeTo`.
let resolveIn (dir: string) (path: string) : string =
    if Path.IsPathRooted path then path else Path.GetFullPath(Path.Combine(dir, path))

/// Applies `f` to the path in a record line, and returns other lines as they are.
let private mapPath (f: string -> string) (line: string) : string =
    match line.Split(' ', 2) with
    | [| key; value |] when pathKeys.Contains key -> key + " " + f value
    | [| key; value |] when pairKeys.Contains key ->
        match value.Split(' ', 2) with
        | [| name; path |] -> key + " " + name + " " + f path
        | _ -> line
    | _ -> line

/// The lines of a record to be written in `dir`, their paths relative to it.
let toWritten (dir: string) (lines: string list) : string list =
    lines |> List.map (mapPath (relativeTo dir))

let digestBytes (bytes: byte[]) : string =
    bytes |> Security.Cryptography.SHA256.HashData |> Convert.ToHexString

let digest (text: string) : string = digestBytes (Text.Encoding.UTF8.GetBytes text)

/// Parses the lines of a record in `dir`, its paths resolved against it.
let private parse (dir: string) (lines: string seq) : Record =
    let lines = lines |> Seq.map (mapPath (resolveIn dir))

    let empty =
        { Output = ""
          Written = None
          Interface = None
          InterfaceFile = false
          Deps = []
          InterfaceOf = Map.empty
          Facts = None }

    // A `fact-` line before the `facts` line that opens them has nothing to
    // belong to, and is ignored.
    let addFact (r: Record) (add: string list * string list -> string list * string list) =
        match r.Facts with
        | Some facts -> { r with Facts = Some(add facts) }
        | None -> r

    lines
    |> Seq.fold
        (fun r (line: string) ->
            match line.Split(' ', 2) with
            | [| "output"; v |] -> { r with Output = v }
            | [| "written"; v |] ->
                match Int64.TryParse v with
                | true, n -> { r with Written = Some n }
                | _ -> r
            | [| "interface"; v |] -> { r with Interface = Some v }
            | [| "interface-file" |] -> { r with InterfaceFile = true }
            | [| "dep"; v |] -> { r with Deps = v :: r.Deps }
            | [| "interface-of"; v |] ->
                match v.Split(' ', 2) with
                | [| hash; dll |] -> { r with InterfaceOf = Map.add dll hash r.InterfaceOf }
                | _ -> r
            | [| "facts" |] -> { r with Facts = Some([], []) }
            | [| "fact-source"; v |] -> addFact r (fun (sources, imports) -> v :: sources, imports)
            | [| "fact-import"; v |] -> addFact r (fun (sources, imports) -> sources, v :: imports)
            | _ -> r)
        empty
    |> fun r ->
        { r with
            Facts = r.Facts |> Option.map (fun (sources, imports) -> List.rev sources, List.rev imports) }

/// The record of the build that produced `artefact`, if that is what is on
/// disk now: a record left from an earlier build, one whose write failed after
/// the artefact was replaced, or one whose interface file is gone, answers
/// nothing.
let ofArtefact (artefact: string) : Record option =
    try
        let full = Path.GetFullPath artefact
        let path = pathFor full

        if not (File.Exists path && File.Exists full) then
            None
        else
            let r = parse (Path.GetDirectoryName path) (File.ReadLines path)

            if
                r.Output = full
                && r.Written = Some(File.GetLastWriteTimeUtc(full).Ticks)
                && (not r.InterfaceFile || File.Exists(Bjolang.Runtime.BjoInterfaceFile.PathFor full))
            then
                Some { r with Deps = List.rev r.Deps }
            else
                None
    with _ ->
        None

/// The interface digest of a built library, if its record vouches for one.
let interfaceOf (dll: string) : string option =
    ofArtefact dll |> Option.bind (fun r -> r.Interface)
