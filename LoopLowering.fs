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

module Bjolang.LoopLowering

open Bjolang.TypedAST

/// Rewrites tail recursion into explicit `TLoop`/`TRecur` nodes.
///
/// Every syntactic form that can recur — a module-level `defun`, a trait-`impl`
/// method, a named `let`, an inner `defun` — is lowered to the *same* shape, so
/// the code generator has exactly one path from a loop to emitted C# and none
/// from a loop to a real call. Whether a call becomes a jump is decided here,
/// once, rather than falling out of whichever emitter branch happens to be
/// reached.
///
/// Two things this pass is responsible for that the emitter cannot do:
///
/// * **Normalizing the argument vector.** A `TRecur` always carries one argument
///   per loop slot, with keyword arguments resolved to their positional slot and
///   omitted optionals filled in from their defaults. The emitter never sees a
///   partial argument list, so it cannot silently leave a slot holding the
///   previous iteration's value.
/// * **Per-iteration parameter copies.** A loop mutates its slots, but C#
///   closures capture by reference, so a lambda created in one iteration would
///   otherwise observe the next iteration's values. Each member's body is
///   alpha-renamed to read fresh per-iteration locals instead of the slots.
///   A body that forms no closure (`formsClosure`) reads the slots directly
///   and gets no copies.

// ---------------------------------------------------------------------------
// Fresh names
// ---------------------------------------------------------------------------

let private fresh (prefix: string) = Gensym.fresh prefix

// ---------------------------------------------------------------------------
// Alpha renaming
// ---------------------------------------------------------------------------

// Promoted to `Bjolang.AlphaRename`, which fixes the pattern hole this pass had:
// `TMatch` never rewrote the pattern, so a free variable inside a `TPApp`'s
// embedded expression escaped renaming and a `TPAs` binder was never seen.
let private patternNames = AlphaRename.patternNames
let renameExpr = AlphaRename.renameExpr

// ---------------------------------------------------------------------------
// Loop targets
// ---------------------------------------------------------------------------

/// A loop that a call in tail position may jump to.
type private LoopTarget =
    { Index: int
      /// Every name the loop answers to. A trait-`impl` method has two: its
      /// source name and the devirtualized name `Lowering.fs` rewrote concrete
      /// self-calls to.
      Names: Name list
      Mandatory: (Name * HMType) list
      Keywords: (Name * HMType * TypedExpr) list
      Rest: (Name * HMType) option
      /// How many dictionary parameters the function takes ahead of its own.
      ///
      /// They are not loop slots — a dictionary is the same on every iteration,
      /// so reassigning it would be work with no effect — but `Lowering` does
      /// forward them on a recursive call, so a jump arrives carrying this many
      /// arguments that have nowhere to land. Dropped rather than stored.
      Dicts: int
      /// How many loops out the target is from where the jump is lowered: 0 in
      /// its own members, one more for each nested loop it is reached through.
      Depth: int }

    member this.Name = List.head this.Names

/// The slot vector a `TRecur` targeting `t` must fill, in emission order. This
/// has to agree with the parameter order `Codegen` builds for a `TDefun`:
/// mandatory, then keyword, then rest.
let private slotsOf (t: LoopTarget) : (Name * HMType) list =
    t.Mandatory
    @ (t.Keywords |> List.map (fun (n, ty, _) -> n, ty))
    @ (match t.Rest with
       | Some(n, elemType) -> [ n, TCon(Name.ofString "Array", [ elemType ]) ]
       | None -> [])

/// Builds the complete positional argument vector for a jump to `t`.
let private normalizeRecur
    (t: LoopTarget)
    (args: TypedExpr list)
    (kwArgs: (Name * TypedExpr) list)
    (source: TypedExpr)
    : TExprNode =
    let mandatoryCount = t.Mandatory.Length

    // The dictionaries a recursive call forwards are already in scope and
    // unchanged; the loop has no slot for them. See `LoopTarget.Dicts`.
    let args = if args.Length > mandatoryCount then args |> List.skip t.Dicts else args

    if args.Length < mandatoryCount then
        failwithf
            $"Internal error: tail call to '%s{Name.text t.Name}' passes %d{args.Length} positional arguments but %d{mandatoryCount} are mandatory (line %d{source.Range.Start.Line})"

    let mandatoryValues = args |> List.truncate mandatoryCount
    let restArgs = args |> List.skip mandatoryCount

    let supplied (kwName: Name) =
        kwArgs |> List.tryFind (fun (n, _) -> n = kwName) |> Option.map snd

    // An omitted optional must be re-supplied from its default: the slot still
    // holds the *previous* iteration's value, which is not what a fresh call
    // would have produced.
    //
    // A default may read the parameters before it — `#:b (+ a 100)` — and in a
    // call those are the *new* arguments. Written into the jump as it stands,
    // the default would read the loop's current locals, which are the old
    // ones. So when an omitted default mentions a parameter, every argument is
    // bound to a temporary first, in parameter order, and each such default
    // reads the temporaries of the parameters before it.
    let paramNames = (t.Mandatory |> List.map fst) @ (t.Keywords |> List.map (fun (n, _, _) -> n))

    let mentionsParam (e: TypedExpr) =
        TypeVisitor.foldExpr
            (fun found (x: TypedExpr) ->
                found
                || (match x.Node with
                    | TIdent(n, _) -> List.contains n paramNames
                    | _ -> false))
            false
            e

    let readsNewArguments =
        t.Keywords
        |> List.exists (fun (kwName, _, defaultValue) -> (supplied kwName).IsNone && mentionsParam defaultValue)

    // Inference has already packed the rest arguments into one array (see
    // `TApply`), so that array fills the rest slot as it is.
    let restValue =
        match t.Rest, restArgs with
        | Some _, [ packed ] -> [ packed ]
        | None, [] -> []
        | _ ->
            failwithf
                $"Internal error: tail call to '%s{Name.text t.Name}' passes %d{restArgs.Length} positional arguments after the mandatory ones; expected %d{if t.Rest.IsSome then 1 else 0} (line %d{source.Range.Start.Line})"

    if not readsNewArguments then
        let keywordValues =
            t.Keywords
            |> List.map (fun (kwName, _, defaultValue) -> supplied kwName |> Option.defaultValue defaultValue)

        TRecur(t.Depth, t.Index, mandatoryValues @ keywordValues @ restValue)
    else
        // (parameter, temporary, value), in parameter order. A default is
        // renamed to read the temporaries bound before it.
        let bound =
            let mandatory =
                List.zip (t.Mandatory |> List.map fst) mandatoryValues
                |> List.map (fun (p, value) -> p, fresh ("_" + Name.text p), value)

            t.Keywords
            |> List.fold
                (fun (acc: (Name * Name * TypedExpr) list) (kwName, _, defaultValue) ->
                    let value =
                        match supplied kwName with
                        | Some value -> value
                        | None ->
                            let earlier = acc |> List.map (fun (p, temp, _) -> p, temp) |> Map.ofList
                            renameExpr earlier defaultValue

                    acc @ [ kwName, fresh ("_" + Name.text kwName), value ])
                mandatory

        let temporaries =
            bound
            |> List.map (fun (_, temp, value) ->
                ({ Type = value.Type
                   Range = value.Range
                   Node = TIdent(temp, []) }
                : TypedExpr))

        let jump =
            { source with
                Node = TRecur(t.Depth, t.Index, temporaries @ restValue) }

        let wrapped =
            List.foldBack
                (fun (_, temp, value) (inner: TypedExpr) ->
                    { inner with Node = TLet(temp, false, noParams, value, inner) })
                bound
                jump

        wrapped.Node

// ---------------------------------------------------------------------------
// Queries
// ---------------------------------------------------------------------------

/// The member indices of the loop scope `expr` belongs to that a jump in it
/// targets, each with how many loops in the jump stands: 0 in the scope's own
/// members, more from a loop nested in them. `level` is how many loops in
/// `expr` itself is. Lambda bodies, seqs, hoisted bodies and spawned calls run
/// elsewhere, so no jump in one targets this scope.
let rec private jumpsAt (level: int) (expr: TypedExpr) : (int * int) list =
    match expr.Node with
    | TRecur(depth, index, args) ->
        (if depth = level then [ index, level ] else []) @ List.collect (jumpsAt level) args
    | TLambda _
    | TSeq _
    | THoist _
    | TBjo _ -> []
    | TLoop(members, bodyOpt) ->
        (members |> List.collect (fun m -> jumpsAt (level + 1) m.Body))
        @ (bodyOpt |> Option.map (jumpsAt level) |> Option.defaultValue [])
    | _ -> TypeVisitor.children expr |> List.collect (jumpsAt level)

/// Whether `expr` contains a jump belonging to the loop scope it was lowered in.
let containsRecur (expr: TypedExpr) : bool = not (jumpsAt 0 expr).IsEmpty

/// The set of member indices jumped to from within `expr`, in the loop scope
/// `expr` belongs to.
let recurTargetsIn (expr: TypedExpr) : Set<int> = jumpsAt 0 expr |> List.map fst |> Set.ofList

/// Whether a loop nested in these members jumps out to one of them, which then
/// needs a label at its top for the jump to go to.
let jumpedToFromNested (members: TLoopMember list) : bool =
    members |> List.exists (fun m -> jumpsAt 0 m.Body |> List.exists (fun (_, level) -> level > 0))

/// Every name `expr` mentions as a reference. Shadowing is ignored, so this
/// over-approximates: the emitter uses it to decide which loop members are still
/// reachable as *calls*, and over-approximating only keeps a member alive that
/// nothing could have called.
let rec referencedNames (expr: TypedExpr) : Set<Name> =
    let here =
        match expr.Node with
        | TIdent(n, _) -> Set.singleton n
        | TSet(n, _) -> Set.singleton n
        | TRecordUpdate(n, _)
        | TRecordSet(n, _) -> Set.singleton n
        | _ -> Set.empty

    TypeVisitor.children expr
    |> List.fold (fun acc c -> Set.union acc (referencedNames c)) here

/// Whether `expr` mentions as a reference a name for which `test` holds,
/// with shadowing ignored as in `referencedNames`.
///
/// Stops at the first such name and allocates no set. Where only the answer
/// is needed, `referencedNames` built every name below each loop member, and
/// `isInlinedLoop`, which several passes ask of each loop, was 3.8% of what a
/// compile allocated.
let mentionsName (test: Name -> bool) (expr: TypedExpr) : bool =
    let rec go (e: TypedExpr) : bool =
        match e.Node with
        | TIdent(n, _)
        | TSet(n, _)
        | TRecordUpdate(n, _)
        | TRecordSet(n, _) when test n -> true
        | _ -> TypeVisitor.existsChild go e

    go expr

// ---------------------------------------------------------------------------
// Will this loop group be emitted inline, or as local functions?
// ---------------------------------------------------------------------------
//
// A `TLoop (_, Some body)` — a named `let`, or a `(loop ...)` — is emitted
// *inline* into the enclosing method as a `while`/`switch` whenever it is
// entered by an immediate call and no member escapes as a value. Otherwise its
// members become C# local functions.
//
// The difference is not a detail. A local function may not `yield return`, so a
// nested loop inside a `seq` has to be inlined for its `yield` to reach the
// enclosing iterator; and a local function is not `async`, so a loop inside a
// bjoroutine has to be inlined for a yield point inside it to reach the
// enclosing state machine. Same fact, twice.
//
// These live here rather than in `Codegen` because `ColourCheck` has to decide
// exactly what `Codegen` will do. Two copies of this recognition would mean a
// program the checker accepts and the emitter cannot compile.

/// A single-member group entered by an immediate call — the named-`let` shape.
/// `Some (member, initialArgs)` when it will be emitted inline.
let flatLoopEntry (members: TLoopMember list) (body: TypedExpr) : (TLoopMember * TypedExpr list) option =
    match members, body.Node with
    | [ member_ ], TApply({ Node = TIdent(calleeName, _) }, initArgs, _) when
        calleeName = member_.LoopName && initArgs.Length = member_.Slots.Length
        ->
        // A member that still names itself is calling rather than jumping, so it
        // needs to be a real function.
        if not (mentionsName (fun n -> n = member_.LoopName) member_.Body) then
            Some(member_, initArgs)
        else
            None
    | _ -> None

/// The same recognition for a group of *several* members, which is what a
/// multi-level `(loop ...)` is. `Some (entryIndex, initialArgs)` when it will be
/// emitted inline.
let mergedLoopEntry (members: TLoopMember list) (body: TypedExpr) : (int * TypedExpr list) option =
    match body.Node with
    | TApply({ Node = TIdent(calleeName, _) }, initArgs, _) when members.Length > 1 ->
        match members |> List.tryFindIndex (fun m -> m.LoopName = calleeName) with
        | Some entryIdx when initArgs.Length = members[entryIdx].Slots.Length ->
            let names = members |> List.map (fun m -> m.LoopName) |> Set.ofList

            // A member that names another as a *value* rather than jumping to it
            // needs a real function to be a value of.
            let escapes =
                members
                |> List.exists (fun m -> mentionsName names.Contains m.Body)

            if escapes then None else Some(entryIdx, initArgs)
        | _ -> None
    | _ -> None

/// Does this loop group run in the enclosing method rather than in local
/// functions of its own?
let isInlinedLoop (members: TLoopMember list) (body: TypedExpr) : bool =
    (flatLoopEntry members body).IsSome || (mergedLoopEntry members body).IsSome

/// Whether `body` makes something that can capture a variable and outlive the
/// iteration: a lambda, a local function, a sequence, a hoisted body, a spawned
/// call, a task event, or a nested loop group that stays local functions.
///
/// A loop member whose body makes none of these reads its slots directly. It
/// needs no per-iteration copies, because nothing can observe a slot after the
/// next jump writes it. The answer is conservative: it is `true` also for a
/// local function that only runs inside the iteration.
let formsClosure (body: TypedExpr) : bool =
    body
    |> TypeVisitor.foldExpr
        (fun found (e: TypedExpr) ->
            found
            || (match e.Node with
                | TLambda _
                | TSeq _
                | THoist _
                | TBjo _
                | TTaskEvent _
                | TLetRec _ -> true
                | TLet(_, isFun, _, _, _) -> isFun
                | TLoop(members, Some entry) -> not (isInlinedLoop members entry)
                | _ -> false))
        false

// ---------------------------------------------------------------------------
// Tuple slots
// ---------------------------------------------------------------------------

/// A loop slot of tuple type, split into one slot for each element.
///
/// A cursor made of two cursors, such as `enumerate`'s index and the cursor of
/// what it walks, is a tuple, and a loop carries it in one slot. C# then copies
/// a `ValueTuple` into that slot on every jump, and the JIT keeps both parts as
/// integers: it does not turn an array index carried that way into a pointer
/// that walks the array, as it does for an index in a local of its own. Split,
/// each part is such a local, and the loop is the one its parts would make.
///
/// Nothing is recognised by name. Where the member's body takes the slot apart,
/// `(def (Tuple a b) slot)`, the parts are bound to the new slots. Any other use
/// of the slot is the tuple built again from them, which is the same value. A
/// jump binds its arguments in order and passes the parts of the split one.
///
/// Only a slot the body reads directly, and so with no closure in the body, of
/// a group emitted inline, and only when the call that enters the loop gives it
/// a tuple literal: the entry has to stay a call for the group to be emitted
/// inline, so it cannot bind a temporary first.
let private splitTupleSlots (members: TLoopMember list) (entry: TypedExpr) : TLoopMember list * TypedExpr =
    let rec settled (t: HMType) =
        match t with
        | TMeta { Value = Some inner } -> settled inner
        | _ -> t

    let entryCall =
        match flatLoopEntry members entry with
        | Some(m, args) -> Some(members |> List.findIndex (fun x -> x.LoopName = m.LoopName), args)
        | None -> mergedLoopEntry members entry

    match entryCall with
    | None -> members, entry
    | Some(entryIdx, initArgs) ->

    // A name bound or assigned anywhere in `e`: the slot is then not only read.
    let rec bindsOrSets (name: Name) (e: TypedExpr) =
        (match e.Node with
         | TSet(n, _) -> n = name
         | TLet(n, _, _, _, _)
         | TLetMutable(n, _, _) -> n = name
         | TLetTuple(ns, _, _) -> List.contains name ns
         | TLambda(ns, _) -> List.contains name ns
         | _ -> false)
        || TypeVisitor.existsChild (bindsOrSets name) e

    // The parts of each slot that is split, by member and slot index.
    let split: Map<int * int, (Name * HMType) list> =
        members
        |> List.indexed
        |> List.collect (fun (mi, m) ->
            m.Slots
            |> List.indexed
            |> List.choose (fun (si, (name, t)) ->
                match settled t with
                | TTuple ts when ts.Length >= 2 ->
                    let readsSlot = m.Locals[si] = name
                    let literalEntry =
                        mi <> entryIdx
                        || (match initArgs[si].Node with
                            | TTupleMake items -> items.Length = ts.Length
                            | _ -> false)

                    if readsSlot && literalEntry && not (bindsOrSets name m.Body) then
                        Some((mi, si), ts |> List.mapi (fun k tk -> fresh $"%s{Name.text name}_%d{k}", tk))
                    else
                        None
                | _ -> None))
        |> Map.ofList

    if split.IsEmpty then
        members, entry
    else

    let ident (name: Name, t: HMType) r : TypedExpr = { Type = t; Range = r; Node = TIdent(name, []) }

    // A member's own uses of its split slots.
    let rewriteUses (parts: Map<Name, (Name * HMType) list>) (body: TypedExpr) =
        let rec go (e: TypedExpr) : TypedExpr =
            match e.Node with
            | TLetTuple(names, { Node = TIdent(s, _) }, rest) when parts.ContainsKey s && names.Length = parts[s].Length ->
                let rest = go rest

                List.foldBack2
                    (fun (n: Name) part (acc: TypedExpr) ->
                        if Name.text n = "_" then acc
                        else { acc with Node = TLet(n, false, noParams, ident part e.Range, acc) })
                    names
                    parts[s]
                    rest
            | TIdent(s, _) when parts.ContainsKey s ->
                { e with Node = TTupleMake(parts[s] |> List.map (fun p -> ident p e.Range)) }
            | _ -> TypeVisitor.mapChildren go e

        go body

    let letIn (name: Name) (value: TypedExpr) (rest: TypedExpr) : TypedExpr =
        { rest with Node = TLet(name, false, noParams, value, rest) }

    let isSimple (e: TypedExpr) =
        match e.Node with
        | TIdent _ | TInt _ | TBool _ | TChar _ | TString _ -> true
        | _ -> false

    // A jump to a member with split slots: the arguments bound in order, and
    // the parts of each split one passed in its place.
    let rewriteJump (depth: int) (target: int) (args: TypedExpr list) (jump: TypedExpr) : TypedExpr =
        let bindings = ResizeArray<Name * TypedExpr>()
        let tuples = ResizeArray<Name list * TypedExpr>()

        let valueOf (arg: TypedExpr) =
            if isSimple arg then arg
            else
                let t = fresh "jumparg"
                bindings.Add(t, arg)
                { arg with Node = TIdent(t, []) }

        let newArgs =
            args
            |> List.indexed
            |> List.collect (fun (si, arg) ->
                match Map.tryFind (target, si) split with
                | None -> [ valueOf arg ]
                | Some parts ->
                    match arg.Node with
                    | TTupleMake items when items.Length = parts.Length -> items |> List.map valueOf
                    | _ ->
                        let whole = fresh "jumparg"
                        let names = parts |> List.map (fun (p, _) -> fresh (Name.text p))
                        bindings.Add(whole, arg)
                        tuples.Add(names, { arg with Node = TIdent(whole, []) })
                        List.map2 (fun n (_, t) -> ident (n, t) arg.Range) names parts)

        let inner = { jump with Node = TRecur(depth, target, newArgs) }

        // The whole tuples are taken apart after every argument is bound,
        // which keeps the order the arguments were written in.
        let withTuples =
            Seq.foldBack (fun (names, value) (acc: TypedExpr) -> { acc with Node = TLetTuple(names, value, acc) }) tuples inner

        Seq.foldBack (fun (n, v) acc -> letIn n v acc) bindings withTuples

    let affected = split |> Map.toList |> List.map (fst >> fst) |> Set.ofList

    // Every jump to an affected member at this group's depth, including from
    // loops nested in it and emitted inline. A jump does not leave a lambda or
    // a sequence, so those are not entered.
    let rec jumps (depth: int) (e: TypedExpr) : TypedExpr =
        match e.Node with
        | TRecur(d, i, args) when d = depth && affected.Contains i ->
            rewriteJump d i (args |> List.map (jumps depth)) e
        | TLoop(ms, entryOpt) ->
            { e with
                Node =
                    TLoop(
                        ms |> List.map (fun m -> { m with Body = jumps (depth + 1) m.Body }),
                        entryOpt |> Option.map (jumps depth)
                    ) }
        | TLambda _
        | TSeq _
        | THoist _
        | TBjo _
        | TTaskEvent _ -> e
        | _ -> TypeVisitor.mapChildren (jumps depth) e

    let newMembers =
        members
        |> List.mapi (fun mi m ->
            let mine =
                m.Slots
                |> List.indexed
                |> List.choose (fun (si, (name, _)) -> Map.tryFind (mi, si) split |> Option.map (fun ps -> name, ps))
                |> Map.ofList

            let body = jumps 0 (if mine.IsEmpty then m.Body else rewriteUses mine m.Body)

            if mine.IsEmpty then
                { m with Body = body }
            else
                let slots =
                    m.Slots |> List.collect (fun (name, t) -> match Map.tryFind name mine with Some ps -> ps | None -> [ name, t ])

                { m with
                    Slots = slots
                    Locals = slots |> List.map fst
                    Body = body })

    let newEntry =
        match entry.Node with
        | TApply(callee, args, kw) ->
            let args =
                args
                |> List.indexed
                |> List.collect (fun (si, arg) ->
                    match Map.tryFind (entryIdx, si) split, arg.Node with
                    | Some _, TTupleMake items -> items
                    | _ -> [ arg ])

            { entry with Node = TApply(callee, args, kw) }
        | _ -> entry

    newMembers, newEntry

// ---------------------------------------------------------------------------
// Expressions
// ---------------------------------------------------------------------------

let rec private lowerExpr (targets: LoopTarget list) (inTail: bool) (expr: TypedExpr) : TypedExpr =
    /// A sub-expression that is *not* in tail position.
    let notTail e = lowerExpr targets false e
    /// A sub-expression that inherits the current tail position.
    let inherits e = lowerExpr targets inTail e
    /// A nested function scope. Its tail positions are its own, and it cannot
    /// jump into the enclosing loop.
    let newScope e = lowerExpr [] true e
    /// Shadowing a loop's name rebinds it: calls in the inner scope are not jumps.
    let shadow names =
        targets |> List.filter (fun t -> not (t.Names |> List.exists (fun n -> List.contains n names)))

    match expr.Node with
    | TApply(target, args, kwArgs) ->
        let loopTarget =
            if inTail then
                match target.Node with
                | TIdent(n, _) -> targets |> List.tryFind (fun t -> List.contains n t.Names)
                | _ -> None
            else
                None

        let loweredArgs = args |> List.map notTail
        let loweredKwArgs = kwArgs |> List.map (fun (n, e) -> n, notTail e)

        match loopTarget with
        | Some t ->
            { expr with
                Node = normalizeRecur t loweredArgs loweredKwArgs expr }
        | None ->
            { expr with
                Node = TApply(notTail target, loweredArgs, loweredKwArgs) }

    | TIf(c, t, f) ->
        { expr with
            Node = TIf(notTail c, inherits t, inherits f) }

    // A `when` in tail position leaves its body in tail position too: the value
    // is discarded either way, and a jump never produces one.
    | TWhen(c, body, negated) ->
        { expr with
            Node = TWhen(notTail c, inherits body, negated) }

    // A loop guard (`LoopDesugar.guardLoop`): the `try` keeps the tail
    // position it is in.
    //
    // - Every path to a tail position of the loop, its finish block or a
    //   `:finish` value, sets the guard's cells to `None` first. The `finally`
    //   then does nothing, so a jump out of the `try` that runs it first means
    //   the same as a call after the `try`.
    // - Without this, a tail call in a loop's `=>` was a real call wherever
    //   `Simplify` had kept the guard, and a deep recursion through it
    //   overflowed the stack.
    | TLetMutable(n, v, ({ Node = TTryFinally(body, cleanup) } as guarded)) when
        LoopDesugar.isGuardCell n || LoopDesugar.isYieldFlag n
        ->
        let scope = shadow [ n ]

        { expr with
            Node =
                TLetMutable(
                    n,
                    notTail v,
                    { guarded with Node = TTryFinally(lowerExpr scope inTail body, lowerExpr scope false cleanup) }
                ) }

    | TLetMutable(n, v, b) ->
        { expr with
            Node = TLetMutable(n, notTail v, lowerExpr (shadow [ n ]) inTail b) }

    | TLetTuple(names, v, b) ->
        { expr with
            Node = TLetTuple(names, notTail v, lowerExpr (shadow names) inTail b) }

    | TMatch(target, clauses) ->
        { expr with
            Node =
                TMatch(
                    notTail target,
                    clauses
                    |> List.map (fun c ->
                        let inner = shadow (patternNames c.Pattern)

                        { c with
                            Guard = Option.map (lowerExpr inner false) c.Guard
                            Body = lowerExpr inner inTail c.Body })
                ) }

    // A `def` with a failure part answers with its sequel or with one of its
    // arms, so each of them is in the position the form itself is in — the
    // same rule `TMatch`'s arms follow. The scrutinee is not.
    //
    // Without this case the node fell to the catch-all below, which puts every
    // child out of tail position: a function whose body began with
    // `(def (Ok v) ... :propagate)` and then called itself lost its loop and
    // recursed for real, one stack frame per element, where the same function
    // written with `match` looped.
    | TDefMatch(binder, scrutinee, sequel, arms) ->
        let sequelScope = shadow (patternNames binder)

        { expr with
            Node =
                TDefMatch(
                    binder,
                    notTail scrutinee,
                    lowerExpr sequelScope inTail sequel,
                    arms
                    |> List.map (fun (a: TDefMatchArm) ->
                        { a with
                            Body = lowerExpr (shadow (patternNames a.Pattern)) inTail a.Body })
                ) }

    | TLambda(args, b) ->
        { expr with
            Node = TLambda(args, newScope b) }

    // A sequence's body becomes an iterator method of its own, so a call in its
    // tail position is a call there — not a jump into the loop this `seq` was
    // written inside, which by then has long since returned.
    | TSeq b ->
        { expr with
            Node = TSeq(newScope b) }

    // A hoisted body is a method of its own for the same reason.
    | THoist b ->
        { expr with
            Node = THoist(newScope b) }

    // Likewise for a spawned call: it runs on the pool, so a call in its tail
    // position is not a jump into the loop it was written inside.
    | TBjo(b, kind) ->
        { expr with
            Node = TBjo(newScope b, kind) }

    // A `loop`'s finish member, bound ahead of its group, whose `=>` tail-calls
    // an enclosing loop. As a local function of its own it could only call that
    // loop. Moved into the group as one more member, it is jumped to by the
    // levels and jumps out from its own tail position; the group then becomes
    // a dispatch over its members, emitted inline as before.
    | TLet(n, true, fn, ({ Node = TLambda _ } as v), ({ Node = TLetRec(bindings, entry) } as group)) when
        inTail
        && mentionsName (fun r -> targets |> List.exists (fun t -> List.contains r t.Names)) v
        && not (mentionsName (fun r -> r = n) entry)
        ->
        lowerExpr targets inTail { group with Node = TLetRec(bindings @ [ n, true, fn, v ], entry) }

    | TLet(n, isFun, fn, v, b) ->
        let loweredValue = if isFun then newScope v else notTail v

        { expr with
            Node = TLet(n, isFun, fn, loweredValue, lowerExpr (shadow [ n ]) inTail b) }

    | TLetRec(bindings, b) -> lowerLetRec targets inTail expr bindings b

    // No child of any remaining node is in tail position.
    | _ -> TypeVisitor.mapChildren notTail expr

/// Turns a `letrec` group into a loop group. `LetRecify` has already reduced the
/// binding group to strongly-connected components, so the members handed to us
/// are exactly one component; no graph work is repeated here.
and private lowerLetRec
    (targets: LoopTarget list)
    (inTail: bool)
    (expr: TypedExpr)
    (bindings: (Name * bool * LocalFun * TypedExpr) list)
    (body: TypedExpr)
    : TypedExpr =

    /// A member this group could jump to instead of calling.
    ///
    /// A keyword or rest parameter disqualifies one. A jump is positional — a
    /// `TRecur`'s arguments line up with the slots by index — and a keyword
    /// argument is exactly the thing that is *not* positional: an omitted one
    /// has no slot to fill, and its default is written to be evaluated once in
    /// the prologue rather than at every iteration. Such a member stays a C#
    /// local function, where the calling convention is the parameter list's.
    let asFunction (_, _, (fn: LocalFun), (value: TypedExpr)) =
        match value.Node, value.Type with
        | TLambda(lambdaArgs, lambdaBody), TFun(argTypes, retType, _) when
            argTypes.Length = lambdaArgs.Length
            && fn.KeywordArgs.IsEmpty
            && fn.RestArg.IsNone
            ->
            Some(lambdaArgs, argTypes, retType, lambdaBody)
        | _ -> None

    // Local loop names are made unique: a loop that used to live inside an
    // expression got its own lambda scope, but now becomes a C# local function
    // in the *enclosing* block, where a sibling of the same name could collide.
    let renames =
        bindings |> List.map (fun (n, _, _, _) -> n, fresh (Name.text n)) |> Map.ofList

    let renamedBindings =
        bindings
        |> List.map (fun (n, isFun, fn, v) -> renames[n], isFun, fn, renameExpr renames v)

    let renamedBody = renameExpr renames body

    match renamedBindings |> List.map asFunction |> List.forall Option.isSome with
    | false ->
        // An explicit `letrec` over values rather than functions. There is nothing
        // to jump to, so keep the mutually-visible-declaration encoding.
        { expr with
            Node =
                TLetRec(
                    renamedBindings
                    |> List.map (fun (n, isFun, fn, v) -> n, isFun, fn, lowerExpr [] true v),
                    lowerExpr targets inTail renamedBody
                ) }
    | true ->
        let members = renamedBindings |> List.map (asFunction >> Option.get)
        let names = renamedBindings |> List.map (fun (n, _, _, _) -> n)

        // Slots are fresh so that the per-iteration locals can keep the source's
        // parameter names, which is what the member bodies already read.
        let slotNames =
            members
            |> List.map (fun (lambdaArgs, _, _, _) -> lambdaArgs |> List.map (fun a -> fresh ("_" + Name.text a)))

        let loopTargets =
            List.mapi2
                (fun i name slots ->
                    let _, argTypes, _, _ = members[i]

                    { Index = i
                      Names = [ name ]
                      Mandatory = List.zip slots argTypes
                      Keywords = []
                      Rest = None
                      // A `loop` form's members take no dictionaries: they are
                      // local, and a local takes its evidence from the function
                      // it is written inside.
                      Dicts = 0
                      Depth = 0 })
                names
                slotNames

        // A group in tail position of an enclosing loop's member may jump to
        // that loop from its own tail positions, if it is emitted inline: it
        // then runs inside the enclosing loop's `while`, in the same method.
        // A member's parameter of the same name hides an enclosing loop.
        let enclosing =
            if inTail then targets |> List.map (fun t -> { t with Depth = t.Depth + 1 }) else []

        let lowerMembers (outward: LoopTarget list) =
            List.mapi2
                (fun i name slots ->
                    let lambdaArgs, argTypes, retType, lambdaBody = members[i]

                    let visible =
                        outward |> List.filter (fun t -> not (t.Names |> List.exists (fun n -> List.contains n lambdaArgs)))

                    let loweredBody = lowerExpr (loopTargets @ visible) true lambdaBody

                    // With no closure to capture them, the body reads the
                    // slots and needs no copies. The slots then hold the
                    // program's own variables, so they take the source's
                    // names: `PdbNames` shows a `next-pair__12` to a debugger
                    // as `next-pair`, and hides a `_next-pair__12`. The jump
                    // targets above read no slot name, since a loop member
                    // has no keyword parameters.
                    let slots, locals, body =
                        if formsClosure loweredBody then
                            slots, lambdaArgs, loweredBody
                        else
                            let named = lambdaArgs |> List.map (Name.text >> fresh)
                            named, named, renameExpr (List.zip lambdaArgs named |> Map.ofList) loweredBody

                    { LoopName = name
                      Slots = List.zip slots argTypes
                      Locals = locals
                      RetType = retType
                      // Ordinary until `EffectGraph` says otherwise. It decides
                      // per group, having seen the bodies and knowing which C#
                      // member the group lands in — neither of which is
                      // available here.
                      Effect = ESync
                      Body = body })
                names
                slotNames

        // The group's own body is *outside* the loops: entering a loop from here
        // is a call, not a jump, so it keeps the enclosing scope's targets.
        let loweredBody = lowerExpr targets inTail renamedBody

        // A group that is not emitted inline becomes local functions, which
        // cannot jump into the enclosing loop, so it is lowered again without
        // it. Whether a group is inlined does not depend on jumps out of it.
        let loweredMembers =
            let withEnclosing = lowerMembers enclosing

            if enclosing.IsEmpty || isInlinedLoop withEnclosing loweredBody then
                withEnclosing
            else
                lowerMembers []

        let loweredMembers, loweredBody =
            if isInlinedLoop loweredMembers loweredBody then
                splitTupleSlots loweredMembers loweredBody
            else
                loweredMembers, loweredBody

        { expr with
            Node = TLoop(loweredMembers, Some loweredBody) }

// ---------------------------------------------------------------------------
// Declarations
// ---------------------------------------------------------------------------

/// Trait-dictionary parameters are prepended by `Lowering.fs`. They are constant
/// across iterations and a self-call never passes them (a recursive occurrence is
/// bound monomorphically, so it carries no type arguments and picks up no
/// dictionaries), so they are not loop slots.
let private isDictionaryParam (name: Name) = (Name.text name).StartsWith "_dict_"

/// Lowers a function body: `TLoop (_, None)` when it recurs, unchanged otherwise.
let private lowerFunctionBody
    (names: Name list)
    (args: (Name * HMType) list)
    (kwArgs: (Name * HMType * TypedExpr) list)
    (restArg: (Name * HMType) option)
    (retType: HMType)
    (body: TypedExpr)
    : TypedExpr =

    let name = List.head names

    let target =
        { Index = 0
          Names = names
          Mandatory = args |> List.filter (fst >> isDictionaryParam >> not)
          Keywords = kwArgs
          Rest = restArg
          Dicts = args |> List.filter (fst >> isDictionaryParam) |> List.length
          Depth = 0 }

    let lowered = lowerExpr [ target ] true body

    if not (containsRecur lowered) then
        lowered
    else
        let slots = slotsOf target

        // With no closure to capture them, the body reads the parameters and
        // needs no copies. A keyword parameter keeps its copy: `Codegen` may
        // bind it to a local of another name (`renamedKeywordLocals`).
        let locals =
            if kwArgs.IsEmpty && not (formsClosure lowered) then
                slots |> List.map fst
            else
                slots |> List.map (fun (n, _) -> fresh ("_" + Name.text n))

        let toLocals =
            List.zip (slots |> List.map fst) locals
            |> List.filter (fun (slot, local) -> slot <> local)
            |> Map.ofList

        { body with
            Node =
                TLoop(
                    // `TLoop(_, None)` *is* the function's body: a `while` in the
                    // method itself, never a local function. So its colour is
                    // the method's and this field is not read for it.
                    [ { LoopName = name
                        Slots = slots
                        Locals = locals
                        RetType = retType
                        Effect = ESync
                        Body = renameExpr toLocals lowered } ],
                    None
                ) }

/// Which of the group's names are mentioned somewhere that is not a jump.
///
/// `isInlinedLoop` answers *whether* a group stays a local function; this
/// answers *what made it*, which is what a diagnostic needs and what it used to
/// guess. The guess was "it still mentions its own name", which is true of a
/// single self-recursive member and false of a mutually recursive pair — where
/// each member escapes because of the *other*, and a message naming the wrong
/// one sends the reader looking for a use that is not there.
///
/// Empty when the group is inlined, and also when it was refused for a reason
/// that is not a name at all: a group entered by something other than an
/// immediate call to a member has no escaping name to report.
let escapingNames (members: TLoopMember list) (body: TypedExpr) : Name list =
    let names = members |> List.map (fun m -> m.LoopName) |> Set.ofList

    members
    |> List.collect (fun m -> referencedNames m.Body |> Set.intersect names |> Name.sortByText)
    |> List.distinct

/// `aliasFor` supplies the extra name a trait-`impl` method answers to.
let rec private lowerDeclWith (aliasFor: Name -> Name list) (decl: TDecl) : TDecl =
    match decl with
    | TModule(name, decls, r) -> TModule(name, decls |> List.map (lowerDeclWith aliasFor), r)

    | TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods, r) ->
        // A concrete self-call inside an `impl` method was devirtualized by
        // `Lowering.fs`, so the method no longer calls itself under its own name.
        // An inline trait's landing pad is a *static* method rather than one on
        // a singleton, so both spellings have to be recognized.
        let implAlias (methodName: Name) =
            match targetType with
            | TCon _ -> implKey targetType |> Option.map (fun k -> landingPadName kind traitName k methodName) |> Option.toList
            | _ -> []

        TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods |> List.map (lowerDeclWith implAlias), r)

    | TDefun(name, tyArgs, args, kwArgs, restArg, retType, effect, body, r) ->
        let loweredKwArgs = kwArgs |> List.map (fun (n, t, e) -> n, t, lowerExpr [] false e)

        TDefun(
            name,
            tyArgs,
            args,
            loweredKwArgs,
            restArg,
            retType,
            effect,
            lowerFunctionBody (name :: aliasFor name) args loweredKwArgs restArg retType body,
            r
        )

    | TDef(name, value, t, r) -> TDef(name, lowerExpr [] false value, t, r)
    | TDefTuple(names, value, t, r) -> TDefTuple(names, lowerExpr [] false value, t, r)
    | TDefPattern(pattern, value, binders, r) -> TDefPattern(pattern, lowerExpr [] false value, binders, r)
    | TDefMutable(name, value, t, r) -> TDefMutable(name, lowerExpr [] false value, t, r)
    | _ -> decl

let lowerDecl (decl: TDecl) : TDecl = lowerDeclWith (fun _ -> []) decl

let lowerProgram (decls: TDecl list) : TDecl list = List.map lowerDecl decls

// ---------------------------------------------------------------------------
// The promotion assertion
// ---------------------------------------------------------------------------

/// The prefix `(loop ...)` gives the member it generates.
///
/// Checked by name rather than by a flag on the node because the marker has to
/// survive inference, which builds a `TLetRec` of its own from the untyped one.
let loopMemberPrefix = "looplevel"

/// Fails the compile if a generated loop did not become real jumps.
///
/// The `(loop ...)` desugaring emits a shape that is a loop *by construction* —
/// one self-recursive member whose every exit is a tail call. But promotion is a
/// silent optimization: when it declines, the result is still correct, just a
/// closure and a real call per iteration, which shows up as a stack overflow in
/// somebody's program rather than as a failure here. A desugaring bug should
/// break the test suite instead.
///
/// Reaching `TLoop` is *not* the property worth checking: `lowerLetRec` emits
/// one whenever the members are function-shaped, whether or not any call was in
/// tail position. What matters is that no reference to the loop's own name
/// survives in its body — every one should have become a `TRecur`, and any that
/// is left is a call.
let assertLoopsPromoted (decls: TDecl list) : unit =
    let rec mentions (name: Name) (e: TypedExpr) =
        match e.Node with
        | TIdent(n, _) when n = name -> true
        | _ -> TypeVisitor.existsChild (mentions name) e

    let rec checkExpr (e: TypedExpr) =
        match e.Node with
        | TLetRec(bindings, _) ->
            for (name, _, _, _) in bindings do
                if (Name.text name).StartsWith loopMemberPrefix then
                    failwithf
                        $"Internal error at %s{Lexer.formatPos e.Range}: a (loop ...) was left as a recursive binding rather than becoming a loop. Correct, but it allocates a closure per level entry and cannot iterate deeply. This is a bug in the loop desugaring, not in this program."

            TypeVisitor.iterChildren checkExpr e

        | TLoop(members, _) ->
            for m in members do
                if (Name.text m.LoopName).StartsWith loopMemberPrefix && mentions m.LoopName m.Body then
                    failwithf
                        $"Internal error at %s{Lexer.formatPos e.Range}: a (loop ...) still calls itself by name instead of jumping, so its recursive edge was not in tail position. This is a bug in the loop desugaring, not in this program."

            TypeVisitor.iterChildren checkExpr e

        | _ -> TypeVisitor.iterChildren checkExpr e

    decls
    |> List.iter (fun d ->
        TypeVisitor.mapDecl
            (fun e ->
                checkExpr e
                e)
            d
        |> ignore)

// ---------------------------------------------------------------------------
// Escapes out of a loop that stayed a function
// ---------------------------------------------------------------------------

/// Refuses a `with-return` escape that would have to leave a loop group the
/// emitter gives local functions of its own.
///
/// `Hygiene.checkEscapeUses` lets an escape cross a named `let` or a `(loop
/// ...)`, because such a group is entered by an immediate call to one of its
/// members, which is the shape that becomes a `while` in the enclosing method,
/// where the escape is a `goto`. Whether it does become one is decided here, by
/// `isInlinedLoop`: a member that calls itself other than in tail position, or
/// is used as a value, stays a C# local function. An escape in it would be a
/// `return` from that function, which leaves one call of it and not the block,
/// so it is refused as an escape out of a lambda is.
///
/// One error for each declaration: the first escape found in it.
let checkEscapesFromFunctions (decls: TDecl list) : unit =
    let rec refuseIn (m: TLoopMember) (labels: Set<Name>) (e: TypedExpr) =
        match e.Node with
        | TWithReturn(label, inner) -> refuseIn m (Set.add label labels) inner
        | TReturn(label, _) when not (labels.Contains label) ->
            failwithf
                $"Syntax error at %s{Lexer.formatPos e.Range}: this escape cannot leave `%s{Name.text m.LoopName}`. `%s{Name.text m.LoopName}` calls itself other than in tail position, or is used as a value, so it is a function of its own and not a loop, and the escape would return from one call of it rather than from its `with-return`. Make every call to `%s{Name.text m.LoopName}` a tail call, or have it return a Result."
        | _ -> TypeVisitor.iterChildren (refuseIn m labels) e

    let rec walk (e: TypedExpr) =
        match e.Node with
        | TLoop(members, Some body) when not (isInlinedLoop members body) ->
            for m in members do
                refuseIn m Set.empty m.Body

            TypeVisitor.iterChildren walk e
        | _ -> TypeVisitor.iterChildren walk e

    decls
    |> List.iter (fun d ->
        Diagnostics.recover "loop" (Some(tdeclRange d)) () (fun () ->
            TypeVisitor.mapDecl
                (fun e ->
                    walk e
                    e)
                d
            |> ignore))
