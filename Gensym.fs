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

module Bjolang.Gensym

/// The compiler's *single* source of invented names.
///
/// A single, global counter is necessary because the inliner splices bodies
/// that already contain `LoopLowering` names into functions where `Codegen`
/// will later hoist temporaries. A shared counter guarantees these names
/// remain distinct across passes.
let private counter = Compilation.Per(fun () -> 0)

/// The names of the shape `fresh` makes that source has written.
///
/// `x__1` is an identifier a program may write, so a fresh `x__1` would be a
/// binder that captures the program's own variable of that name. The lexer
/// reserves every such name it reads, and `fresh` passes over them.
let private written = Compilation.PerSet<Name>()

/// Returns true if `name` has the shape produced by `fresh`: a prefix, `__`, and digits.
let private isFreshShaped (name: Name) : bool =
    let name = Name.text name

    match name.LastIndexOf("__", System.StringComparison.Ordinal) with
    | -1 -> false
    | i ->
        let start = i + 2
        if start >= name.Length then
            false
        else
            let mutable j = start
            while j < name.Length && System.Char.IsDigit name[j] do
                j <- j + 1
            j = name.Length

/// Every name the source of this compilation has written, of any shape.
///
/// What tells a program's own local from one the compiler invented, once both
/// are C# locals in a PDB: `loopcur__75` and `__init__65` are names nobody
/// writes, and `x__23` is the `x` somebody did (see `PdbNames`).
let private sourceNames = Compilation.PerSet<Name>()

/// The list `reserve` adds each name to while `recording` runs, or null.
/// Part of `State`, so a compilation that `Session.isolated` runs inside a
/// recording does not add its names to it.
let private recorder = Compilation.Per<ResizeArray<Name>>(fun () -> null)

/// Reserves a name source has written, so that `fresh` never makes it.
let reserve (name: Name) : unit =
    sourceNames.Add name |> ignore

    if isFreshShaped name then
        written.Add name |> ignore

    match recorder.Value with
    | null -> ()
    | names -> names.Add name

/// The names one piece of work reserved, and whether it made a fresh name.
/// See `recording`.
type Recording =
    { Reserved: Name list
      MadeNames: bool }

/// Starts to record the names `reserve` is given. Pass the result to
/// `stopRecording`.
///
/// - For a cache of work that reads text: the work reserves the names it
///   reads, and a compilation that takes the cached result instead has to
///   reserve them too. Otherwise `fresh` can make a name that a cached body
///   already holds.
/// - Work that made a fresh name must not be cached: its names depend on the
///   counter of the compilation that did it.
/// - Recordings nest. A name recorded by an inner one is recorded by the outer
///   one too.
/// - Use `recording` where the work is one function. If the work raises before
///   `stopRecording`, the recording stays on until `Session` restores the
///   state of the compilation, and only collects names nobody reads.
let startRecording () : ResizeArray<Name> * ResizeArray<Name> * int =
    let outer = recorder.Value
    let names = ResizeArray<Name>()
    recorder.Value <- names
    outer, names, counter.Value

/// Stops the recording `startRecording` returned, and returns what it saw.
let stopRecording ((outer, names, counterBefore): ResizeArray<Name> * ResizeArray<Name> * int) : Recording =
    recorder.Value <- outer

    match outer with
    | null -> ()
    | o -> o.AddRange names

    { Reserved = List.ofSeq names
      MadeNames = counter.Value <> counterBefore }

/// Runs `f`, and returns its result with what it reserved and made. See
/// `startRecording`.
let recording (f: unit -> 'a) : 'a * Recording =
    let started = startRecording ()

    let result =
        try
            f ()
        with _ ->
            stopRecording started |> ignore
            reraise ()

    result, stopRecording started

/// Identifiers read from real source files, as (file, name) pairs. Unlike
/// `sourceNames`, this excludes text the compiler lexes for its own purposes,
/// such as the metadata of imported modules, which contains generated names.
let private userWritten = Compilation.PerSet<struct (string * Name)>()

/// Records that the source file `file` contains the identifier `name`.
/// Called by `Lexer.tokenizeSource`.
let noteUserWritten (file: string) (name: Name) : unit =
    userWritten.Add(struct (file, name)) |> ignore

/// Returns true if the lexer read the identifier `name` from the source file
/// `file` during this compilation, i.e. the user typed it there.
let isUserWritten (file: string) (name: Name) : bool =
    userWritten.Contains(struct (file, name))

/// Whether source this compilation read has written `name`.
let isWritten (name: Name) : bool = sourceNames.Contains name

/// Every name source this compilation read has written.
let writtenNames () : Name seq = sourceNames

/// Identifiers that the compiler itself puts into source text before lexing
/// it: the bindings the REPL wraps around each entry (see `Repl`).
///
/// They go through the lexer like user code, so `isWritten` returns true for
/// them. `Unused.rejectNames` uses this set to avoid rejecting them as
/// user-written names containing `_`.
let compilerWritten: Set<Name> =
    set [ "__bjo_value"; "__bjo_show"; "__bjo_anchor" ] |> Set.map Name.ofString

/// `prefix__N`, with `N` unique across the whole compilation, and not a name
/// source has written (see `reserve`).
///
/// The `__N` suffix is not decoration. `Codegen.sanitizeIdent` is not
/// injective — `a-b` and `asubb` both become `asubb` — so a renamed binder may
/// not rely on its base name to distinguish it. The counter does.
let fresh (prefix: string) : Name =
    let next () =
        counter.Value <- counter.Value + 1
        Name.ofString $"%s{prefix}__%d{counter.Value}"

    let mutable name = next ()

    while written.Contains name do
        name <- next ()

    name

/// The counter's value, and a way to put it back.
///
/// One compilation's invented names must not depend on what was compiled before
/// it in the same process: a module's `.dll` is judged stale by timestamp, so
/// two builds of unchanged source that differ in a `tmp__37` are a cache that
/// starts missing. A process boundary used to guarantee that for free. These
/// are what `Session` brackets an in-process module compilation with instead.
///
/// A REPL entry is the other case and uses the same pair the other way: the
/// counter is *not* put back, so two entries never invent the same name — entry
/// 4's `tmp__12` and entry 9's would otherwise be one C# member in two
/// assemblies, and the one loaded second is the one that wins.
///
/// The names source has written go with the counter, for the same reason:
/// which names `fresh` passes over depends on what was read.
type State =
    { Counter: int
      Written: Set<Name>
      SourceNames: Set<Name>
      Recorder: ResizeArray<Name> }

let emptyState: State =
    { Counter = 0
      Written = Set.empty
      SourceNames = Set.empty
      Recorder = null }

let snapshot () : State =
    { Counter = counter.Value
      Written = Set.ofSeq written
      SourceNames = Set.ofSeq sourceNames
      Recorder = recorder.Value }

let restore (state: State) : unit =
    counter.Value <- state.Counter
    recorder.Value <- state.Recorder
    written.Clear()
    written.UnionWith state.Written
    sourceNames.Clear()
    sourceNames.UnionWith state.SourceNames

/// The base name a `fresh` name was derived from, as text: `x__12` is `x`.
/// For diagnostics, and as the prefix of another fresh name.
let baseName (name: string) : string =
    match name.LastIndexOf("__", System.StringComparison.Ordinal) with
    | -1 -> name
    | i ->
        let start = i + 2
        if start >= name.Length then
            name
        else
            let mutable j = start
            while j < name.Length && System.Char.IsDigit name[j] do
                j <- j + 1
            if j = name.Length then name.Substring(0, i) else name

/// A fresh name with the same base name as `name`: `x__12` gives `x__N`.
let freshLike (name: Name) : Name = fresh (baseName (Name.text name))
