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

/// Which conditions can leave each function: the exception types a caller
/// could want to rescue, as against the defects that `Defects` lists.
///
/// - **Nodes** are top-level definitions. A lambda's body, a local function's
///   and a keyword default's belong to the definition they are written in.
/// - **Sources:**
///   - `(raise e)`: the type of `e`, narrowed through a cast to the
///     constructor it wraps. Counted only when `Defects.kindOf` says it is a
///     condition. Where the type is `System.Exception`, `e` is one the
///     function was given: a parameter, the `Err` of a `Result`, what a
///     thread or a fiber failed with. Raising it again adds nothing, since
///     it is counted where it was made, or by the lambda that made it.
///   - `(raise-err r)`, and `(raise (as-exception e))`: by the type of the
///     `Err`. A .NET exception type is itself, and a type with
///     `#:carries (T ...)` each `T`, whatever its kind
///     (`Registry.CarriedExceptions`). Any other adds nothing.
///   - a .NET call through an import with `#:raises (T ...)`: each `T`,
///     whatever its kind, less the types of the import's `#:exceptions`.
///   - a call of an imported definition that its module published in
///     `RaisingDefs`.
/// - **Edges** are calls of the module's own definitions, and a definition
///   named as an argument, which is counted as called.
/// - **Stops:** `(try body #:catch (T ...))` removes from what `body` can
///   raise each type that is one of `T ...` or under one.
/// - **Not counted:** defects, `panic!`, the cancellation a scope raises
///   at a yield point (`Bjolang.Runtime.Cancelled`,
///   `System.OperationCanceledException`), and a generator's
///   `Bjolang.Runtime.Discarded`.
/// - **Not edges:** a call through a value that holds a function, and a trait
///   method called through a dictionary. A set can miss what those raise.
/// - **A scope with several failing children** raises an
///   `AggregateException`. The set names the children's failures one at a
///   time, and does not have it.
///
/// A .NET call that no import declares (a dot call, or an import with neither
/// `#:raises` nor `#:no-raise`) adds nothing to a set. It is reported apart,
/// by `undeclaredCalls`. A call the compiler makes itself (it has no
/// metadata, as the conversion of a string) and a constant of an enum are
/// neither counted nor reported.
module Bjolang.RaiseGraph

open Bjolang.Lexer
open Bjolang.TypedAST

/// Why a definition can raise one type: the path from the definition to the
/// leaf, and where the leaf is called.
type Witness =
    { /// From the definition down to the leaf: the definitions called, then
      /// the leaf, which is `raise`, a .NET member or an imported definition.
      Path: string list
      Where: Range }

/// What decides whether a type that starts at a source or a call leaves the
/// body: the catches around it, and, inside the body of a `try` that is
/// raised again, the types of each such `#:catch`.
type private Guard =
    { Caught: string list
      Only: string list list }

/// One thing a body does that can raise: the types, the leaf, where, and its
/// guard.
type private Source =
    { Types: string list
      Leaf: string
      Where: Range
      Guard: Guard }

type private Call =
    { Callee: Name
      Where: Range
      Guard: Guard }

type private Scan =
    { Sources: Source list
      Calls: Call list
      /// .NET members called with no declaration, and where.
      Undeclared: (string * Range) list }

/// Concurrent because it is process-wide, and compilations in contexts of
/// their own (`Compilation.inNew`) can run at the same time.
let private typeOf =
    System.Collections.Concurrent.ConcurrentDictionary<string, System.Type option>()

let private resolve (name: string) : System.Type option =
    match typeOf.TryGetValue name with
    | true, t -> t
    | _ ->
        let t =
            try
                DotNetInterop.tryResolveType name
            with _ ->
                None

        typeOf[name] <- t
        t

/// Whether `t` is `catcher` or a type under it.
let private isUnder (t: string) (catcher: string) =
    t = catcher
    || (match resolve t, resolve catcher with
        | Some t, Some c -> c.IsAssignableFrom t
        | _ -> false)

let private caughtBy (caught: string list) (t: string) = caught |> List.exists (isUnder t)

/// Whether `t` gets past `g`.
let private passes (g: Guard) (t: string) =
    not (caughtBy g.Caught t) && g.Only |> List.forall (fun o -> caughtBy o t)

let private noGuard = { Caught = []; Only = [] }

/// The variable an `(Err e)` pattern binds.
let private errBinding (p: TypedPattern) =
    match p.Node with
    | TPConstruct(name, [ { Node = TPIdent v } ]) when Name.text name = "Err" || (Name.text name).EndsWith ".Err" -> Some v
    | _ -> None

/// A raise that its own runner takes, which no caller rescues:
/// - the cancellation of a scope, which each fiber can get at a yield point;
/// - `Discarded`, the way out of a generator of `(std test gen)`. Whoever
///   runs the generator reads `choices-discarded?`, not the exception.
let private isCancellation (t: string) =
    isUnder t "Bjolang.Runtime.Cancelled"
    || isUnder t "System.OperationCanceledException"
    || isUnder t "Bjolang.Runtime.Discarded"

/// The types marked `#:defect`, in this module and in what it imports.
let private markedDefects (registry: TraitRegistry) : Set<string> =
    registry.ClrClasses
    |> Map.toSeq
    |> Seq.choose (fun (_, info) -> if info.IsDefect then Some info.ClrName else None)
    |> Set.ofSeq

let private isCondition (marked: Set<string>) (t: string) =
    match resolve t with
    | Some clr -> Defects.kindOf marked clr = Defects.Condition
    | None -> not (Set.contains t marked)

/// The exception type `(raise e)` raises: the constructor under a cast, or
/// the static type of `e`. None for `System.Exception`, which is an
/// exception raised again (see the module's doc).
let rec private raisedType (registry: TraitRegistry) (e: TypedExpr) : string option =
    match e.Node with
    | TNewObject(clr, _, _) -> Some clr
    | TCast(inner, _)
    | TCaseCast(inner, _, _) -> raisedType registry inner
    | _ ->
        match Unification.prune registry e.Type with
        | TCon((Name.Is "System.Exception"), []) -> None
        | TCon(name, []) -> Some(Name.text name)
        | _ -> None

/// What an `Err` of type `t` holds, raised: a .NET exception type is itself
/// when it is a condition, and a type with `#:carries` the types it lists,
/// whatever their kind. Empty for
/// `System.Exception` and for a type that says nothing.
let private carriedBy (registry: TraitRegistry) (t: HMType) : string list =
    match Unification.prune registry t with
    | TCon((Name.Is "System.Exception"), []) -> []
    | TCon(name, args) ->
        match Map.tryFind name registry.CarriedExceptions with
        | Some types -> types
        | None ->
            match args, resolve (Name.text name) with
            | [], Some clr when
                typeof<System.Exception>.IsAssignableFrom clr
                && isCondition (markedDefects registry) (Name.text name)
                ->
                [ Name.text name ]
            | _ -> []
    | _ -> []

/// `(as-exception e)`, called as the trait method or by its name: `e`.
let private (|AsException|_|) (e: TypedExpr) : TypedExpr option =
    match e.Node with
    | TTraitCall({ Method = (Name.Is "as-exception") }, [ held ], []) -> Some held
    | TApply({ Node = TIdent((Name.Is "as-exception"), _) }, [ held ], []) -> Some held
    | _ -> None

/// The `Err` type of a `Result`.
let private errTypeOf (registry: TraitRegistry) (t: HMType) : HMType option =
    match Unification.prune registry t with
    | TCon((Name.Is "Result"), [ e; _ ]) -> Some e
    | _ -> None

/// The definitions a dependency published as raising, by the name a call
/// writes: as is, without a module-class qualifier, or through the alias an
/// import modifier made.
let private importedSet (registry: TraitRegistry) (name: Name) : string list option =
    let written = Naming.writtenNameOf name

    match Map.tryFind name registry.RaisingNames with
    | Some ts -> Some ts
    | None ->
        match Map.tryFind written registry.RaisingNames with
        | Some ts -> Some ts
        | None ->
            match Map.tryFind written registry.ImportAliases with
            | Some alias -> Map.tryFind alias.OriginalName registry.RaisingNames
            | None -> None

/// What a property import declares, found by the member: a property has no
/// overloads, so its type and name pick out the import. `None` when no
/// import names it.
let private propertyDecl (registry: TraitRegistry) (clrType: string option) (memberName: string) (kind: ClrExternKind) =
    let matching =
        registry.ClrExterns
        |> Map.toList
        |> List.filter (fun (_, info) ->
            info.MemberName = memberName
            && info.Kind = kind
            && (match clrType with
                | Some t -> info.ClrType = t
                | None -> info.IsInstance))
        |> List.sortBy (fun (name, _) -> Name.text name)
        |> List.map snd

    match matching with
    | [] -> None
    | infos -> Some(infos |> List.map (fun info -> info.Raises, info.Exceptions))

/// Where a walk is: the guard, the `try`s bound to a variable, the `Err`
/// variables that hold what a `try` caught, and whether to record .NET calls
/// that are not declared (not while a `try`'s body is walked again).
type private Context =
    { Guard: Guard
      Tries: Map<Name, string list * TypedExpr>
      Rethrows: Map<Name, string list * TypedExpr>
      Record: bool }

/// - `tasks`: whether a `(bjo ...)` body counts toward the definition it is
///   written in. Its failure is on its promise, and `promise-join` returns
///   it as a value; a scope does not raise it. It is counted for the sets so
///   that raising the joined `Exception` again stays counted.
let private scanBody (registry: TraitRegistry) (tasks: bool) (body: TypedExpr) : Scan =
    let sources = ResizeArray<Source>()
    let calls = ResizeArray<Call>()
    let undeclared = ResizeArray<string * Range>()

    let foreign (ctx: Context) (leaf: string) (where: Range) (raises: Ast.RaisesDecl) (exceptions: string list) =
        match raises with
        | Ast.Raises ts ->
            sources.Add
                { Types = ts
                  Leaf = leaf
                  Where = where
                  Guard = { ctx.Guard with Caught = exceptions @ ctx.Guard.Caught } }
        | Ast.NoRaise -> ()
        | Ast.Undeclared -> if ctx.Record then undeclared.Add(leaf, where)

    let property (ctx: Context) (clrType: string option) (memberName: string) (kind: ClrExternKind) (where: Range) =
        let leaf =
            match clrType with
            | Some t -> $"%s{t}.%s{memberName}"
            | None -> memberName

        match propertyDecl registry clrType memberName kind with
        | Some decls ->
            for (raises, exceptions) in decls do
                foreign ctx leaf where raises exceptions
        | None -> if ctx.Record then undeclared.Add(leaf, where)

    let call (ctx: Context) (name: Name) (where: Range) =
        calls.Add
            { Callee = name
              Where = where
              Guard = ctx.Guard }

    /// The `try` a match takes apart: written as the scrutinee, or bound to
    /// the variable it is.
    let tryOf (ctx: Context) (scrutinee: TypedExpr) =
        match scrutinee.Node with
        | TTryCatch(inner, types) -> Some(types, inner)
        | TIdent(name, _) -> Map.tryFind name ctx.Tries
        | _ -> None

    /// The context for an arm: its `(Err e)` holds what the `try` caught.
    let armContext (ctx: Context) (caught: (string list * TypedExpr) option) (pattern: TypedPattern) =
        match caught, errBinding pattern with
        | Some t, Some v -> { ctx with Rethrows = Map.add v t ctx.Rethrows }
        | _ -> ctx

    let rec walk (ctx: Context) (expr: TypedExpr) =
        let walk' = walk ctx

        match expr.Node with
        | TTryCatch(inner, types) -> walk { ctx with Guard = { ctx.Guard with Caught = types @ ctx.Guard.Caught } } inner

        // `(raise e)` of what a `try` caught raises again the conditions of
        // its body that the `#:catch` took.
        | TApply({ Node = TIdent((Name.Is "raise"), _) }, [ { Node = TIdent(v, _) } ], []) when ctx.Rethrows.ContainsKey v ->
            let types, inner = ctx.Rethrows[v]

            walk
                { ctx with
                    Guard = { ctx.Guard with Only = types :: ctx.Guard.Only }
                    Record = false }
                inner

        // `(raise (as-exception e))`: what the type of `e` carries.
        | TApply({ Node = TIdent((Name.Is "raise"), _) } as target, [ AsException held as arg ], kwArgs) ->
            match carriedBy registry held.Type with
            | [] -> ()
            | types ->
                sources.Add
                    { Types = types
                      Leaf = "as-exception"
                      Where = expr.Range
                      Guard = ctx.Guard }

            walk' target
            walk' arg
            kwArgs |> List.iter (snd >> walk')

        | TApply({ Node = TIdent((Name.Is "raise"), _) } as target, [ arg ], kwArgs) ->
            match raisedType registry arg with
            | Some t ->
                sources.Add
                    { Types = [ t ]
                      Leaf = "raise"
                      Where = expr.Range
                      Guard = ctx.Guard }
            | None -> ()

            walk' target
            walk' arg
            kwArgs |> List.iter (snd >> walk')

        // `(raise-err r)`: what the `Err` type of `r` carries.
        | TApply({ Node = TIdent((Name.Is "raise-err"), _) } as target, [ arg ], kwArgs) ->
            match errTypeOf registry arg.Type |> Option.map (carriedBy registry) with
            | Some(_ :: _ as types) ->
                sources.Add
                    { Types = types
                      Leaf = "raise-err"
                      Where = expr.Range
                      Guard = ctx.Guard }
            | _ -> ()

            walk' target
            walk' arg
            kwArgs |> List.iter (snd >> walk')

        | TApply(target, args, kwArgs) ->
            match target.Node with
            | TIdent(name, _) -> call ctx name expr.Range
            | _ -> walk' target

            // A definition named as an argument is counted as called, as a
            // lambda written there is.
            for a in args @ List.map snd kwArgs do
                match a.Node with
                | TIdent(name, _) -> call ctx name a.Range
                | _ -> walk' a

        | TLet(name, _, _, ({ Node = TTryCatch(inner, types) } as value), rest) ->
            walk' value
            walk { ctx with Tries = Map.add name (types, inner) ctx.Tries } rest

        | TMatch(scrutinee, clauses) ->
            walk' scrutinee
            let caught = tryOf ctx scrutinee

            for c in clauses do
                let armCtx = armContext ctx caught c.Pattern
                c.Guard |> Option.iter (walk armCtx)
                walk armCtx c.Body

        | TDefMatch(_, scrutinee, sequel, arms) ->
            walk' scrutinee
            walk' sequel
            let caught = tryOf ctx scrutinee

            for a in arms do
                walk (armContext ctx caught a.Pattern) a.Body

        | TForeignStaticCall(clrType, methodName, args, meta) ->
            let leaf = $"%s{clrType}.%s{methodName}"

            // With no metadata, the call is one the compiler makes itself, as
            // the conversion of a string, which raises no condition.
            match meta with
            | Some m -> foreign ctx leaf expr.Range m.Raises m.Exceptions
            | None -> ()

            args |> List.iter walk'

        | TDotMethodCall(receiver, methodName, args, meta) ->
            match meta with
            | Some m -> foreign ctx $"%s{m.DeclaringType}.%s{methodName}" expr.Range m.Raises m.Exceptions
            | None -> ()

            walk' receiver
            args |> List.iter walk'

        | TNewObject(clrType, args, meta) ->
            match meta with
            | Some m -> foreign ctx clrType expr.Range m.Raises m.Exceptions
            | None -> ()

            args |> List.iter walk'

        // A constant of an enum, as `FileMode.Open`, raises nothing.
        | TForeignStaticGet(clrType, _, _, _) when (resolve clrType |> Option.exists (fun t -> t.IsEnum)) -> ()

        | TForeignStaticGet(clrType, memberName, _, _) -> property ctx (Some clrType) memberName ExternGet expr.Range

        | TForeignStaticSet(clrType, memberName, value, _) ->
            property ctx (Some clrType) memberName ExternSet expr.Range
            walk' value

        | TDotPropertyGet(receiver, memberName, _, _) ->
            property ctx None memberName ExternGet expr.Range
            walk' receiver

        | TDotPropertySet(receiver, memberName, value, _) ->
            property ctx None memberName ExternSet expr.Range
            walk' receiver
            walk' value

        | TBjo(_, Ast.SpawnScoped) when not tasks -> ()

        | _ -> TypeVisitor.iterChildren walk' expr

    walk
        { Guard = noGuard
          Tries = Map.empty
          Rethrows = Map.empty
          Record = true }
        body

    { Sources = List.ofSeq sources
      Calls = List.ofSeq calls
      Undeclared = List.ofSeq undeclared }

let rec private collectNodes (registry: TraitRegistry) (tasks: bool) (decl: TDecl) : (Name * Scan) list =
    match decl with
    | TDefun(name, _, _, kwDefaults, _, _, _, body, _) ->
        let scans =
            scanBody registry tasks body
            :: (kwDefaults |> List.map (fun (_, _, e) -> scanBody registry tasks e))

        [ name,
          { Sources = scans |> List.collect (fun s -> s.Sources)
            Calls = scans |> List.collect (fun s -> s.Calls)
            Undeclared = scans |> List.collect (fun s -> s.Undeclared) } ]
    | TModule(_, decls, _) -> decls |> List.collect (collectNodes registry tasks)
    | _ -> []

/// The module's declarations as the type checker left them, before
/// `Monomorphise` and `TraitInline` rewrite them. Set by the pipeline. The
/// sets are computed from these: a copy of `raise-err` at a type, with its
/// `as-exception` spliced in, no longer says which `Err` type it raises. Per
/// compilation, so that a compilation in a context of its own does not see
/// another's.
let checkedDecls = Compilation.Per<TDecl list>(fun () -> [])

/// `raisingDefinitions`, with `tasks` as `scanBody` takes it.
let private definitionSets (registry: TraitRegistry) (tasks: bool) (decls: TDecl list) : Map<Name, Map<string, Witness>> =
    let nodes = decls |> List.collect (collectNodes registry tasks)
    let own = nodes |> List.map fst |> Set.ofList
    let marked = markedDefects registry

    let counts (fromRaise: bool) (t: string) =
        not (isCancellation t) && (not fromRaise || isCondition marked t)

    let start (name: Name, scan: Scan) =
        let found =
            [ for s in scan.Sources do
                  for t in s.Types do
                      if counts (s.Leaf = "raise") t && passes s.Guard t then
                          yield t, { Path = [ Name.text name; s.Leaf ]; Where = s.Where }

              // An imported definition is a leaf: its set is published whole.
              for c in scan.Calls do
                  if not (Set.contains c.Callee own) then
                      match importedSet registry c.Callee with
                      | Some ts ->
                          for t in ts do
                              if passes c.Guard t then
                                  yield t, { Path = [ Name.text name; Name.text c.Callee ]; Where = c.Where }
                      | None -> () ]

        // The first witness of each type, as the source has them.
        found
        |> List.fold (fun acc (t, w) -> if Map.containsKey t acc then acc else Map.add t w acc) Map.empty

    let mutable sets =
        nodes
        |> List.map (fun (name, scan) -> name, start (name, scan))
        |> Map.ofList

    // The fixpoint. A set only grows, and the types are finitely many, so it
    // ends.
    let mutable changed = true

    while changed do
        changed <- false

        for (name, scan) in nodes do
            let mutable mine = sets[name]

            for c in scan.Calls do
                if Set.contains c.Callee own then
                    for KeyValue(t, w) in sets[c.Callee] do
                        if not (Map.containsKey t mine) && passes c.Guard t then
                            mine <- Map.add t { w with Path = Name.text name :: w.Path } mine
                            changed <- true

            sets <- Map.add name mine sets

    sets |> Map.filter (fun _ s -> not s.IsEmpty)

/// For each definition of the module, each condition that can leave it, with
/// a witness. A definition that raises none is not in the map.
let raisingDefinitions (registry: TraitRegistry) (decls: TDecl list) : Map<Name, Map<string, Witness>> =
    definitionSets registry true decls

/// What the module publishes in `RaisingDefs`: for each of `exported` that
/// can raise a condition, the types. A name the module re-exports is
/// published with the set its own module published, since an importer reads
/// only the metadata of the module it imports.
let publishedSets (registry: TraitRegistry) (decls: TDecl list) (exported: Set<Name>) : (Name * string list) list =
    let own = raisingDefinitions registry decls

    exported
    |> Name.sortByText
    |> List.choose (fun name ->
        match Map.tryFind name own with
        | Some set -> Some(name, set |> Map.toList |> List.map fst)
        | None -> importedSet registry name |> Option.map (fun ts -> name, ts))

/// For each definition of the module, the .NET members it calls itself with
/// no declaration of what they raise, and where.
let undeclaredCalls (registry: TraitRegistry) (decls: TDecl list) : Map<Name, (string * Range) list> =
    decls
    |> List.collect (collectNodes registry true)
    |> List.choose (fun (name, scan) -> if scan.Undeclared.IsEmpty then None else Some(name, scan.Undeclared))
    |> Map.ofList

/// The paths of the files `bjo raises` names. A compilation of one of them
/// prints `report` after its checks.
let reportFor = System.Collections.Generic.HashSet<string>()

/// The name as the source writes it: without the suffix of a suspending copy
/// or of a copy made for one instantiation.
let private sourceName (name: string) =
    let name = Naming.writtenName name
    let specialised = name.IndexOf(Naming.specializedCopy "" "")

    if specialised > 0 then
        name.Substring(0, specialised)
    elif Naming.isSuspendingCopy name then
        name.Substring(0, name.Length - (Naming.suspendingCopy "").Length)
    else
        name

/// What `bjo raises` prints for a module:
///
/// - each definition that can raise a condition, with each type and the path
///   to where it starts;
/// - each definition that calls a .NET member with no declaration of what it
///   raises, with the member and where.
///
/// A definition and its copies are printed once, under the source's name.
let report (registry: TraitRegistry) (decls: TDecl list) : string =
    let sb = System.Text.StringBuilder()
    let line (s: string) = sb.Append(s).Append('\n') |> ignore

    let bySource (m: Map<Name, 'v>) (merge: 'v -> 'v -> 'v) =
        m
        |> Name.entriesByText
        |> List.fold
            (fun acc (name, v) ->
                let key = sourceName (Name.text name)

                match Map.tryFind key acc with
                | Some old -> Map.add key (merge old v) acc
                | None -> Map.add key v acc)
            Map.empty

    let raising =
        bySource (raisingDefinitions registry decls) (fun a b -> Map.fold (fun acc k v -> if Map.containsKey k acc then acc else Map.add k v acc) a b)

    let undeclared = bySource (undeclaredCalls registry decls) (fun a b -> List.distinct (a @ b))

    let width =
        Seq.append (Map.keys raising) (Map.keys undeclared)
        |> Seq.fold (fun w n -> max w n.Length) 0

    let pad (s: string) = s.PadRight(width + 2)

    if raising.IsEmpty then
        line "No definition can raise a condition."
    else
        for KeyValue(name, set) in raising do
            let mutable first = true

            for KeyValue(t, w) in set do
                line $"%s{pad (if first then name else System.String.Empty)}%s{t}"
                let path = w.Path |> List.map sourceName |> String.concat " -> "
                line $"%s{pad System.String.Empty}%s{path} (%s{Lexer.formatPos w.Where})"
                first <- false

    if not undeclared.IsEmpty then
        line ""
        line "Calls of .NET members that no import declares:"

        for KeyValue(name, calls) in undeclared do
            let mutable first = true

            for (leaf, where) in calls |> List.distinctBy fst do
                line $"%s{pad (if first then name else System.String.Empty)}%s{leaf} (%s{Lexer.formatPos where})"
                first <- false

    sb.ToString()

/// Whether the exception type `t` is `catcher` or a type under it.
let isUnderType (t: string) (catcher: string) = isUnder t catcher

/// Whether `t` is not counted: a defect, by the compiler's list and the
/// `#:defect` types, or the cancellation of a scope.
let isUncounted (registry: TraitRegistry) (t: string) =
    isCancellation t || not (isCondition (markedDefects registry) t)

/// Sets under the names the source writes: a definition and its copies are
/// one, with the first witness of each type.
let private mergedBySource (sets: Map<Name, Map<string, Witness>>) : Map<string, Map<string, Witness>> =
    sets
    |> Name.entriesByText
    |> List.fold
        (fun acc (name, set) ->
            let key = sourceName (Name.text name)

            let merged =
                match Map.tryFind key acc with
                | Some old -> Map.fold (fun m t w -> if Map.containsKey t m then m else Map.add t w m) old set
                | None -> set

            Map.add key merged acc)
        Map.empty

/// `raisingDefinitions`, under the names the source writes: a definition and
/// its copies are one, with the first witness of each type.
let bySourceName (registry: TraitRegistry) (decls: TDecl list) : Map<string, Map<string, Witness>> =
    mergedBySource (raisingDefinitions registry decls)

/// The module's mixed functions: each definition that returns a failure as
/// the `Err` of a `Result` and raises a failure of the same kind as well.
///
/// - The same kind is a condition under one that the `Err` type carries
///   (`carriedBy`): `IOException` for an `FsError`. An `Err` of
///   `System.Exception` carries any.
/// - An `Option`, and an `Err` of another kind than what is raised, are not
///   mixed: `None` is often the end of a stream, and a parser over a port
///   returns what it cannot parse and lets the port's failure through.
/// - Returns each once, under the name the source writes: the name, the
///   types it raises that its `Err` could hold, and where it is defined. A
///   suspending copy or a copy for one instantiation is its source's
///   definition, as in `bySourceName`.
/// - A `(bjo ...)` body is not counted: its failure is a value, the `Err` of
///   `promise-join`.
let mixedFunctions
    (registry: TraitRegistry)
    (decls: TDecl list)
    : (string * HMType * Map<string, Witness> * Range) list =
    let sets = mergedBySource (definitionSets registry false decls)

    let rec defuns (d: TDecl) =
        match d with
        | TDefun(name, _, _, _, _, ret, _, _, r) -> [ name, ret, r ]
        | TModule(_, ds, _) -> List.collect defuns ds
        | _ -> []

    decls
    |> List.collect defuns
    |> List.choose (fun (name, ret, r) ->
        let key = sourceName (Name.text name)

        match Unification.prune registry ret, Map.tryFind key sets with
        | TCon((Name.Is "Result"), [ err; _ ]), Some set ->
            let holds =
                match Unification.prune registry err with
                | TCon((Name.Is "System.Exception"), []) -> fun (_: string) -> true
                | _ ->
                    let carried = carriedBy registry err
                    fun t -> carried |> List.exists (isUnder t)

            let same = set |> Map.filter (fun t _ -> holds t)
            if same.IsEmpty then None else Some(key, Unification.prune registry err, same, r)
        | _ -> None)
    |> List.distinctBy (fun (key, _, _, _) -> key)

/// A witness as the report writes it: `f -> g -> raise (file.bjo:3:5)`.
let pathText (w: Witness) =
    let path = w.Path |> List.map sourceName |> String.concat " -> "
    $"%s{path} (%s{Lexer.formatPos w.Where})"
