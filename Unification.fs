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

module Bjolang.Unification

open Bjolang.TypedAST

// --- UNIFICATION ENGINE ---
let nextMetaId = Compilation.Per((fun () -> 0))

/// How many generalizing bindings are currently open.
///
/// Zero is the top level. `enterLevel` raises it before the right-hand side of a binding that
/// is to be generalized is inferred, so that every cell created there is born with a
/// level that is higher than the environment's.
let private currentLevel = Compilation.Per((fun () -> 0))

let freshMeta () = 
    let id = nextMetaId.Value
    nextMetaId.Value <- nextMetaId.Value + 1
    TMeta { Id = id; Value = None; Level = currentLevel.Value }

/// The level right now. Read by `generalizeWith` and by `demote`.
let level () : int = currentLevel.Value

let enterLevel () : unit = currentLevel.Value <- currentLevel.Value + 1
let exitLevel () : unit = currentLevel.Value <- currentLevel.Value - 1

/// Runs `f` one level in, and finds its way back even if `f` throws.
///
/// A type error aborts the entire compilation, but a REPL session and a
/// dependency compilation continue in the same process — and a level left
/// elevated causes the next declaration to generalize too little.
let atLevel (f: unit -> 'a) : 'a =
    enterLevel ()

    try
        f ()
    finally
        exitLevel ()

/// A cell that belongs one level in.
///
/// For a signature prepared *outside* the declaration that is to
/// generalize it. An `impl` method's own type variables — `fold`'s `%acc` —
/// are instantiated before `checkDecl` goes in one level, and a cell born out here
/// sits at generalization's own level and is never quantified: the method
/// would then drop a type parameter that the interface demands of it.
let freshMetaInner () : HMType = atLevel freshMeta

/// Result types of named lets in which every exit calls the loop again, with
/// the loop's name and range. Recorded by `inferLetRec`. Nothing gives such a
/// result a type, so an error about an unresolved meta uses this to name the
/// loop instead.
let private loopsWithoutExit = Compilation.PerList<MetaVar * Name * Lexer.Range>()

let recordLoopWithoutExit (result: MetaVar) (name: Name) (r: Lexer.Range) : unit =
    loopsWithoutExit.Add(result, name, r)

/// The name and range of the loop with no exit whose result is `t`, when `t`
/// is still an unresolved meta.
let loopWithoutExitFor (t: HMType) : (Name * Lexer.Range) option =
    let rec chase t =
        match t with
        | TMeta { Value = Some inner } -> chase inner
        | t -> t

    match chase t with
    | TMeta m ->
        loopsWithoutExit
        |> Seq.tryFind (fun (result, _, _) ->
            match chase (TMeta result) with
            | TMeta r -> r.Id = m.Id
            | _ -> false)
        |> Option.map (fun (_, name, r) -> name, r)
    | _ -> None

let private nextEffectId = Compilation.Per((fun () -> 0))

/// A fresh, unsolved effect: what an `EPoly` becomes at a use site.
///
/// A counter of its own rather than sharing the type one, because the two are
/// never compared with each other — an effect cell and a metavariable are
/// different kinds of unknown, and one counter would only make each of them
/// depend on how many of the other happened to be made first.
let freshEffect () : Effect =
    let id = nextEffectId.Value
    nextEffectId.Value <- nextEffectId.Value + 1
    EMeta { EId = id; EValue = None }

/// The counter, and a way to put it back.
///
/// A metavariable's id has to be unique within one inference run and means
/// nothing outside it — `heldMetaIds` compares ids belonging to the same run —
/// so this is per compilation. It is bracketed rather than left alone because
/// an id is reachable from a diagnostic, and a number that depends on what was
/// compiled first is a message that changes for no reason the reader can see.
let snapshotMetaCounter () : int = nextMetaId.Value

/// The effect counter. Not put back on its own: `restoreMetaCounter` sets
/// both. What reads it is a check that nothing made an effect cell.
let snapshotEffectCounter () : int = nextEffectId.Value

/// Both counters, since an effect cell's id is per-run in exactly the same way.
let restoreMetaCounter (n: int) : unit =
    nextMetaId.Value <- n
    nextEffectId.Value <- n

/// The level counter, bracketed on its own.
///
/// A dependency built in the same process does so in the middle of the outer
/// compilation. The sub-compilation starts at zero and the outer one must find
/// its way back to its own level.
let snapshotLevel () : int = currentLevel.Value

let restoreLevel (n: int) : unit = currentLevel.Value <- n

/// A binding, or the reason there is none.
///
/// A record is constructed by its type name, which is no binding, so an
/// `#:opaque` record's key used as a value arrives here like any typo. Saying
/// which type it is makes the difference between "this name does not exist"
/// Looks up `name` in `env`, checking local bindings before module-level bindings.
let tryFindBinding (name: Name) (env: Env) : Binding option =
    if not env.LocalBindings.IsEmpty then
        match Map.tryFind name env.LocalBindings with
        | Some bOpt -> bOpt
        | None -> NameMap.tryFind name env.Bindings
    else
        NameMap.tryFind name env.Bindings

/// Returns true if `name` is bound in `env` (locally or at module level).
let containsBinding (name: Name) (env: Env) : bool =
    if not env.LocalBindings.IsEmpty then
        match Map.tryFind name env.LocalBindings with
        | Some bOpt -> bOpt.IsSome
        | None -> NameMap.containsKey name env.Bindings
    else
        NameMap.containsKey name env.Bindings

/// and "this name is not yours to write".
let lookup (env: Env) (name: Name) : Binding =
    match tryFindBinding name env with
    | Some scheme -> scheme
    | None ->
        // The name as it was written. A key carries its namespace, and that is nothing
        // a reader has written or can correct.
        let shown = Naming.emittedTypeName (Name.text name)

        if Map.containsKey name env.Registry.OpaqueTypes then
            failwithf $"Unbound variable: %s{shown}. %s{opaqueTypeNote env.Registry name}"
        else
            let note =
                match hiddenSpellingNote env.Registry.ImportAliases name with
                | "" -> Diagnostics.withheldNote env.CurrentModule (Name.text name)
                | spelled -> spelled

            match note with
            | "" -> failwithf $"Unbound variable: %s{shown}"
            | note -> failwithf $"Unbound variable: %s{shown}%s{note}."

/// Introduce `name`, shadowing whatever it named before.
///
/// The `FunMetas` removal is the shadowing half. `FunMeta` records the *shape*
/// of a call — how many mandatory parameters, which keywords, whether there is
/// a rest parameter — and `infer` looks it up by name alone, so an entry left
/// behind belongs to a function the name no longer refers to. Binding `list`
/// or a parameter named `path-combine` locally then made the call site try to
/// spread arguments into an array the local binding has no parameter for, and
/// fail with `Cannot unify Int32 with Array<Int32>` — an error naming a type
/// the program never mentions.
///
/// Callers that introduce a binding which *is* variadic add its `FunMeta` back
/// immediately after calling this; `DDefun` and `DDef` both do.
let addBinding (name: Name) (binding: Binding) (env: Env) : Env =
    { env with
        Bindings = NameMap.add name binding env.Bindings
        FunMetas = if env.FunMetas.IsEmpty then env.FunMetas else NameMap.remove name env.FunMetas
        // Whatever this name meant, it now means this. A trait method is bound
        // like anything else, so binding over one is what shadowing it *is*,
        // and the call site has to stop dispatching on the trait.
        TraitMethodNames =
            if env.TraitMethodNames.IsEmpty || not (Set.contains name env.TraitMethodNames) then
                env.TraitMethodNames
            else
                Set.remove name env.TraitMethodNames
        DeprecatedNames =
            if env.DeprecatedNames.IsEmpty || not (Map.containsKey name env.DeprecatedNames) then
                env.DeprecatedNames
            else
                Map.remove name env.DeprecatedNames
        // And the same for a `with-return` escape, for the same reason. This is
        // the whole of what makes `ret` "bound in the ordinary value namespace"
        // true rather than merely claimed: shadowing it needs no rule of its
        // own, because binding a name already means this.
        Escapes =
            if env.Escapes.IsEmpty || not (Map.containsKey name env.Escapes) then
                env.Escapes
            else
                Map.remove name env.Escapes }

/// Introduces a local binding in `env.LocalBindings`, leaving the large module-level
/// `env.Bindings` map untouched.
let addLocalBinding (name: Name) (binding: Binding) (env: Env) : Env =
    { env with
        LocalBindings = Map.add name (Some binding) env.LocalBindings
        FunMetas = if env.FunMetas.IsEmpty then env.FunMetas else NameMap.remove name env.FunMetas
        TraitMethodNames =
            if env.TraitMethodNames.IsEmpty || not (Set.contains name env.TraitMethodNames) then
                env.TraitMethodNames
            else
                Set.remove name env.TraitMethodNames
        DeprecatedNames =
            if env.DeprecatedNames.IsEmpty || not (Map.containsKey name env.DeprecatedNames) then
                env.DeprecatedNames
            else
                Map.remove name env.DeprecatedNames
        Escapes =
            if env.Escapes.IsEmpty || not (Map.containsKey name env.Escapes) then
                env.Escapes
            else
                Map.remove name env.Escapes }

/// Hides `name` in local scope without modifying `env.Bindings`.
let removeLocalBinding (name: Name) (env: Env) : Env =
    if NameMap.containsKey name env.Bindings then
        { env with LocalBindings = Map.add name None env.LocalBindings }
    elif Map.containsKey name env.LocalBindings then
        { env with LocalBindings = Map.remove name env.LocalBindings }
    else
        env

/// What to add to "no implementation of trait" for a trait spelled with a `!`,
/// the in-place twin of a persistent one (`Addable!` of `Addable`, `Settable!`
/// of `Settable`), when the type implements the persistent one: it is a
/// persistent type, and nothing in it can be written in place. Empty otherwise.
let persistentTwinHint (registry: TraitRegistry) (traitName: Name) (ctor: Name) (shown: string) : string =
    let traitName = Name.text traitName

    if traitName.EndsWith "!" then
        let twin = traitName.Substring(0, traitName.Length - 1)

        if hasImplAtHead registry (Name.ofString twin) ctor then
            $" '%s{shown}' is persistent, so it is not written in place: it implements '%s{twin}', whose methods answer a changed copy."
        else
            ""
    else
        ""

/// What an associated type is at an implementor that is not a variable.
type AssocResolution =
    | Resolved of HMType
    /// More than one implementation fits the implementor until what a
    /// metavariable in it is says which.
    | Undecided
    | NoImplementation

/// `t` with each solved metavariable replaced by its solution, and each
/// associated type whose implementor is known resolved.
///
/// - Returns `t` itself, and each part of it, where nothing in it changed. A
///   type is pruned many times, and copying the unchanged ones was 12% of
///   what a compile allocated.
/// - Shortens each chain of solved metavariables to its end (path
///   compression), and writes a metavariable only when its solution changes.
let rec prune (registry: TraitRegistry) (t: HMType) : HMType =
    match t with
    | TMeta m ->
        match m.Value with
        | Some innerT ->
            let pruned = prune registry innerT

            if not (obj.ReferenceEquals(pruned, innerT)) then
                m.Value <- Some pruned

            pruned
        | None -> t
    | TCon(name, args) ->
        let args' = pruneList registry args
        if obj.ReferenceEquals(args', args) then t else TCon(name, args')
    | TFun(args, ret, eff) ->
        let args' = pruneList registry args
        let ret' = prune registry ret

        if obj.ReferenceEquals(args', args) && obj.ReferenceEquals(ret', ret) then
            t
        else
            TFun(args', ret', eff)
    | TTuple args ->
        let args' = pruneList registry args
        if obj.ReferenceEquals(args', args) then t else TTuple args'
    | TAssoc(traitName, assocName, implementor) ->
        let prunedImpl = prune registry implementor

        match prunedImpl with
        // If the implementor is concrete, attempt resolution
        | TCon _
        | TTuple _
        | TFun _ ->
            match associatedTypeAt registry traitName assocName prunedImpl with
            | Resolved resolved -> prune registry resolved
            // Waits, as one at a metavariable does (`projectionWaits`).
            | Undecided -> TAssoc(traitName, assocName, prunedImpl)
            | NoImplementation ->
                let shown = DotNetInterop.showType prunedImpl

                let hint =
                    match prunedImpl with
                    | TCon(ctor, _) ->
                        match persistentTwinHint registry traitName ctor shown with
                        | "" -> ""
                        | sentence -> "." + sentence
                    | _ -> ""

                failwithf $"Missing implementation of %s{Name.text traitName} for %s{shown}%s{hint}"
        // Still generic. A member-level `(where ...)` may have pinned it: the
        // given equalities in force while a constrained member's body is
        // checked (see `TraitRegistry.PinnedAssocs`). Matched by rigid name
        // or by metavariable identity, never structurally — a structural
        // match would equate projections the pin never spoke for.
        | _ ->
            let pinned =
                registry.PinnedAssocs
                |> List.tryPick (fun (tn, an, impl, rhs) ->
                    if tn = traitName && an = assocName then
                        match prune registry impl, prunedImpl with
                        | TVar a, TVar b when a = b -> Some rhs
                        | TMeta a, TMeta b when System.Object.ReferenceEquals(a, b) -> Some rhs
                        | _ -> None
                    else
                        None)

            match pinned with
            | Some rhs -> prune registry rhs
            | None -> TAssoc(traitName, assocName, prunedImpl)
    // A unit solved to 1 leaves the carrier.
    | TNum(carrier, unit) -> tnum (prune registry carrier) unit
    | _ -> t

/// Resolves metavariable chains, associated-type projections, and solved units
/// at the outer constructor without recursively traversing compound arguments.
and pruneHead (registry: TraitRegistry) (t: HMType) : HMType =
    match t with
    | TMeta m ->
        match m.Value with
        | Some innerT ->
            let pruned = pruneHead registry innerT

            if not (obj.ReferenceEquals(pruned, innerT)) then
                m.Value <- Some pruned

            pruned
        | None -> t
    | TAssoc(traitName, assocName, implementor) ->
        let prunedImpl = prune registry implementor

        match prunedImpl with
        | TCon _
        | TTuple _
        | TFun _ ->
            match associatedTypeAt registry traitName assocName prunedImpl with
            | Resolved resolved -> pruneHead registry resolved
            | Undecided -> TAssoc(traitName, assocName, prunedImpl)
            | NoImplementation ->
                let shown = DotNetInterop.showType prunedImpl

                let hint =
                    match prunedImpl with
                    | TCon(ctor, _) ->
                        match persistentTwinHint registry traitName ctor shown with
                        | "" -> ""
                        | sentence -> "." + sentence
                    | _ -> ""

                failwithf $"Missing implementation of %s{Name.text traitName} for %s{shown}%s{hint}"
        | _ ->
            let pinned =
                registry.PinnedAssocs
                |> List.tryPick (fun (tn, an, impl, rhs) ->
                    if tn = traitName && an = assocName then
                        match pruneHead registry impl, prunedImpl with
                        | TVar a, TVar b when a = b -> Some rhs
                        | TMeta a, TMeta b when System.Object.ReferenceEquals(a, b) -> Some rhs
                        | _ -> None
                    else
                        None)

            match pinned with
            | Some rhs -> pruneHead registry rhs
            | None -> TAssoc(traitName, assocName, prunedImpl)
    | TNum(carrier, unit) -> tnum (pruneHead registry carrier) unit
    | _ -> t

/// The implementations of `traitName` at the head `ctor` that a type with the
/// arguments `args` could be an instance of, each with the substitution that
/// carries the impl's own type variables to those arguments. The blanket is
/// not one of them.
///
/// The impl's prefix is matched against the arguments, not only read for its
/// variables: `(impl (Describe (List int)))` is found by its head, `List`, and
/// must not be selected for `(List string)`, nor `(Pair %a %a)` for
/// `(Pair int string)`. A metavariable in the arguments matches anything,
/// since nothing decides it yet, except that one `literalTakes` refuses: a
/// number literal matches only a number type, `(List string)` never being the
/// type of `(list 1 2)`, and a real literal only a type that has fractions.
/// `List.map (prune registry)`, returning `types` itself when no element
/// changed. Not tail recursive: a type's arguments are few.
and private pruneList (registry: TraitRegistry) (types: HMType list) : HMType list =
    match types with
    | [] -> types
    | head :: tail ->
        let head' = prune registry head
        let tail' = pruneList registry tail

        if obj.ReferenceEquals(head', head) && obj.ReferenceEquals(tail', tail) then
            types
        else
            head' :: tail'

and implsMatching
    (registry: TraitRegistry)
    (traitName: Name)
    (ctor: Name)
    (args: HMType list)
    (literalTakes: HMType -> HMType -> bool)
    : (ImplTarget * Map<Name, HMType>) list =
    let rec matchInto (subst: Map<Name, HMType> option) (pattern: HMType) (actual: HMType) =
        match subst with
        | None -> None
        | Some s ->
            match pattern, prune registry actual with
            | TVar v, a ->
                match Map.tryFind v s with
                | None -> Some(Map.add v a s)
                | Some earlier -> if sameType earlier a then subst else None
            | p, (TMeta _ as open') ->
                if literalTakes open' p then subst else None
            | p, TNum(carrier, _) -> matchInto subst p carrier
            | TCon(p, ps), TCon(a, as') when p = a && ps.Length = as'.Length -> List.fold2 matchInto subst ps as'
            | TTuple ps, TTuple as' when ps.Length = as'.Length -> List.fold2 matchInto subst ps as'
            | TFun(ps, pr, _), TFun(as', ar, _) when ps.Length = as'.Length ->
                matchInto (List.fold2 matchInto subst ps as') pr ar
            | _ -> None

    and sameType (a: HMType) (b: HMType) =
        match prune registry a, prune registry b with
        | TMeta _, _
        | _, TMeta _ -> true
        | TVar x, TVar y -> x = y
        | TCon(x, xs), TCon(y, ys) -> x = y && xs.Length = ys.Length && List.forall2 sameType xs ys
        | TTuple xs, TTuple ys -> xs.Length = ys.Length && List.forall2 sameType xs ys
        | TFun(xs, x, _), TFun(ys, y, _) -> xs.Length = ys.Length && List.forall2 sameType xs ys && sameType x y
        | TNum(x, u), TNum(y, v) -> sameType x y && Units.prune u = Units.prune v
        | x, y -> x = y

    implsAtHead registry traitName ctor
    |> List.choose (fun target ->
        let bound = args |> List.truncate target.FixedPrefix.Length

        List.fold2 matchInto (Some Map.empty) (target.FixedPrefix |> List.truncate bound.Length) bound
        |> Option.map (fun subst -> target, subst))

/// The implementations `traitName` may select at `t`, each with the
/// substitution that carries the impl's own type variables to `t`'s arguments.
///
/// The two levels resolution uses, in the same order: an exact head, then the
/// trait's blanket. A blanket's target is the bare implementor, so the
/// substitution binds its one variable to the whole type. The blanket is the
/// answer only for a head with no implementation of its own: one written at
/// other arguments does not let it through. A function type's head is
/// `Procedure`, and no blanket reaches it.
///
/// Implementations may not overlap, so at a type that is known at most one
/// of them fits it. More than one fit only where a metavariable leaves the
/// type open. `literalTakes` is as for `implsMatching`.
and implsFor
    (registry: TraitRegistry)
    (traitName: Name)
    (t: HMType)
    (literalTakes: HMType -> HMType -> bool)
    : (ImplTarget * Map<Name, HMType>) list =
    match implHeadOf (prune registry t) with
    | Some(ctor, args) when hasImplAtHead registry traitName ctor ->
        implsMatching registry traitName ctor args literalTakes
    | Some(ctor, _) when Name.text ctor = ProcedureCtor -> []
    | Some(ctor, args) ->
        match Map.tryFind traitName registry.BlanketImpls with
        | Some({ FixedPrefix = [ TVar v ] } as blanket) -> [ blanket, Map.ofList [ v, implTargetType ctor args ] ]
        | _ -> []
    | None -> []

/// The associated type `assocName` of `traitName` at `implementor`, read off
/// the implementation that applies there, as `implFor` selects it.
and associatedTypeAt (registry: TraitRegistry) (traitName: Name) (assocName: Name) (implementor: HMType) : AssocResolution =
    match implsFor registry traitName implementor (fun _ _ -> true) with
    | [] -> NoImplementation
    | [ target, subst ] ->
        match ChampMap.tryFind (RegistryKey.impl traitName target.Key) registry.Implementations with
        | Some(_, assocs) ->
            match Map.tryFind assocName assocs with
            | Some t -> Resolved(substTypeVars subst t)
            | None -> NoImplementation
        | None -> NoImplementation
    | _ -> Undecided

/// The implementation `traitName` selects at `t`, with the substitution that
/// carries the impl's own type variables to `t`'s arguments (see `implsFor`).
/// Two fit only where a metavariable leaves the type open, and choosing
/// either would be a guess; that is refused.
let implFor (registry: TraitRegistry) (traitName: Name) (t: HMType) : (ImplTarget * Map<Name, HMType>) option =
    match implsFor registry traitName t (fun _ _ -> true) with
    | [] -> None
    | [ found ] -> Some found
    | several ->
        let written =
            several
            |> List.map (fun (target, _) ->
                match ChampMap.tryFind (RegistryKey.impl traitName target.Key) registry.Implementations with
                | Some(written, _) -> "'" + DotNetInterop.showType written + "'"
                | None -> "'" + target.Key + "'")
            |> String.concat " and "

        failwithf
            $"Type Error: which implementation of '%s{Name.text traitName}' '%s{DotNetInterop.showType (prune registry t)}' uses is not decided: %s{written} both fit it. Say what the type is with an annotation."

/// The number type `t` is at run time, if `t` is a newtype that implements
/// `Num`. A number literal may then stand for a value of it, as it may for
/// the number type it wraps.
let numericNewtype (registry: TraitRegistry) (t: HMType) : HMType option =
    match prune registry t with
    | TCon(name, _) as newtype when Map.containsKey name registry.Newtypes ->
        match implFor registry (Name.ofString "Num") newtype with
        | Some({ Via = Some _ }, _) -> Some(eraseNewtypesIn registry.Newtypes newtype)
        | _ -> None
    | _ -> None

/// Whether two implementation targets have an instance in common: whether
/// some type is an instance of both `a` and `b`. Each side's type variables
/// are its own, so `(Pair %a int)` and `(Pair string %a)` overlap at
/// `(Pair string int)`. Answers that common instance, or `None`.
let patternsOverlap (a: HMType) (b: HMType) : HMType option =
    let rec rename (side: string) (t: HMType) =
        match t with
        | TVar v -> TVar(Name.ofString(side + Name.text v))
        | TCon(n, xs) -> TCon(n, List.map (rename side) xs)
        | TTuple xs -> TTuple(List.map (rename side) xs)
        | TFun(xs, r, e) -> TFun(List.map (rename side) xs, rename side r, e)
        | TMeta { Value = Some inner } -> rename side inner
        | other -> other

    let rec resolve (s: Map<Name, HMType>) (t: HMType) =
        match t with
        | TVar v ->
            match Map.tryFind v s with
            | Some bound -> resolve s bound
            | None -> t
        | TCon(n, xs) -> TCon(n, List.map (resolve s) xs)
        | TTuple xs -> TTuple(List.map (resolve s) xs)
        | TFun(xs, r, e) -> TFun(List.map (resolve s) xs, resolve s r, e)
        | TNum(c, u) -> TNum(resolve s c, u)
        | other -> other

    let rec occurs (v: Name) (t: HMType) =
        match t with
        | TVar w -> v = w
        | TCon(_, xs)
        | TTuple xs -> List.exists (occurs v) xs
        | TFun(xs, r, _) -> List.exists (occurs v) xs || occurs v r
        | _ -> false

    let rec unifyInto (s: Map<Name, HMType> option) (x: HMType) (y: HMType) =
        match s with
        | None -> None
        | Some subst ->
            match resolve subst x, resolve subst y with
            | TVar v, TVar w when v = w -> s
            | TVar v, t
            | t, TVar v -> if occurs v t then None else Some(Map.add v t subst)
            | TCon(n, xs), TCon(m, ys) when n = m && xs.Length = ys.Length -> List.fold2 unifyInto s xs ys
            | TTuple xs, TTuple ys when xs.Length = ys.Length -> List.fold2 unifyInto s xs ys
            | TFun(xs, r, _), TFun(ys, q, _) when xs.Length = ys.Length -> unifyInto (List.fold2 unifyInto s xs ys) r q
            | TNum(c, u), TNum(d, v) when Units.prune u = Units.prune v -> unifyInto s c d
            | p, q -> if p = q then s else None

    let a, b = rename "l" a, rename "r" b
    unifyInto (Some Map.empty) a b |> Option.map (fun s -> resolve s a)

/// What a use of `traitName` at `t` still needs from the enclosing function.
///
/// A ground type answers nothing: the whole dictionary can be built where the
/// type is known. A type variable answers itself. Everything between is a
/// conditional impl, whose `(where ...)` is discharged one level down — so
/// `(->str (List %a))` needs whatever `(->str %a)` needs, which is a dictionary
/// parameter for `'a`.
///
/// The recursion terminates because a constraint's target is one of the impl's
/// own target variables, so the type it is asked at is always a proper subterm
/// of `t`.
///
/// One function, used by `Inference` to decide which constraints a generic
/// function carries and by `Lowering` to build the dictionaries that discharge
/// them. Were the two to disagree, a function would take a dictionary nobody
/// passes, or be passed one it does not declare.
let rec leafConstraints (registry: TraitRegistry) (traitName: Name) (t: HMType) : (Name * Name) list =
    match prune registry t with
    | TVar v -> [ traitName, v ]
    | TCon _ as ground ->
        match implFor registry traitName ground with
        | Some(target, subst) ->
            target.Constraints
            |> List.collect (fun c -> leafConstraints registry c.TraitName (substTypeVars subst c.TargetType))
        | None -> []
    | _ -> []

/// `env` with the pins of `constraints`, a function's own where clause, in
/// force as given equalities: what its body was checked under. A pass after
/// checking that infers or prunes in the body again needs them as well.
let withPinsOf (constraints: TraitConstraint list) (env: Env) : Env =
    let pins =
        constraints
        |> List.collect (fun c -> c.Pins |> List.map (fun (a, t) -> c.TraitName, a, c.TargetType, t))

    if pins.IsEmpty then
        env
    else
        { env with
            Registry = { env.Registry with PinnedAssocs = pins @ env.Registry.PinnedAssocs } }

/// `registry` with no given pin equalities in force.
let withoutPins (registry: TraitRegistry) : TraitRegistry =
    if registry.PinnedAssocs.IsEmpty then
        registry
    else
        { registry with PinnedAssocs = [] }

/// Returns true if `t` contains any `TNum` node.
let rec private containsTNum (t: HMType) : bool =
    match t with
    | TNum _ -> true
    | TFun(args, ret, _) -> List.exists containsTNum args || containsTNum ret
    | TCon(_, args)
    | TTuple args -> List.exists containsTNum args
    | TAssoc(_, _, impl) -> containsTNum impl
    | TMeta m ->
        match m.Value with
        | Some inner -> containsTNum inner
        | None -> false
    | _ -> false

/// Maps `f` over `xs`, returning `xs` unchanged if every element is reference-equal.
let rec private mapListCoW (f: 'a -> 'a) (xs: 'a list) : 'a list =
    match xs with
    | [] -> []
    | h :: t ->
        let h' = f h
        let t' = mapListCoW f t
        if obj.ReferenceEquals(h', h) && obj.ReferenceEquals(t', t) then xs else h' :: t'

let instantiate
    (registry: TraitRegistry)
    (Scheme(boundVars, constraints, t))
    : HMType * HMType list * TraitConstraint list =
    // The pins of the body being checked do not reach into a scheme. They
    // are matched by the name of a rigid variable, and a scheme's variables
    // are its own: `Iterable`'s methods are written over its `%s`, and a
    // function's pin on its own `%s` would otherwise rewrite them.
    let registry = withoutPins registry

    // Deduplicate bound variables while preserving declaration order.
    let boundNames, boundMetas =
        match boundVars with
        | [] -> [||], [||]
        | [ v ] -> [| v |], [| freshMeta () |]
        | _ ->
            let names = ResizeArray<Name>(4)
            let metas = ResizeArray<HMType>(4)

            for v in boundVars do
                let mutable seen = false

                for i = 0 to names.Count - 1 do
                    if names[i] = v then
                        seen <- true

                if not seen then
                    names.Add v
                    metas.Add(freshMeta ())

            names.ToArray(), metas.ToArray()

    // Positionally aligned with the scheme's own variable list, which is what a
    // caller needs to answer "what was `'c` instantiated to here?" — the
    // dictionary a trait constraint requires is chosen by that answer.
    // A bound variable that stands for a unit becomes a fresh unit cell and is
    // omitted from `boundFreshTypes`.
    let unitSubstByText, boundFreshTypes =
        if boundNames.Length = 0 then
            Map.empty, []
        elif not (containsTNum t) then
            Map.empty, Array.toList boundMetas
        else
            let unitVars = unitVarsOf t

            if unitVars.IsEmpty then
                Map.empty, Array.toList boundMetas
            else
                let mutable byText = Map.empty
                let freshTypes = ResizeArray<HMType>(boundNames.Length)

                for i = 0 to boundNames.Length - 1 do
                    let v = boundNames[i]

                    if List.contains v unitVars then
                        byText <- Map.add (Name.text v) (Units.ofAtom (Units.UMeta(Units.freshCell currentLevel.Value))) byText
                    else
                        freshTypes.Add boundMetas[i]

                byText, Seq.toList freshTypes

    /// The one cell every `EPoly` in this signature becomes, made on demand.
    ///
    /// **One**, shared by every occurrence — which is the whole of what makes
    /// `-?->` cheap. A signature therefore has exactly two instantiations
    /// however many function parameters it has, so a use either wants all of
    /// them suspending or none, there is no 2^k of emitted copies, and the
    /// mixed case is written by declaring the ones that should stay ordinary
    /// with a plain `->`.
    ///
    /// Lazy so that the overwhelming majority of signatures, which contain no
    /// `EPoly` at all, allocate nothing.
    let mutable polyCell : Effect option = None

    let effectFor (eff: Effect) =
        match eff with
        | EPoly ->
            match polyCell with
            | Some cell -> cell
            | None ->
                let cell = freshEffect ()
                polyCell <- Some cell
                cell
        | other -> other

    let rec walk node =
        let pruned = pruneHead registry node

        match pruned with
        | TVar name ->
            let mutable found = Unchecked.defaultof<HMType>
            let mutable i = 0

            while i < boundNames.Length && obj.ReferenceEquals(found, null) do
                if boundNames[i] = name then
                    found <- boundMetas[i]
                i <- i + 1

            if obj.ReferenceEquals(found, null) then node else found
        | TFun(args, ret, eff) ->
            let args' = mapListCoW walk args
            let ret' = walk ret
            let eff' = effectFor eff

            if obj.ReferenceEquals(args', args) && obj.ReferenceEquals(ret', ret) && obj.ReferenceEquals(eff', eff) then
                pruned
            else
                TFun(args', ret', eff')
        | TCon(name, args) ->
            if args.IsEmpty then
                pruned
            else
                let args' = mapListCoW walk args
                if obj.ReferenceEquals(args', args) then pruned else TCon(name, args')
        | TTuple args ->
            let args' = mapListCoW walk args
            if obj.ReferenceEquals(args', args) then pruned else TTuple args'
        | TAssoc(tName, aName, impl) ->
            let impl' = walk impl
            if obj.ReferenceEquals(impl', impl) then pruned else TAssoc(tName, aName, impl')
        | TNum(carrier, unit) ->
            let carrier' = walk carrier
            let unit' = if unitSubstByText.IsEmpty then unit else Units.substVars unitSubstByText unit

            if obj.ReferenceEquals(carrier', carrier) && obj.ReferenceEquals(unit', unit) then
                pruned
            else
                tnum carrier' unit'
        | _ -> node

    let instantiatedType = walk t

    let instantiatedConstraints =
        if constraints.IsEmpty then
            []
        else
            constraints
            |> List.map (fun c ->
                { c with
                    TargetType = walk c.TargetType
                    // A member constraint's pins instantiate under the same
                    // substitution as the type they constrain, or the equation
                    // they carry would relate variables of two different calls.
                    Pins =
                        if c.Pins.IsEmpty then
                            c.Pins
                        else
                            c.Pins |> List.map (fun (name, t) -> name, walk t) })

    instantiatedType, boundFreshTypes, instantiatedConstraints

/// The occurs check and level lowering in the same traversal.
///
/// They want to see exactly the same nodes, and `bindMeta` is the hottest path through
/// unification — two traversals over the same type would be one too many.
///
/// The lowering is what keeps the levels true: after `m.Value <- Some t` every
/// cell in `t` is reachable wherever `m` is reachable, so none of them can any longer
/// claim to be more nested than `m`. Without this, a binding at an outer
/// level could generalize a cell that an inner binding shares with it.
///
/// No short-circuiting: `List.exists` would have skipped the rest of the arguments as
/// soon as a match was found, and those cells would have been left at the wrong level.
let rec private occursAndLower (registry: TraitRegistry) (m: MetaVar) (t: HMType) : bool =
    let rec anyIn (found: bool) (ts: HMType list) =
        match ts with
        | [] -> found
        | node :: rest ->
            let hit = occursAndLower registry m node
            anyIn (found || hit) rest

    match pruneHead registry t with
    | TMeta m2 ->
        if m2.Level > m.Level then
            m2.Level <- m.Level

        m.Id = m2.Id
    | TCon(_, args) -> anyIn false args
    | TFun(args, ret, _) ->
        let hitRet = occursAndLower registry m ret
        anyIn hitRet args
    | TTuple args -> anyIn false args
    | TAssoc(_, _, impl) -> occursAndLower registry m impl
    | TNum(carrier, unit) ->
        for (cell, _) in Units.metas (Units.prune unit) do
            if cell.ULevel > m.Level then
                cell.ULevel <- m.Level

        occursAndLower registry m carrier
    | TVar _ -> false

/// The expression that inference is in, for the location of a deferred
/// equation that fails later, and of a recorded binding. `InferExpr.infer`
/// sets it.
let inferenceSite = Compilation.Per<Lexer.Range option>((fun () -> None))

/// The binding of a metavariable, as `recordBinding` keeps it.
type BindingRecord =
    { /// The expression whose check bound it, if known.
      Site: Lexer.Range option
      /// The order of the binding among the recorded ones.
      Order: int
      /// The type it was bound to. `prune` shortens chains of metavariables
      /// in place, so this keeps the chain that `decidedAt` follows.
      Target: HMType }

/// Whether bindings are recorded. Set by `recordBindings`.
let private recordingBindings = Compilation.Per((fun () -> false))

/// The recorded bindings, by metavariable id.
let private recordedBindings = Compilation.PerDictionary<int, BindingRecord>()

/// The loops without an exit and the bindings recorded so far. A module whose
/// check changes it left something in them: see `Inference.checkModulesKept`.
let recordedCount () : int = loopsWithoutExit.Count + recordedBindings.Count

/// Starts or stops recording where metavariables are bound, and drops what
/// was recorded.
///
/// - `CheckDecl.checkDefun` records while it checks a function without a
///   signature, and reads where each parameter's type was decided with
///   `decidedAt`.
/// - Other code pays one flag test per binding.
let recordBindings (on: bool) =
    recordingBindings.Value <- on
    recordedBindings.Clear()

/// Records that `m` was bound to `t` at `site`, while recording is on.
/// `bindMeta` calls it, and so does each place that sets a metavariable
/// without `bindMeta`, such as the defaulting of a numeric literal.
let recordBinding (m: MetaVar) (t: HMType) (site: Lexer.Range option) =
    if recordingBindings.Value then
        recordedBindings[m.Id] <-
            { Site = site
              Order = recordedBindings.Count
              Target = t }

/// Where a type was decided, as `decisionOf` returns it. A site is `None`
/// when it is not known.
type Decision =
    { /// The expression that decided the head of the type: `Vec` in
      /// `(Vec string)`.
      Head: Lexer.Range option
      /// For each argument of the head, the expression that decided the
      /// argument's own head: `string` in `(Vec string)`. A function's
      /// arguments are its parameters, then its result.
      Args: Lexer.Range option list }

/// Follows the recorded bindings from `t` through metavariables, to a type
/// that is not one. Returns that type and the latest binding on the way.
/// `None` when the way passes a metavariable that was bound without being
/// recorded: then the answer is not known.
let rec private followHead (t: HMType) (latest: BindingRecord option) : (HMType * BindingRecord option) option =
    match t with
    | TMeta m ->
        match recordedBindings.TryGetValue m.Id with
        | true, b ->
            let later =
                match latest with
                | Some l when l.Order > b.Order -> latest
                | _ -> Some b

            followHead b.Target later
        | _ ->
            match m.Value with
            // Open, or made a type variable by generalization.
            | None
            | Some(TVar _) -> Some(t, latest)
            | Some _ -> None
    | _ -> Some(t, latest)

/// Where the type `t` was decided, from the recorded bindings: for its head
/// and for each argument of the head, the site of the latest binding on the
/// way to it. That is the binding that gave the part its type.
///
/// - An argument that came with the head, or that is still open, has the
///   head's site.
let decisionOf (t: HMType) : Decision =
    match followHead t None with
    | None -> { Head = None; Args = [] }
    | Some(head, latest) ->
        let headSite = latest |> Option.bind (fun b -> b.Site)
        let headOrder = latest |> Option.map (fun b -> b.Order) |> Option.defaultValue -1

        let args =
            match head with
            | TCon(_, args)
            | TTuple args -> args
            | TFun(args, ret, _) -> args @ [ ret ]
            | _ -> []

        let argSite (a: HMType) =
            match followHead a None with
            | None -> None
            | Some(_, Some b) when b.Order > headOrder -> b.Site
            | Some _ -> headSite

        { Head = headSite
          Args = List.map argSite args }

let bindMeta (registry: TraitRegistry) (m: MetaVar) (t: HMType) =
    match t with
    | TMeta m2 when m.Id = m2.Id -> ()
    | _ ->
        if occursAndLower registry m t then
            failwith "Type error: Infinite type (occurs check failed)"
        else
            m.Value <- Some t
            recordBinding m t inferenceSite.Value

/// Does this type still hide an associated-type projection whose implementor is
/// unknown? `prune` resolves a projection as soon as one implementation
/// applies at the implementor, so what is left is a projection waiting on a
/// meta variable — something else in the same call has to pin it down first.
let rec awaitsImplementor (registry: TraitRegistry) (t: HMType) : bool =
    match prune registry t with
    | TAssoc(_, _, impl) ->
        match prune registry impl with
        // Several implementations fit until a metavariable inside is known.
        | TMeta _
        | TCon _
        | TTuple _
        | TFun _ -> true
        | _ -> false
    | TCon(_, args)
    | TTuple args -> List.exists (awaitsImplementor registry) args
    | TFun(args, ret, _) ->
        List.exists (awaitsImplementor registry) args
        || awaitsImplementor registry ret
    | _ -> false

/// Whether `t` is itself a projection that waits on a metavariable, perhaps
/// through other projections: `(assoc Refable index ?a)`, or
/// `(assoc Refable index (assoc Iterable elem ?s))`.
let rec private projectionWaits (registry: TraitRegistry) (t: HMType) : bool =
    match prune registry t with
    | TAssoc(_, _, impl) ->
        match prune registry impl with
        // A projection `prune` leaves at a type that is not a variable is one
        // that several implementations fit until a metavariable is known.
        | TMeta _
        | TCon _
        | TTuple _
        | TFun _
        // A number with a unit has its carrier's implementations.
        | TNum _ -> true
        | TAssoc _ as inner -> projectionWaits registry inner
        | _ -> false
    | _ -> false

/// Equations between a projection that waits on a metavariable and the type it
/// met, with where inference was when they met.
///
/// In `(fun (row) (ref row c))` the type of `row` is not known when the body is
/// checked, so `ref`'s index type is `(assoc Refable index ?a)`, and it meets
/// the `int` of `c`. Until something says what `?a` is, the equation can not
/// hold or fail, so unification records it and goes on. `Traits.solvePending`
/// checks it when the implementor is known. Until then, the metavariables it
/// waits on are not generalized (see `Traits.heldProjections`), so that the
/// use site can pin them.
let deferredProjections = Compilation.PerList<HMType * HMType * Lexer.Range option>()

/// Two arrows meet only at the same effect.
///
/// The type checker strictly prevents passing a bjoroutine (coroutine) into a
/// parameter that expects a regular function. We enforce this because they
/// compile to fundamentally different things in C#: a bjoroutine returns a
/// `ValueTask<T>`, whereas a regular function returns `T`. Letting one flow
/// into a position expecting the other is the higher-order restriction, and it
/// is what monomorphisation exists to lift — by emitting a second body, not by
/// making one body serve both.
///
/// A cell binds to whatever it meets, and there is no occurs check to do: an
/// effect cannot contain another effect, so the cycle a type unifier has to
/// guard against has no shape here.
let unifyEffect (e1: Effect) (e2: Effect) =
    match pruneEffect e1, pruneEffect e2 with
    | EMeta a, EMeta b when a.EId = b.EId -> ()
    // A cell binds to either colour now. Binding it to `EAsync` is what asks
    // for the suspending copy of the procedure it came from, and that copy
    // exists: `checkDeclGroup` generates one for every signature declaring a
    // `-?->`, and `EffectGraph.selectDoubles` reads this cell back to decide
    // which of the two a call site meant.
    //
    // This branch used to refuse, because emitting one ordinary body and then
    // handing it a `Func<..., ValueTask<R>>` is a Roslyn error in a file nobody
    // wrote. What made it safe to lift is that there are now two bodies rather
    // than one guess.
    | EMeta a, other -> a.EValue <- Some other
    | other, EMeta a -> a.EValue <- Some other
    | ESync, ESync
    | EAsync, EAsync -> ()
    | EEffVar a, EEffVar b when a = b -> ()
    // `EPoly` is a *quantified* variable and instantiation is what removes it,
    // so meeting one here means a signature was used without being
    // instantiated. `EEffVar` is never constructed at all.
    | EPoly, EPoly -> ()
    | EPoly, _
    | _, EPoly -> failwith "Internal error: an -?-> arrow reached unification without being instantiated"
    | EEffVar _, _
    | _, EEffVar _ -> failwith "Internal error: named effect variables have no solver"
    // The two directions are different mistakes with different answers, and one
    // message served both — so the commoner of the two, an ordinary function
    // handed to a suspending parameter, was reported as its own opposite.
    //
    // `e1` is the expectation and `e2` is what was supplied. That is not a
    // convention `unify`'s callers state anywhere, so it is asserted by the two
    // fixtures named below rather than by reading them.
    | ESync, EAsync ->
        failwith
            "Type error: a bjoroutine cannot be used where an ordinary function is expected. Its C# counterpart returns ValueTask<T> rather than T, so the two are different calling conventions.\n  If the parameter is yours to change, declaring it -?-> makes it accept either colour, and both copies are generated.\n  If it is not, the suspending work has to happen before the call rather than inside the callback."
    // Subeffecting, and the only direction of it there is: a procedure that
    // never suspends is usable wherever one that may is expected. Accepted
    // here; `Codegen` bridges the representation with `Colour.Lift`, since
    // `Func<A,B>` and `Func<A,ValueTask<B>>` are still different C# types. Only
    // for a value that can be wrapped: `unifyIn` rejects the pair inside
    // another type before it comes here (`refuseNestedLift`).
    //
    // Only *ground* colours reach this. A `-?->` arrives as a cell and binds in
    // the `EMeta` branches above, so nothing here can settle a colour that
    // something else was still entitled to decide — which is what keeps
    // subeffecting and effect defaulting out of each other's way.
    //
    // The asymmetry is the point, and it is why splitting this branch in two
    // was worth doing before lifting either half. `ESync, EAsync` above stays
    // an error because there is no un-awaiting: a caller that does not await
    // cannot run a suspended call to completion, and no wrapper can invent
    // that.
    | EAsync, ESync -> ()

/// Diagnostic hint appended when a raw value is unified against a trait box.
///
/// Packing is always explicit (values are never boxed automatically), so the
/// missing step is an explicit `(dyn Trait <expr>)` packing expression in user
/// code.
let dynPackHintFor (t: HMType) : string =
    match t with
    | TCon(name, _) when Naming.isDynType (Name.text name) ->
        let traitName = (Naming.dynTraitOf (Name.text name)).Value

        $"\n  A (dyn %s{traitName} ...) holds a value with its type hidden, and nothing is packed into one by itself: write (dyn %s{traitName} <expr>) to pack the value."
    | _ -> ""

/// Same hint check for a pair of types: returns a hint if exactly one of the
/// types is a dyn box. If both are dyn boxes, the mismatch is between boxes
/// rather than missing packing.
let dynPackHint (t1: HMType) (t2: HMType) : string =
    match dynPackHintFor t1, dynPackHintFor t2 with
    | "", hint
    | hint, "" -> hint
    | _ -> ""

/// Where a failed unification parted: the innermost pair that differed, the
/// steps that led down to it from the pair `unify` was given, and anything
/// worth saying about the innermost pair itself.
type private Mismatch =
    { Steps: string list
      Left: HMType
      Right: HMType
      /// How many arguments each side's function takes, when that is the
      /// difference. Data rather than a sentence, because which side is
      /// "first" is the formatter's to say.
      Arity: (int * int) option
      Note: string }

/// Raised inside unification and turned into words at its edge, by `unify` or
/// `unifyExpecting`. Not a diagnostic itself (`Diagnostics.isDiagnostic` takes
/// exactly `System.Exception`), so one that escaped would show as the bug it is.
type private MismatchException(m: Mismatch) =
    inherit System.Exception("Type error: these types do not match.")
    member _.Mismatch = m

let ordinal (n: int) =
    match n % 100, n % 10 with
    | (11 | 12 | 13), _ -> $"%d{n}th"
    | _, 1 -> $"%d{n}st"
    | _, 2 -> $"%d{n}nd"
    | _, 3 -> $"%d{n}rd"
    | _ -> $"%d{n}th"

/// One step down, in words: the way into the `i`th argument of `name`.
let private conStep (name: Name) (arity: int) (i: int) =
    let shown = Naming.showTypeName (Name.text name)

    match Name.text name, arity, i with
    | ("Map" | "OrderedMap" | "TransientMap" | "TransientOrderedMap"), 2, 0 -> $"in the %s{shown}'s keys"
    | ("Map" | "OrderedMap" | "TransientMap" | "TransientOrderedMap"), 2, 1 -> $"in the %s{shown}'s values"
    | "Result", 2, 0 -> "in the Result's error"
    | "Result", 2, 1 -> "in the Result's value"
    | _, 1, _ -> $"inside the %s{shown}"
    | _ -> $"in the %s{ordinal (i + 1)} type argument of %s{shown}"

/// The units of two number types, which differ only there if they differ.
let private unitsMeet (t1: HMType) (t2: HMType) (u1: Units.UnitTerm) (u2: Units.UnitTerm) =
    match Units.unify u1 u2 with
    | Ok() -> ()
    | Error m ->
        let show (u: Units.UnitTerm) =
            if Units.isOne u then "1" else Units.toStringWith UnitTable.nameOfKey (fun c -> "%?" + string c.UId) u

        raise (
            MismatchException
                { Steps = []
                  Left = t1
                  Right = t2
                  Arity = None
                  Note = $"\n  Their units differ: %s{show m.Left} and %s{show m.Right}." }
        )

/// Where a pair of types is, for the one rule that depends on it: an
/// ordinary function is accepted where a bjoroutine is expected only where
/// the value is wrapped (see `unifyEffect`).
type private Place =
    /// The two types themselves: a value, a field, a return value.
    | Top
    /// The arrow of a call, whose parameters are the arguments themselves.
    | CallArrow
    /// Inside another type: an element, a field of a type argument, a
    /// parameter or result of an arrow.
    | Nested

/// An ordinary function where a bjoroutine is expected, inside another type.
/// `Codegen` and `InferExpr.bridgeToSuspending` wrap a value that is itself
/// the function, also each element of a literal; a function inside a `Vec`,
/// an `Option` or another arrow is not a value that can be wrapped, and C#
/// rejects the delegate type.
let private refuseNestedLift (t1: HMType) (t2: HMType) =
    raise (
        MismatchException
            { Steps = []
              Left = t1
              Right = t2
              Arity = None
              Note =
                "\n  An ordinary function is accepted where a bjoroutine is expected only as the value itself: an argument, an element of a literal, a field or a return value. Inside another type it is not. Write it as a (bjoroutine (...) ...), or give the type an ordinary arrow ->." }
    )

let rec private unifyIn (registry: TraitRegistry) (place: Place) (t1: HMType) (t2: HMType) =
    let t1, t2 = pruneHead registry t1, pruneHead registry t2

    if obj.ReferenceEquals(t1, t2) then
        ()
    else
    let inner = Nested

    match t1, t2 with
    | TMeta m1, TMeta m2 when m1.Id = m2.Id -> ()
    | TVar a, TVar b when a = b -> ()
    | TCon(n1, []), TCon(n2, []) when n1 = n2 -> ()
    | TMeta m, _ -> bindMeta registry m t2
    | _, TMeta m -> bindMeta registry m t1
    // The interop void meets unit.
    //
    // The two are one idea seen from either side of the boundary: `void` is how
    // C# spells "no value", and `Unit` is the value Bjolang has to hand back
    // because C# generics cannot abstract over the absence of one. Keeping them
    // as separate constructors is what lets code generation know which of the
    // two it is looking at — a void expression is a statement and cannot be
    // returned or assigned, a `Unit` one is an ordinary value — while letting a
    // function declared `(-> ... void)` end in a `.Dispose` call.
    //
    // Nothing is bound here, so this is not a subtyping rule leaking into
    // inference: neither side is a variable, and the pair either matches or does
    // not. `Codegen` does the conversion it licenses: `emitTerminal` where the
    // expression is a statement or a function's result, `generateExpr` where
    // it is a value, and `elementTypeToString` where a type argument is void.
    | TCon((Name.Is TypeConstants.VoidName), []), TCon((Name.Is TypeConstants.UnitName), [])
    | TCon((Name.Is TypeConstants.UnitName), []), TCon((Name.Is TypeConstants.VoidName), []) -> ()
    // Arguments of a `dyn` type constructor are its pinned associated types.
    // Unifying two `dyn` types compares their associated types positionally.
    // Decorates any unification error with the specific associated type keyword
    // (`#:<name>`) so the error message clearly identifies which parameter failed.
    | TCon(name1, args1), TCon(name2, args2) when
        name1 = name2 && args1.Length = args2.Length && Naming.isDynType (Name.text name1)
        ->
        let mutable i = 0
        let mutable xs = args1
        let mutable ys = args2

        while not xs.IsEmpty do
            try
                unifyIn registry inner xs.Head ys.Head
            with :? MismatchException as e ->
                let assocName = Naming.dynAssocNamesOf (Name.text name1) |> List.item i
                let m = e.Mismatch

                raise (
                    MismatchException
                        { m with
                            Steps = $"in #:%s{assocName}" :: m.Steps
                            Note =
                                m.Note
                                + $"\n  They are what #:%s{assocName} is pinned to on either side of a (dyn %s{(Naming.dynTraitOf (Name.text name1)).Value} ...). The value's own implementation decides it, and the annotation has to agree." }
                )

            i <- i + 1
            xs <- xs.Tail
            ys <- ys.Tail
    | TCon(name1, args1), TCon(name2, args2) when name1 = name2 && args1.Length = args2.Length ->
        let mutable i = 0
        let mutable xs = args1
        let mutable ys = args2

        while not xs.IsEmpty do
            try
                unifyIn registry inner xs.Head ys.Head
            with :? MismatchException as e ->
                raise (MismatchException { e.Mismatch with Steps = conStep name1 args1.Length i :: e.Mismatch.Steps })

            i <- i + 1
            xs <- xs.Tail
            ys <- ys.Tail
    | TFun(args1, ret1, eff1), TFun(args2, ret2, eff2) when args1.Length = args2.Length ->
        match place, pruneEffect eff1, pruneEffect eff2 with
        | Nested, EAsync, ESync -> refuseNestedLift t1 t2
        | _ -> unifyEffect eff1 eff2

        let paramPlace = if place = CallArrow then Top else Nested

        // An argument whose type waits on an implementor is checked last. In
        // `(fold + 0 v)` the folding function's type mentions `%item`, which is
        // `Foldable`'s associated type: it cannot be compared against `+`'s
        // `int` until `v` has said which implementation is in play. Parameter
        // order should not decide whether a program type-checks.
        let mutable waiting: ResizeArray<struct (int * HMType * HMType)> = null
        let mutable i = 0
        let mutable xs = args1
        let mutable ys = args2

        while not xs.IsEmpty do
            let a = xs.Head
            let b = ys.Head

            if awaitsImplementor registry a || awaitsImplementor registry b then
                if obj.ReferenceEquals(waiting, null) then
                    waiting <- ResizeArray(2)

                waiting.Add(struct (i, a, b))
            else
                try
                    unifyIn registry paramPlace a b
                with :? MismatchException as e ->
                    raise (MismatchException { e.Mismatch with Steps = $"in the %s{ordinal (i + 1)} parameter" :: e.Mismatch.Steps })

            i <- i + 1
            xs <- xs.Tail
            ys <- ys.Tail

        if not (obj.ReferenceEquals(waiting, null)) then
            for j = 0 to waiting.Count - 1 do
                let struct (idx, a, b) = waiting[j]

                try
                    unifyIn registry paramPlace a b
                with :? MismatchException as e ->
                    raise (MismatchException { e.Mismatch with Steps = $"in the %s{ordinal (idx + 1)} parameter" :: e.Mismatch.Steps })

        try
            unifyIn registry paramPlace ret1 ret2
        with :? MismatchException as e ->
            raise (MismatchException { e.Mismatch with Steps = "in what it returns" :: e.Mismatch.Steps })
    | TTuple args1, TTuple args2 when args1.Length = args2.Length ->
        let mutable i = 0
        let mutable xs = args1
        let mutable ys = args2

        while not xs.IsEmpty do
            try
                unifyIn registry inner xs.Head ys.Head
            with :? MismatchException as e ->
                raise (MismatchException { e.Mismatch with Steps = $"in the %s{ordinal (i + 1)} element of the tuple" :: e.Mismatch.Steps })

            i <- i + 1
            xs <- xs.Tail
            ys <- ys.Tail
    | TAssoc(tn1, an1, impl1), TAssoc(tn2, an2, impl2) when tn1 = tn2 && an1 = an2 -> unifyIn registry place impl1 impl2
    // Carriers as types, units as units. A type without a unit has unit 1.
    | TNum(c1, u1), TNum(c2, u2) ->
        unifyIn registry place c1 c2
        unitsMeet t1 t2 u1 u2
    | TNum(c, u), other ->
        unifyIn registry place c other
        unitsMeet t1 t2 u Units.one
    | other, TNum(c, u) ->
        unifyIn registry place other c
        unitsMeet t1 t2 Units.one u
    // A projection whose implementor is not known yet can not be compared now.
    // The equation waits; see `deferredProjections`.
    | TAssoc _, _ when projectionWaits registry t1 -> deferredProjections.Add(t1, t2, inferenceSite.Value)
    | _, TAssoc _ when projectionWaits registry t2 -> deferredProjections.Add(t2, t1, inferenceSite.Value)
    | _ ->
        // Arity is called out because it is the common case and the hardest to
        // read off two arrows printed one above the other.
        let arity =
            match t1, t2 with
            | TFun(a1, _, _), TFun(a2, _, _) when a1.Length <> a2.Length -> Some(a1.Length, a2.Length)
            | _ -> None

        let note =
            match t1, t2 with
            // Two types of one name. The pair above then differs only by the
            // module in front of it, which is a lot to expect a reader to spot
            // — and the thing they have to know is not that the spellings
            // differ but that the types do.
            | TCon(n1, _), TCon(n2, _) when n1 <> n2 ->
                match Naming.typeKeyParts (Name.text n1), Naming.typeKeyParts (Name.text n2) with
                | Some(m1, bare1), Some(m2, bare2) when bare1 = bare2 ->
                    // Samma modulnamn också: två filer som heter lika. Då är
                    // katalogen det enda som skiljer dem.
                    let where1, where2 =
                        if m1 = m2 then
                            Naming.showQualifiedTypeName (Name.text n1), Naming.showQualifiedTypeName (Name.text n2)
                        else
                            m1, m2

                    $"\n  Both are called %s{bare1}, and a type belongs to the module that declared it: %s{where1} and %s{where2} each declared one. Import a module with (prefix-types ...) to give its types a spelling of their own."
                | _ -> ""
            | _ -> ""

        raise (
            MismatchException
                { Steps = []
                  Left = t1
                  Right = t2
                  Arity = arity
                  Note = note + dynPackHint t1 t2 }
        )

/// The arity sentence, naming the sides as the formatter does.
let private arityLine (first: string) (second: string) (m: Mismatch) =
    let args n = if n = 1 then "1 argument" else $"%d{n} arguments"

    match m.Arity with
    | Some(a1, a2) -> $"\n  %s{first} takes %s{args a1}, %s{second} %s{args a2}."
    | None -> ""

/// The line that says where inside the two types they part, when it is not at
/// the top.
let private whereTheyPart (registry: TraitRegistry) (m: Mismatch) =
    match m.Steps with
    | [] -> ""
    | steps ->
        let shown = DotNetInterop.showTypesTogether [ prune registry m.Left; prune registry m.Right ]
        let path = String.concat ", " steps
        $"\n  They differ %s{path}: %s{shown[0]} against %s{shown[1]}."

/// Makes two types the same, or fails saying where they differ.
///
/// The message shows the two types as given, and below them the innermost
/// pair that differed and the way down to it — a mismatch deep inside a
/// function type is otherwise either the whole arrow twice or `int` against
/// `string` with no word about where.
let unify (registry: TraitRegistry) (t1: HMType) (t2: HMType) =
    try
        unifyIn registry Top t1 t2
    with :? MismatchException as e ->
        let m = e.Mismatch
        let shown = DotNetInterop.showTypesTogether [ prune registry t1; prune registry t2 ]
        let arity = arityLine "The first" "the second" m

        failwithf
            $"Type error: these types do not match.\n  %s{shown[0]}\n  %s{shown[1]}%s{whereTheyPart registry m}%s{arity}%s{m.Note}"

/// `unify` of a callee's type with the arrow of a call's arguments. The
/// parameters are at the top, as each argument is when it is unified with
/// its parameter alone: `Codegen` wraps an ordinary function given to a
/// suspending parameter (`liftedOperands`). Below them the rule of `unify`
/// holds.
let unifyCall (registry: TraitRegistry) (callee: HMType) (call: HMType) =
    try
        unifyIn registry CallArrow callee call
    with :? MismatchException as e ->
        let m = e.Mismatch
        let shown = DotNetInterop.showTypesTogether [ prune registry callee; prune registry call ]
        let arity = arityLine "The first" "the second" m

        failwithf
            $"Type error: these types do not match.\n  %s{shown[0]}\n  %s{shown[1]}%s{whereTheyPart registry m}%s{arity}%s{m.Note}"

/// `unify`, for a caller that can say what the two types are: `header` is the
/// first line, and each type is shown beside its label.
let unifyLabelled (registry: TraitRegistry) (header: string) (label1: string, t1: HMType) (label2: string, t2: HMType) =
    try
        unifyIn registry Top t1 t2
    with :? MismatchException as e ->
        let m = e.Mismatch
        let shown = DotNetInterop.showTypesTogether [ prune registry t1; prune registry t2 ]
        let width = max label1.Length label2.Length
        let line (label: string) (t: string) = $"\n  %s{label.PadRight width} %s{t}"

        let arity =
            match m.Steps with
            | [] -> arityLine $"The %s{label1} function" $"the %s{label2} one" m
            | _ -> arityLine "One" "the other" m

        failwithf
            $"Type error: %s{header}%s{line label1 shown[0]}%s{line label2 shown[1]}%s{whereTheyPart registry m}%s{arity}%s{m.Note}"

/// `unify`, for a caller that knows which side is the expectation and what the
/// value is: `what` names it, as in "the 1st argument to 'f'".
let unifyExpecting (registry: TraitRegistry) (expected: HMType) (found: HMType) (what: string) =
    unifyLabelled registry $"%s{what} has the wrong type." ("expected", expected) ("found", found)

/// The unsolved unit cells of a type.
let rec unitCellsOf (registry: TraitRegistry) (t: HMType) : Units.UnitCell list =
    match prune registry t with
    | TNum(carrier, unit) -> (Units.metas (Units.prune unit) |> List.map fst) @ unitCellsOf registry carrier
    | TCon(_, args)
    | TTuple args -> List.collect (unitCellsOf registry) args
    | TFun(args, ret, _) -> List.collect (unitCellsOf registry) (ret :: args)
    | TAssoc(_, _, implementor) -> unitCellsOf registry implementor
    | TVar _
    | TMeta _ -> []

/// `prune` is deep and leaves no bound metavariable behind, so pruning once at
/// the top is what makes the survivors exactly the free ones.
let freeVars (registry: TraitRegistry) (t: HMType) : MetaVar list =
    prune registry t
    |> foldType (function
        | TMeta m -> [ m ]
        | _ -> [])

/// Lowers every unbound cell in `t` to the current level.
///
/// For a binding that is *not* generalized. Its right-hand side is inferred one level in
/// anyway — whether it should be generalized is sometimes decided only afterwards — and the cells
/// that remain then end up in the environment with a level that claims they are
/// unreachable from there. The next sibling binding would have quantified them.
let demote (registry: TraitRegistry) (t: HMType) : unit =
    for m in freeVars registry t do
        if m.Level > currentLevel.Value then
            m.Level <- currentLevel.Value

    for c in unitCellsOf registry t do
        if c.ULevel > currentLevel.Value then
            c.ULevel <- currentLevel.Value

let freeTVars (registry: TraitRegistry) (t: HMType) : Name list =
    prune registry t
    |> foldType (function
        | TVar name -> [ name ]
        | _ -> [])

/// Metavariables that a deferred, *un-abstractable* obligation is still waiting
/// on.
///
/// Generalizing one of these would replace the very metavariable resolution is
/// watching with a rigid type variable, and the answer could then never arrive:
/// an inline trait has no dictionary, so there is nothing a quantified
/// constraint over it could mean. Such a binding stays monomorphic instead, and
/// its use site pins the constructor.
///
/// We skip this specific optimization (monomorphization) for standard .NET interfaces.
/// .NET is already designed to handle generic interfaces via virtual dispatch, so there's
/// no need for us to unroll them like we do with Bjolang traits.
///
/// A hook rather than a parameter, because `generalize` is called from a dozen
/// places that have no business knowing a constraint queue exists.
let mutable heldMetaIds: unit -> Set<int> = fun () -> Set.empty

/// Unit cells held back as `heldMetaIds` holds type cells: those of the open
/// numeric literals, which defaulting settles at 1.
let mutable heldUnitIds: unit -> Set<int> = fun () -> Set.empty

/// Metavariables held back for a binding that is *local* to a function body.
///
/// An unresolved interface-trait obligation may be generalized at the top
/// level: the variable becomes a type parameter, the obligation becomes a
/// dictionary parameter, and `Lowering` injects both. None of that machinery
/// exists for a local binding. A C# local function gets no dictionary
/// parameter from any pass, so quantifying the variable emitted a type
/// parameter the *enclosing* method was then expected to declare — and it
/// never did, because the constraint had been attributed to the wrong
/// function entirely.
///
/// Held back, such a binding stays monomorphic, its use site pins the type,
/// and the obligation resolves to a direct static call. That is the same
/// treatment an inline trait already gets above, and for the same reason: it
/// is the only thing the binding can honestly be.
let mutable heldLocalMetaIds: unit -> Set<int> = fun () -> Set.empty

/// The type variables of the signature whose body is being checked.
///
/// A local binding that mentions `%a` means the enclosing function's `%a`,
/// which is one type for the whole body, so it is not the local's to quantify.
/// Quantified, every call instantiated it afresh: a named let's `(vec-empty)`
/// came out as `Vec<object>`, and C# would not assign it to the `Vec<T_a>` the
/// loop carries (CS0029).
let scopedTypeVars = Compilation.Per<Set<Name>>((fun () -> Set.empty))

/// Quantifies the cells in `t` that lie deeper than the level the binding
/// ends up at.
///
/// The level comparison replaces a traversal of the entire environment. The two answer
/// the same: a cell that is reachable from the environment has at some point been bound
/// into something that lives there, and `occursAndLower` lowered it then to that
/// environment's level. What remains above `currentLevel` no one else can see.
///
/// The difference is the cost. The old variant traversed every type in every
/// binding — prelude and all imports included — once per binding that
/// was generalized, meaning O(environment) per binding and quadratic over a
/// module. This only touches `t`.
///
/// `held` is forced only when `t` has a cell deeper than the current level:
/// building it reads every open obligation, and most types have no such cell.
let private generalizeWith (held: Lazy<Set<int>>) (scoped: Set<Name>) (env: Env) (t: HMType) : Scheme =
    let tFv = freeVars env.Registry t |> List.distinct

    let generalizable =
        tFv
        |> List.filter (fun m -> m.Level > currentLevel.Value && not (Set.contains m.Id held.Value))

    // A cell held back is monomorphic: it belongs to the level the binding
    // ends up at, as if the environment held it. Left at the inner level, the
    // next sibling binding, checked one level in, found it above its own
    // level and quantified it, and that rewrote this binding's type too.
    for m in tFv do
        if m.Level > currentLevel.Value && Set.contains m.Id held.Value then
            m.Level <- currentLevel.Value
    
    // Find all explicitly named TVars that are already in the type
    let explicitTVars =
        freeTVars env.Registry t |> List.distinct |> List.filter (fun v -> not (Set.contains v scoped))
    
    // Generated names have to be unique across the *whole* program, not just
    // within this type. The code generator maps `'a` to `T_a`, so two
    // independent generalizations that both chose `'a` would produce a nested
    // `T_a` that shadows the enclosing one instead of referring to it — and a
    // value typed at the outer parameter is not assignable to the inner one.
    let generatedNames = generalizable |> List.map (fun _ -> Gensym.fresh "'t")
    
    List.iter2 (fun (m: MetaVar) name -> m.Value <- Some(TVar name)) generalizable generatedNames

    // Unit cells as type cells: deeper than the binding, a unit variable.
    // Unit variables are in the scheme's list with the type variables, and
    // erasure removes them from what C# sees.
    let heldUnits = lazy (heldUnitIds ())

    let unitCells =
        unitCellsOf env.Registry t
        |> List.distinctBy (fun c -> c.UId)
        |> List.filter (fun c -> c.ULevel > currentLevel.Value && not (Set.contains c.UId heldUnits.Value))

    let unitNames = unitCells |> List.map (fun _ -> Gensym.fresh "'u")

    List.iter2 (fun (c: Units.UnitCell) name -> c.UValue <- Some(Units.ofAtom (Units.UVar(Name.text name)))) unitCells unitNames

    let explicitUnitVars =
        unitVarsOf (prune env.Registry t) |> List.filter (fun v -> not (Set.contains v scoped))

    let allVars = (explicitTVars @ generatedNames @ explicitUnitVars @ unitNames) |> List.distinct

    // Default to empty constraints for now; gathering happens during inference
    Scheme(allVars, [], t)

/// Generalizes a top-level binding: anything an unresolved *inline*-trait
/// obligation is watching stays monomorphic, and everything else is quantified.
let generalize (env: Env) (t: HMType) : Scheme = generalizeWith (lazy (heldMetaIds ())) Set.empty env t

/// The cells of `t` as C# sees them. A newtype is its representation, so a
/// cell that only a newtype's type arguments hold, as the tag of an `(Id %a)`
/// that is an `int`, is not among them.
let rec private emittedFreeVars (registry: TraitRegistry) (t: HMType) : MetaVar list =
    match prune registry t with
    | TCon(name, args) when Map.containsKey name registry.Newtypes ->
        let parameters, representation = registry.Newtypes[name]

        if parameters.Length = args.Length then
            emittedFreeVars registry (substTypeVars (List.zip parameters args |> Map.ofList) representation)
        else
            freeVars registry t
    | TCon(_, args)
    | TTuple args -> List.collect (emittedFreeVars registry) args
    | TFun(args, ret, _) -> List.collect (emittedFreeVars registry) (ret :: args)
    | other -> freeVars registry other

/// Generalizes a binding local to a function body.
///
/// Everything `generalize` holds back, plus the interface-trait obligations —
/// see `heldLocalMetaIds`. A local function may still be polymorphic; it may
/// just not be polymorphic in a variable that a trait call has to dispatch on.
///
/// Nor in one only its result mentions. A C# local function gets its type
/// arguments from its arguments, so `done<T>` answering a `(Result T int)`
/// was a call C# could not infer (CS0411). Held back, the variable is one
/// type that every call agrees on. The arguments are as C# sees them
/// (`emittedFreeVars`), so a variable only a newtype's tag holds is held back
/// too.
let generalizeLocal (env: Env) (t: HMType) : Scheme =
    let resultOnly =
        match prune env.Registry t with
        | TFun(ps, _, _) as fn ->
            let inParams =
                ps |> List.collect (emittedFreeVars env.Registry) |> List.map (fun m -> m.Id) |> Set.ofList

            freeVars env.Registry fn
            |> List.map (fun m -> m.Id)
            |> List.filter (fun id -> not (Set.contains id inParams))
            |> Set.ofList
        | _ -> Set.empty

    generalizeWith (lazy (Set.unionMany [ heldMetaIds (); heldLocalMetaIds (); resultOnly ])) scopedTypeVars.Value env t
