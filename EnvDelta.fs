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

/// What checking a declaration group changed in an environment, as a value
/// that can be applied to another environment.
///
/// - `diff before after` returns the change: for each field that is not the
///   same object in both, the entries that differ, each with its value before
///   and after.
/// - `apply delta env` returns `env` with the change made, or None when `env`
///   does not hold the before value of every entry the change touches. An
///   entry's value is compared by reference first, then structurally, and an
///   inline template without its body (`equal`).
/// - A field whose change has no entries to list (a list that is not extended
///   at its head, a function) makes `diff` return None.
/// - `UnitTable.Current` and `Env.CurrentModule` are set without a guard: a
///   module check sets them to its own module.
/// - `Env.Resolved` and `Env.ResolvedFunMetas` are left as they are: each
///   declaration sets them again (`scratchField`).
///
/// Every field of `Env`, `TraitRegistry` and `UnitTable.Table` is listed in
/// `fields`. The first `diff` raises when a record has a field the list does
/// not cover.
module Bjolang.EnvDelta

open System.Collections.Generic
open Bjolang.TypedAST

/// One field's change.
[<NoEquality; NoComparison>]
type private Change =
    { /// Whether an environment holds the before value of every entry.
      Holds: Env -> bool
      Apply: Env -> Env }

/// The changes to an environment's fields, in field order.
[<NoEquality; NoComparison>]
type Delta = private { Changes: Change list }

/// Whether `a` and `b` are the same value: by reference for a reference type.
let inline private same (a: 'v) (b: 'v) : bool =
    if typeof<'v>.IsValueType then
        EqualityComparer<'v>.Default.Equals(a, b)
    else
        obj.ReferenceEquals(a, b)

/// Whether `a` and `b` are equal: by reference first, then structurally.
///
/// - Two inline templates are compared by everything but their bodies, as
///   `Inference` compares declarations. Each check wraps a body in a `Lazy` of
///   its own (`ColourTwins.resolveByColour`), so a body is never the same
///   object twice.
let private equal (a: 'v) (b: 'v) : bool =
    same a b
    || match box a with
       | :? InlineTemplate as t -> Unchecked.equals { t with Body = (unbox<InlineTemplate> b).Body } (unbox<InlineTemplate> b)
       | _ -> Unchecked.equals a b

let private equalOption (a: 'v voption) (b: 'v voption) : bool =
    match a, b with
    | ValueSome a, ValueSome b -> equal a b
    | ValueNone, ValueNone -> true
    | _ -> false

/// Returns the entries of an F# map that differ, with their values before and
/// after. Traverses both maps in key order.
let private diffMap (before: Map<'k, 'v>) (after: Map<'k, 'v>) : struct ('k * 'v voption * 'v voption) array =
    let touched = ResizeArray()
    use b = (before :> seq<KeyValuePair<'k, 'v>>).GetEnumerator()
    use a = (after :> seq<KeyValuePair<'k, 'v>>).GetEnumerator()
    let mutable hasB = b.MoveNext()
    let mutable hasA = a.MoveNext()

    while hasB || hasA do
        let c =
            if not hasA then -1
            elif not hasB then 1
            else compare b.Current.Key a.Current.Key

        if c = 0 then
            if not (same b.Current.Value a.Current.Value) then
                touched.Add(struct (a.Current.Key, ValueSome b.Current.Value, ValueSome a.Current.Value))

            hasB <- b.MoveNext()
            hasA <- a.MoveNext()
        elif c < 0 then
            touched.Add(struct (b.Current.Key, ValueSome b.Current.Value, ValueNone))
            hasB <- b.MoveNext()
        else
            touched.Add(struct (a.Current.Key, ValueNone, ValueSome a.Current.Value))
            hasA <- a.MoveNext()

    touched.ToArray()

/// Returns the entries of a CHAMP map that differ, with their values before
/// and after.
let private diffChamp (before: ChampMap<'k, 'v>) (after: ChampMap<'k, 'v>) : struct ('k * 'v voption * 'v voption) array =
    let touched = ResizeArray()

    for KeyValue(key, value) in after do
        match before.TryGetValue key with
        | true, old when same old value -> ()
        | true, old -> touched.Add(struct (key, ValueSome old, ValueSome value))
        | _ -> touched.Add(struct (key, ValueNone, ValueSome value))

    for KeyValue(key, value) in before do
        if not (after.ContainsKey key) then
            touched.Add(struct (key, ValueSome value, ValueNone))

    touched.ToArray()

/// Returns the elements whose presence differs, each with whether it is in
/// `after`. Traverses both sets in order.
let private diffSet (before: Set<'k>) (after: Set<'k>) : struct ('k * bool) array =
    let touched = ResizeArray()
    use b = (before :> seq<'k>).GetEnumerator()
    use a = (after :> seq<'k>).GetEnumerator()
    let mutable hasB = b.MoveNext()
    let mutable hasA = a.MoveNext()

    while hasB || hasA do
        let c =
            if not hasA then -1
            elif not hasB then 1
            else compare b.Current a.Current

        if c = 0 then
            hasB <- b.MoveNext()
            hasA <- a.MoveNext()
        elif c < 0 then
            touched.Add(struct (b.Current, false))
            hasB <- b.MoveNext()
        else
            touched.Add(struct (a.Current, true))
            hasA <- a.MoveNext()

    touched.ToArray()

/// How a field's change is found: None when the field is the same object
/// before and after, Some None when the change cannot be listed.
type private Field = Env -> Env -> Change option option

let private mapField (get: Env -> Map<'k, 'v>) (set: Map<'k, 'v> -> Env -> Env) : Field =
    fun before after ->
        let b = get before
        let a = get after

        if obj.ReferenceEquals(b, a) then
            None
        else
            let touched = diffMap b a

            Some(
                Some
                    { Holds =
                        fun env ->
                            let m = get env
                            touched |> Array.forall (fun (struct (k, old, _)) -> equalOption (Map.tryFind k m |> ValueOption.ofOption) old)
                      Apply =
                        fun env ->
                            let m =
                                touched
                                |> Array.fold
                                    (fun m (struct (k, _, value)) ->
                                        match value with
                                        | ValueSome v -> Map.add k v m
                                        | ValueNone -> Map.remove k m)
                                    (get env)

                            set m env }
            )

let private champField (get: Env -> ChampMap<'k, 'v>) (set: ChampMap<'k, 'v> -> Env -> Env) : Field =
    fun before after ->
        let b = get before
        let a = get after

        if obj.ReferenceEquals(b, a) then
            None
        else
            let touched = diffChamp b a

            let tryFind k (m: ChampMap<'k, 'v>) =
                match m.TryGetValue k with
                | true, v -> ValueSome v
                | _ -> ValueNone

            Some(
                Some
                    { Holds =
                        fun env ->
                            let m = get env
                            touched |> Array.forall (fun (struct (k, old, _)) -> equalOption (tryFind k m) old)
                      Apply =
                        fun env ->
                            let m =
                                touched
                                |> Array.fold
                                    (fun (m: ChampMap<'k, 'v>) (struct (k, _, value)) ->
                                        match value with
                                        | ValueSome v -> m.Set(k, v)
                                        | ValueNone -> m.Remove k)
                                    (get env)

                            set m env }
            )

let private setField (get: Env -> Set<'k>) (set: Set<'k> -> Env -> Env) : Field =
    fun before after ->
        let b = get before
        let a = get after

        if obj.ReferenceEquals(b, a) then
            None
        else
            let touched = diffSet b a

            Some(
                Some
                    { Holds =
                        fun env ->
                            let s = get env
                            touched |> Array.forall (fun (struct (k, present)) -> Set.contains k s <> present)
                      Apply =
                        fun env ->
                            let s =
                                touched
                                |> Array.fold
                                    (fun s (struct (k, present)) -> if present then Set.add k s else Set.remove k s)
                                    (get env)

                            set s env }
            )

/// A list that a check extends at its head.
let private listField (get: Env -> 'v list) (set: 'v list -> Env -> Env) : Field =
    fun before after ->
        let b = get before
        let a = get after

        if obj.ReferenceEquals(b, a) then
            None
        else
            let extra = List.length a - List.length b

            let rec drop n (l: 'v list) = if n = 0 then l else drop (n - 1) (List.tail l)

            if extra > 0 && obj.ReferenceEquals(drop extra a, b) then
                let added = List.take extra a

                Some(
                    Some
                        { Holds = fun _ -> true
                          Apply = fun env -> set (added @ get env) env }
                )
            else
                Some None

/// A value replaced whole: the change holds where the field is equal to its
/// value before.
let private valueField (get: Env -> 'v) (set: 'v -> Env -> Env) : Field =
    fun before after ->
        let b = get before
        let a = get after

        if same b a then
            None
        else
            Some(
                Some
                    { Holds = fun env -> equal (get env) b
                      Apply = fun env -> set a env }
            )

/// A value a check sets to its own: the change always holds.
let private ownField (get: Env -> 'v) (set: 'v -> Env -> Env) : Field =
    fun before after ->
        let a = get after

        if same (get before) a then
            None
        else
            Some(
                Some
                    { Holds = fun _ -> true
                      Apply = fun env -> set a env }
            )

/// A field each top-level declaration sets before it is checked
/// (`CheckDecl.checkDeclNode`). What a module check leaves in it is what its
/// last declaration found, and the next declaration sets it again, so a delta
/// leaves it as it is and `differences` does not compare it.
let private scratchField (_: Env -> 'v) : Field = fun _ _ -> None

/// A function: a change cannot be listed.
let private opaqueField (get: Env -> 'v) : Field =
    fun before after -> if same (get before) (get after) then None else Some None

let inline private reg (f: TraitRegistry -> TraitRegistry) (env: Env) = { env with Registry = f env.Registry }

let inline private units (f: UnitTable.Table -> UnitTable.Table) (env: Env) =
    { env with Registry = { env.Registry with UnitTable = f env.Registry.UnitTable } }

/// Every field of `Env`, `TraitRegistry` and `UnitTable.Table`, by record.
let private envFields: Field list =
    [ champField (fun e -> e.Bindings) (fun v e -> { e with Bindings = v })
      mapField (fun e -> e.LocalBindings) (fun v e -> { e with LocalBindings = v })
      scratchField (fun e -> e.Resolved)
      scratchField (fun e -> e.ResolvedFunMetas)
      setField (fun e -> e.Unshadowed) (fun v e -> { e with Unshadowed = v })
      setField (fun e -> e.TraitMethodNames) (fun v e -> { e with TraitMethodNames = v })
      mapField (fun e -> e.DeprecatedNames) (fun v e -> { e with DeprecatedNames = v })
      valueField (fun e -> e.ImplMethod) (fun v e -> { e with ImplMethod = v })
      mapField (fun e -> e.ImplSites) (fun v e -> { e with ImplSites = v })
      champField (fun e -> e.FunMetas) (fun v e -> { e with FunMetas = v })
      ownField (fun e -> e.CurrentModule) (fun v e -> { e with CurrentModule = v })
      mapField (fun e -> e.Escapes) (fun v e -> { e with Escapes = v }) ]

let private registryFields: Field list =
    [ setField (fun e -> e.Registry.LocalTypes) (fun v -> reg (fun r -> { r with LocalTypes = v }))
      mapField (fun e -> e.Registry.Traits) (fun v -> reg (fun r -> { r with Traits = v }))
      mapField (fun e -> e.Registry.TraitMethods) (fun v -> reg (fun r -> { r with TraitMethods = v }))
      champField (fun e -> e.Registry.Implementations) (fun v -> reg (fun r -> { r with Implementations = v }))
      champField (fun e -> e.Registry.ImplTargets) (fun v -> reg (fun r -> { r with ImplTargets = v }))
      champField (fun e -> e.Registry.ImplsByHead) (fun v -> reg (fun r -> { r with ImplsByHead = v }))
      mapField (fun e -> e.Registry.BlanketImpls) (fun v -> reg (fun r -> { r with BlanketImpls = v }))
      mapField (fun e -> e.Registry.TraitOrigins) (fun v -> reg (fun r -> { r with TraitOrigins = v }))
      setField (fun e -> e.Registry.LinkedTraits) (fun v -> reg (fun r -> { r with LinkedTraits = v }))
      mapField (fun e -> e.Registry.PendingImpls) (fun v -> reg (fun r -> { r with PendingImpls = v }))
      listField (fun e -> e.Registry.PinnedAssocs) (fun v -> reg (fun r -> { r with PinnedAssocs = v }))
      champField (fun e -> e.Registry.InlineMethods) (fun v -> reg (fun r -> { r with InlineMethods = v }))
      mapField (fun e -> e.Registry.ConstrainedBodies) (fun v -> reg (fun r -> { r with ConstrainedBodies = v }))
      setField (fun e -> e.Registry.InlineCopies) (fun v -> reg (fun r -> { r with InlineCopies = v }))
      setField (fun e -> e.Registry.NotInlined) (fun v -> reg (fun r -> { r with NotInlined = v }))
      mapField (fun e -> e.Registry.Aliases) (fun v -> reg (fun r -> { r with Aliases = v }))
      mapField (fun e -> e.Registry.Newtypes) (fun v -> reg (fun r -> { r with Newtypes = v }))
      mapField (fun e -> e.Registry.ImportAliases) (fun v -> reg (fun r -> { r with ImportAliases = v }))
      mapField (fun e -> e.Registry.CaseSpellings) (fun v -> reg (fun r -> { r with CaseSpellings = v }))
      mapField (fun e -> e.Registry.TypeSpellings) (fun v -> reg (fun r -> { r with TypeSpellings = v }))
      mapField (fun e -> e.Registry.TraitSpellings) (fun v -> reg (fun r -> { r with TraitSpellings = v }))
      mapField (fun e -> e.Registry.Records) (fun v -> reg (fun r -> { r with Records = v }))
      mapField (fun e -> e.Registry.RecordFields) (fun v -> reg (fun r -> { r with RecordFields = v }))
      mapField (fun e -> e.Registry.MutableRecordFields) (fun v -> reg (fun r -> { r with MutableRecordFields = v }))
      mapField (fun e -> e.Registry.Unions) (fun v -> reg (fun r -> { r with Unions = v }))
      mapField (fun e -> e.Registry.Grammars) (fun v -> reg (fun r -> { r with Grammars = v }))
      mapField (fun e -> e.Registry.ClrClasses) (fun v -> reg (fun r -> { r with ClrClasses = v }))
      mapField (fun e -> e.Registry.ClrExterns) (fun v -> reg (fun r -> { r with ClrExterns = v }))
      mapField (fun e -> e.Registry.ExternOrigins) (fun v -> reg (fun r -> { r with ExternOrigins = v }))
      mapField (fun e -> e.Registry.OpaqueTypes) (fun v -> reg (fun r -> { r with OpaqueTypes = v }))
      mapField (fun e -> e.Registry.CarriedExceptions) (fun v -> reg (fun r -> { r with CarriedExceptions = v }))
      mapField (fun e -> e.Registry.OpaqueCases) (fun v -> reg (fun r -> { r with OpaqueCases = v }))
      setField (fun e -> e.Registry.BlockingNames) (fun v -> reg (fun r -> { r with BlockingNames = v }))
      setField (fun e -> e.Registry.WaitingNames) (fun v -> reg (fun r -> { r with WaitingNames = v }))
      mapField (fun e -> e.Registry.RaisingNames) (fun v -> reg (fun r -> { r with RaisingNames = v }))
      mapField (fun e -> e.Registry.RunTimeTypeParams) (fun v -> reg (fun r -> { r with RunTimeTypeParams = v }))
      setField (fun e -> e.Registry.NonBlockingNames) (fun v -> reg (fun r -> { r with NonBlockingNames = v }))
      mapField (fun e -> e.Registry.ElsewhereParams) (fun v -> reg (fun r -> { r with ElsewhereParams = v }))
      mapField (fun e -> e.Registry.DoubleDefs) (fun v -> reg (fun r -> { r with DoubleDefs = v }))
      setField (fun e -> e.Registry.GeneratedCopies) (fun v -> reg (fun r -> { r with GeneratedCopies = v }))
      setField (fun e -> e.Registry.InferredCopies) (fun v -> reg (fun r -> { r with InferredCopies = v }))
      setField (fun e -> e.Registry.ColourDeclared) (fun v -> reg (fun r -> { r with ColourDeclared = v }))
      opaqueField (fun e -> e.Registry.ReturnOnlyGenerics)
      opaqueField (fun e -> e.Registry.KeywordOnlyGenerics)
      opaqueField (fun e -> e.Registry.LambdaOnlyGenerics) ]

let private unitFields: Field list =
    [ mapField (fun e -> e.Registry.UnitTable.Dimensions) (fun v -> units (fun t -> { t with Dimensions = v }))
      mapField (fun e -> e.Registry.UnitTable.Bases) (fun v -> units (fun t -> { t with Bases = v }))
      mapField (fun e -> e.Registry.UnitTable.Units) (fun v -> units (fun t -> { t with Units = v }))
      mapField (fun e -> e.Registry.UnitTable.Prefixes) (fun v -> units (fun t -> { t with Prefixes = v }))
      listField (fun e -> e.Registry.UnitTable.Sources) (fun v -> units (fun t -> { t with Sources = v }))
      ownField (fun e -> e.Registry.UnitTable.Current) (fun v -> units (fun t -> { t with Current = v })) ]

/// Raises when a record has a field `fields` does not list. Forced by the
/// first `diff`, so that a compiler that never diffs pays no reflection.
let private covered =
    lazy
        // `Registry` and `UnitTable` are records of their own, listed field
        // by field below them.
        let check (t: System.Type) (listed: int) =
            let count = Microsoft.FSharp.Reflection.FSharpType.GetRecordFields(t).Length

            if count <> listed then
                failwithf $"internal: EnvDelta lists %d{listed} fields of %s{t.Name}, which has %d{count}."

        check typeof<Env> (envFields.Length + 1)
        check typeof<TraitRegistry> (registryFields.Length + 1)
        check typeof<UnitTable.Table> unitFields.Length

let private fields = envFields @ registryFields @ unitFields

/// Returns the change from `before` to `after`, or None when a field changed
/// in a way that cannot be listed. See the module comment.
let diff (before: Env) (after: Env) : Delta option =
    covered.Force()

    let rec go acc (fields: Field list) =
        match fields with
        | [] -> Some { Changes = List.rev acc }
        | field :: rest ->
            match field before after with
            | None -> go acc rest
            | Some(Some change) -> go (change :: acc) rest
            | Some None -> None

    go [] fields

/// Returns `env` with `delta` made, or None when `env` does not hold the
/// before value of an entry `delta` touches.
let apply (delta: Delta) (env: Env) : Env option =
    if delta.Changes |> List.forall (fun c -> c.Holds env) then
        Some(delta.Changes |> List.fold (fun env c -> c.Apply env) env)
    else
        None

/// Returns the fields in which `a` and `b` differ, compared structurally: for
/// checking that an applied delta gives what a check gives.
let differences (a: Env) (b: Env) : string list =
    let names =
        (Microsoft.FSharp.Reflection.FSharpType.GetRecordFields typeof<Env> |> Array.map _.Name |> Array.filter ((<>) "Registry") |> List.ofArray)
        @ (Microsoft.FSharp.Reflection.FSharpType.GetRecordFields typeof<TraitRegistry> |> Array.map _.Name |> Array.filter ((<>) "UnitTable") |> List.ofArray)
        @ (Microsoft.FSharp.Reflection.FSharpType.GetRecordFields typeof<UnitTable.Table> |> Array.map _.Name |> List.ofArray)

    List.zip names fields
    |> List.choose (fun (name, field) ->
        match field a b with
        | None -> None
        | Some None -> Some name
        // The same entries with values that are equal but not the same
        // object hold where `a` holds them, and give `a` back.
        | Some(Some change) when change.Holds a && change.Holds b -> None
        | Some _ -> Some name)
