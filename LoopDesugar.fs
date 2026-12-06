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

module Bjolang.LoopDesugar

open Lexer
open Bjolang.Ast
open Bjolang.Hygiene

/// One clause of a `(loop ...)`, still unparsed.
///
/// The clause list is flat and there is no body position: every clause carries
/// its own condition, and iteration order is clause order.
///
/// Which is also why `:for`, `:with` and `:let` bind **sequentially** and stay
/// that way now that `let`'s bindings are simultaneous. A clause list is an
/// explicitly ordered thing, and an inner level's sequence is normally written
/// in terms of the outer level's variable — `(:for row rows) (:for cell row)` —
/// so a simultaneous reading would forbid the ordinary nested loop rather than
/// merely change what it means.
type private LoopClause =
    | LFor of SExpr * SExpr * Range
    /// `(:with pat start [update [end]])`. A loop variable that carries its own
    /// state instead of drawing it from a cursor — the general case of a
    /// sequence whose state *is* the value.
    ///
    /// Structurally it is a `:for` in every respect that matters: it belongs to
    /// a level, it advances in lockstep with that level's cursors, and its `end`
    /// is one of the level's termination tests. The only difference is where the
    /// value comes from.
    ///
    /// `update` absent is a loop-invariant binding, and contributes no override
    /// to the jump rather than a self-assignment. `end` absent is a `:with` that
    /// never ends the level on its own, and contributes no test rather than a
    /// folded constant.
    | LWith of SExpr * SExpr * SExpr option * SExpr option * Range
    /// `(:while test)` and `(:until test)`. A driver that binds nothing: it
    /// belongs to a level as a `:for` does, and its test is one of the level's
    /// termination tests. `true` is `:until`, which ends the level when the
    /// test holds.
    | LTestDriver of SExpr * bool * Range
    /// `(:as pat expr)`: a binding of the driver group, evaluated each step
    /// after the drivers before it, which the tests and drivers after it and
    /// the level's clauses read. It does not end the group, as a `:let` does.
    | LAs of SExpr * SExpr * Range
    | LLet of SExpr * SExpr * Range
    /// `(:when-let pat expr)` and `(:finish-let pat expr)`. A `:let` whose
    /// pattern is allowed to fail, and which says where the failure goes: the
    /// next iteration of this level, or the finish block.
    ///
    /// The two edges are separate clauses rather than one with a modifier
    /// because neither is the default. A `chan-recv` that answers `None`
    /// answers it forever, so a skip where a break was meant is a loop that
    /// spins rather than one that stops.
    ///
    /// `true` is the breaking one.
    | LRefutableLet of SExpr * SExpr * bool * Range
    | LDo of SExpr list * Range
    | LWhen of SExpr * Range
    /// The bare `(:subloop)`, which only separates two groups of drivers so
    /// that the second opens a level.
    | LSubloop of Range
    /// `(:subloop clause ... [=> (name expr)])`. A nested loop that runs each
    /// time its level reaches it, with its own accumulators, and whose
    /// accumulators — or `name` — are bound for the clauses after it.
    | LSubloopForm of LoopClause list * (Name * SExpr) option * Range
    /// `(:finish-subloop test)`: ends the nearest `:subloop` form normally.
    | LFinishSubloop of SExpr * Range
    /// `(:abandon-subloop test)`: drops the nearest `:subloop` form and goes to
    /// the next iteration of the level that holds it.
    | LAbandonSubloop of SExpr * Range
    /// `(:acc name (collector args...) #:when cond)`. The `#:when` is a clause
    /// modifier the loop form intercepts, never something the collector sees: it
    /// mentions loop variables, and construction arguments are hoisted out of
    /// the loop entirely.
    ///
    /// The name may be left out — `(:acc (listing x))` — in which case one is
    /// invented. A loop that never mentions its accumulator again has nothing to
    /// name: the value leaves through the finish block, which reads the slots
    /// rather than the source. An invented name is a gensym, so such an
    /// accumulator is exactly the one that cannot be read back: not by a later
    /// clause, not by `=>`, and not by a named loop's `#:name` override.
    | LAcc of Name option * SExpr * SExpr option * Range
    /// `(:finish test [value])`. Ends the whole loop when the test holds, before
    /// the rest of the iteration runs. Without a value it routes through the
    /// finish block like every other exit; with one, the value is the loop's
    /// result and the finish block does not run.
    | LFinish of SExpr * SExpr option * Range
    /// `(:abandon test)`. Ends the current level and resumes the enclosing
    /// level's next iteration — the same edge inner exhaustion takes. The
    /// string is the keyword as written, for the error at the outermost level.
    | LAbandon of SExpr * Name * Range
    /// Ends the loop *after* the current iteration completes.
    ///
    /// Not a mechanism of its own: it is a `:finish` on a hidden accumulator
    /// holding the previous iteration's verdict, and the two sit at the position
    /// `:final` occupied with the finish first. An accumulator slot read at the
    /// top of iteration N holds what was written at the end of N-1, which is
    /// exactly "finish this one, then stop". Reversed, the finish would read the
    /// value written this iteration and `:final` would collapse into `:finish`.
    | LFinal of SExpr * Range

/// An accumulator's slot, after its collector form has been split.
type private AccSlot =
    { /// Prologue binding holding the collector value.
      Collector: Name
      /// The slot's name. A user accumulator keeps the name it was declared
      /// with — it is in scope through the loop, and each `:acc` rebinds it, so
      /// a later clause reads the value as of its own position.
      Name: Name
      CollectorExpr: Expr
      StepForm: SExpr
      Modifier: SExpr option
      /// `:final`'s accumulator, which is not the author's and must not appear
      /// in the finish block's result.
      Hidden: bool
      /// Whether the name above is the author's. A gensym otherwise — `:final`'s
      /// slot and an `:acc` that gave no name — and then nothing in the source
      /// can spell it, so a `#:name` override must not offer it either.
      Named: bool
      /// The level whose body steps it. Every accumulator is a slot on *every*
      /// member — they are hoisted — but only one level runs its step.
      Level: int
      Range: Range }

/// One driver of a level, in clause order: an index into the level's `:for`s
/// or `:with`s, or a `:while`/`:until` test.
type private Driver =
    | DFor of int
    | DWith of int
    /// The test, whether it is `:until`, and how many of the level's `:for`s
    /// come before it.
    | DTest of SExpr * bool * int * Range
    /// An `(:as pat expr)`, and how many of the level's `:for`s come before it.
    | DAs of SExpr * SExpr * int * Range

/// Where a group of loop members sits. The group of a `(loop ...)` has nothing
/// around it. A `:subloop` form is one of:
///
/// - `Nested`: a loop of its own, in value position in the level holding it.
///   The clauses after it follow it in that level's member.
/// - Else its level 0 joins the group of the level holding the form, so that
///   `:abandon-subloop`, `:finish` and the resume after the form are jumps to
///   members of that group.
///
/// The form's inner levels are loops nested in its level 0, as a loop's are.
type private GroupCtx =
    { /// Slots every member of the group carries ahead of its own: the slots of
      /// the level holding the form, and the names bound before the form in
      /// that level's iteration. Every member is a separate function, so these
      /// are how the form's clauses see them and how they are handed back.
      /// A `Nested` form refuses these names but does not carry them.
      Carried: Name list
      /// The form is a loop of its own, in value position in the level holding
      /// it, and its finish gives the exports as its value. Only for a form
      /// for which `staysInGroup` is false.
      Nested: bool
      /// `:finish` without a value: the enclosing loop's finish. `None` for a
      /// `(loop ...)`, whose own finish it is.
      OuterFinish: (Map<Name, Name> -> Range -> Expr) option
      /// `:abandon-subloop`: the next iteration of the level holding the form.
      AbandonSubloop: (Range -> Expr) option
      /// The member running the clauses after the form, on the exports.
      Resume: (Range -> Expr) option
      /// The form's `=> (name expr)`.
      Export: (Name * SExpr) option
      /// The enclosing loop's cursors that are live while the form runs, as
      /// (sequence, cursor) pairs. A yield inside the form names them in its
      /// member's `loopends`, see `levelMembers`.
      Live: (Name * Name) list
      /// The guard of every cursor of the loop, outer levels first, as
      /// `guardOf` makes it. One collection for the loop and all its
      /// `:subloop` forms, so that `desugarLoop` binds and cleans every cell.
      Guards: ResizeArray<Name * Name * Name * Name> }

/// A group's members, its entering expression, and the bindings to hoist ahead
/// of the whole loop.
type private GroupResult =
    { Members: (Name * bool * DefunArg list * FType option * Expr) list
      Entry: Expr
      Hoisted: (Name * Expr * Range) list }

/// The names a `:subloop` form binds for the clauses after it: `name` of its
/// `=> (name expr)`, or else every accumulator it names.
let private subloopExports (clauses: LoopClause list) (export: (Name * SExpr) option) : Name list =
    match export with
    | Some(name, _) -> [ name ]
    | None ->
        clauses
        |> List.choose (function
            | LAcc(Some n, _, _, _) -> Some n
            | _ -> None)

/// A `(loop ...)` clause's own range, for diagnostics.
let private loopClauseRange (c: LoopClause) : Range =
    match c with
    | LFor(_, _, r)
    | LWith(_, _, _, _, r)
    | LTestDriver(_, _, r)
    | LAs(_, _, r)
    | LLet(_, _, r)
    | LRefutableLet(_, _, _, r)
    | LDo(_, r)
    | LWhen(_, r)
    | LSubloop r
    | LSubloopForm(_, _, r)
    | LFinishSubloop(_, r)
    | LAbandonSubloop(_, r)
    | LAcc(_, _, _, r)
    | LFinish(_, _, r)
    | LAbandon(_, _, r)
    | LFinal(_, r) -> r

/// Every symbol in a form, at any depth. Over-approximates the names it reads,
/// which is enough to decide what to bind around it.
let rec private sexprSymbols (s: SExpr) : Set<Name> =
    match s with
    | SAtom { Token = Symbol n } -> Set.singleton n
    | SAtom _ -> Set.empty
    | SList(items, _) -> items |> List.map sexprSymbols |> Set.unionMany

/// Whether a `:subloop` form must stay in the group of the level holding it.
/// Returns true for a form that has:
/// - a `:finish`, `:final` or stopping `:finish-let`, also in a form nested
///   in it, which ends the whole loop;
/// - its own `:abandon-subloop`, which goes on with the level holding it;
/// - a `yield`, also in a form nested in it. `SeqFusion` splices a consumer
///   in at a yield in a level's member, and not in a loop in value position.
let private staysInGroup (clauses: LoopClause list) : bool =
    let rec endsLoop (cls: LoopClause list) =
        cls
        |> List.exists (function
            | LFinish _
            | LFinal _
            | LRefutableLet(_, _, true, _) -> true
            | LSubloopForm(inner, _, _) -> endsLoop inner
            | _ -> false)

    let mentions (f: SExpr) =
        let names = sexprSymbols f
        Set.contains (Name.ofString "yield") names || Set.contains (Name.ofString "yield-from") names

    let rec yields (cls: LoopClause list) =
        cls
        |> List.exists (function
            | LDo(es, _) -> es |> List.exists mentions
            | LLet(_, v, _)
            | LRefutableLet(_, v, _, _) -> mentions v
            | LSubloopForm(inner, _, _) -> yields inner
            | _ -> false)

    endsLoop clauses
    || yields clauses
    || clauses
       |> List.exists (function
           | LAbandonSubloop _ -> true
           | _ -> false)

// ---------------------------------------------------------------------------
// The guard that ends live cursors when the loop is left abnormally
// ---------------------------------------------------------------------------

/// `prefix` with the gensym suffix of `cursor`, or a fresh name if source
/// wrote that one. See `guardOf`.
let private guardName (cursor: Name) (prefix: string) : Name =
    let cursor = Name.text cursor

    let suffix =
        match cursor.LastIndexOf "__" with
        | -1 -> "__" + cursor
        | i -> cursor.Substring i

    let n = Name.ofString (prefix + suffix)
    if Gensym.isWritten n then Gensym.fresh prefix else n

/// The guard of one cursor: (cursor, cell, sequence binder, cursor binder).
/// The cell holds `(Some (Tuple seq cursor))` while the cursor is live, and
/// `None` before it starts and after it is ended or exhausted. The two binders
/// are the names the cleanup binds the cell's contents to.
///
/// The names are made from the cursor's own gensym suffix, not with
/// `Gensym.fresh`. Thus a loop whose guard `Simplify` removes has the same
/// gensym numbers as before, and gives the same C#.
let private guardOf (cursor: Name) : Name * Name * Name * Name =
    cursor, guardName cursor "looplive", guardName cursor "looplivseq", guardName cursor "looplivcur"

/// `name` without every `__N` suffix. Later passes rename a binder by adding
/// one.
let rec private rootName (name: string) : string =
    let stripped = Gensym.baseName name
    if stripped = name then name else rootName stripped

/// Whether `name` is a guard cell that `guardLoop` binds.
let isGuardCell (name: Name) : bool = rootName (Name.text name) = "looplive"

/// Whether `name` is the cell of a guard that says its loop is stopped at a
/// yield. See `guardLoop`.
let isYieldFlag (name: Name) : bool = rootName (Name.text name) = "loopatyield"

/// Whether `expr` yields to the sequence that holds it: a yield outside any
/// nested `seq` or lambda.
let rec private yieldsIn (expr: Expr) : bool =
    match expr with
    | EYield _
    | EYieldFrom _ -> true
    | ESeq _
    | EFun _ -> false
    | _ -> exprChildren expr |> List.exists yieldsIn

/// The size of `expr` in nodes, without the nodes of loop guards. Inlining
/// limits are measured with this, so that a guard that `Simplify` later
/// removes does not change what is inlined.
let rec guardFreeSize (expr: Expr) : int =
    match expr with
    | ELetMutable(n, _, _, body, _) when isGuardCell n || isYieldFlag n ->
        match body with
        | ETryFinally(inner, _, _) -> guardFreeSize inner
        | _ -> guardFreeSize body
    | ELet((Name.Is "_"), _, _, _, ESet(n, _, _), rest, _) when isGuardCell n -> guardFreeSize rest
    | _ -> 1 + (exprChildren expr |> List.sumBy guardFreeSize)

/// Wraps a loop in the guard of its cursors: a `try` whose `finally` ends
/// each cursor that its cell shows as live, inner levels first.
///
/// - A normal exit has set every cell to `None`, so the `finally` ends only
///   cursors that an exception or a non-local exit (such as `ret`) left
///   behind. It calls `iterable-cleanup` on them.
/// - The cells are bound outside the `try`, so that the loop's members can
///   write them and the `finally` can read them.
/// - A loop that yields has one more cell, its yield flag (`isYieldFlag`).
///   `Simplify.markYields` sets it around each yield in the `try`. A consumer
///   that stops at a yield disposes the sequence, which runs the `finally`
///   there. The `finally` then calls `iterable-end`, unless the consumer
///   disposes because an exception left it (`seq-stopped-at-yield?`).
///
/// `Simplify` removes the guard again where every call in the `finally` is a
/// no-op, which is the case for every library iterable except `Seq`.
let private guardLoop (guards: (Name * Name * Name * Name) list) (loop: Expr) (r: Range) : Expr =
    if guards.IsEmpty then
        loop
    else
        let noop = EWhen(EBool(false, r), ETuple([], r), false, r)

        let endIfLive (method: Name) (_, cell, s, c) =
            EMatch(
                EIdent(cell, r),
                [ PConstruct(Name.ofString "Some", [ PTuple([ PIdent(s, r); PIdent(c, r) ], r) ], r),
                  None,
                  EApp(EResolved(method, r), [ EIdent(s, r); EIdent(c, r) ], r)
                  PConstruct(Name.ofString "None", [], r), None, noop ],
                r
            )

        let ending (method: Name) =
            match List.rev guards |> List.map (endIfLive method) with
            | [] -> noop
            | ends -> List.reduceBack (fun e acc -> ELet(Name.ofString "_", false, [], None, e, acc, r)) ends

        let guarded =
            if yieldsIn loop then
                let (cursor, _, _, _) = List.head guards
                let flag = guardName cursor "loopatyield"
                let stopped = EApp(EResolved(Name.ofString "seq-stopped-at-yield?", r), [ EIdent(flag, r) ], r)
                let cleanup = EIf(stopped, ending (Name.ofString "iterable-end"), ending (Name.ofString "iterable-cleanup"), r)
                ELetMutable(flag, None, EBool(false, r), ETryFinally(loop, cleanup, r), r)
            else
                ETryFinally(loop, ending (Name.ofString "iterable-cleanup"), r)

        List.foldBack
            (fun (_, cell, _, _) acc -> ELetMutable(cell, None, EResolved(Name.ofString "None", r), acc, r))
            guards
            guarded

// ---------------------------------------------------------------------------
// n-ary arithmetic and comparison
// ---------------------------------------------------------------------------

/// The `Resolve` of each clause-macro expansion read for the loop being
/// desugared. A clause macro's clauses are parsed one by one in `buildGroup`,
/// not as one form, so each expansion's rules for its free names (a helper
/// its module exports, a trait method) are applied to the finished loop
/// instead. `desugarLoop` saves the list and puts it back, since a clause's
/// expression may hold another loop.
let private clauseResolves = Compilation.Per<(Set<Name> -> Expr -> Expr) list>((fun () -> []))

/// Whether a clause is a driver: one that belongs to a level's driver group.
let private isDriverForm (s: SExpr) =
    match s with
    | SList(SAtom { Token = Keyword((Name.Is "for") | (Name.Is "with") | (Name.Is "while") | (Name.Is "until") | (Name.Is "as")) } :: _, _) -> true
    | _ -> false

/// The clauses of one expansion: a `(begin ...)` spliced, nested ones too, and
/// any other form as one clause. A `begin` a template wrote arrives renamed.
let rec private spliceBegin (s: SExpr) : SExpr list =
    match s with
    | SList(SAtom { Token = Symbol h } :: inner, _) when Name.text (headName h) = "begin" -> List.collect spliceBegin inner
    | other -> [ other ]

/// Whether a clause is `(:prologue pat expr)`, which only a clause macro answers.
let private isPrologueForm (s: SExpr) =
    match s with
    | SList(SAtom { Token = Keyword (Name.Is "prologue") } :: _, _) -> true
    | _ -> false

/// A prologue binding as the `:let` that makes it, where a `:let` runs once for
/// each entry of the level after it.
let private prologueAsLet (s: SExpr) : SExpr =
    match s with
    | SList([ SAtom({ Token = Keyword (Name.Is "prologue") } as k); pat; value ], r) ->
        SList([ SAtom { k with Token = Keyword (Name.ofString "let") }; pat; value ], r)
    | other ->
        failwithf $"Invalid (:prologue ...) at %s{Lexer.formatPos (getRange other)}. Expected: (:prologue pattern expr)"

/// A loop clause a macro is to be asked about: the `:for` of a clause macro,
/// or the `:acc` of a collector macro.
type private MacroClause =
    | ForClause of Expansion
    | AccClause of Expansion

/// Expands the clause macros of a clause list, and places what they give.
///
/// A `(:for pat (head ...))` whose `head` is a clause macro (`def/loop-clause`) is
/// replaced by the clauses its transformer answers, expanded again until none
/// is left. Those clauses are not all put where the macro clause was: its
/// drivers are, so that they step with the drivers beside it, and the clauses
/// from its first non-driver on are moved, as written, to the end of the
/// driver group the macro clause stands in. A non-driver at the macro's place
/// would end the group, and a driver written after the macro clause would open
/// a level instead of stepping with it. Several macros' moved clauses follow
/// each other in the order the macros were written, before the clause that
/// ends the group.
///
/// So the moved clauses may not open a level themselves: a driver or a bare
/// `(:subloop)` among them would put the user's clauses after it in a level of
/// the macro's, in which the drivers beside the macro no longer step once per
/// element. A `(:subloop ...)` form is allowed: it runs where it stands.
///
/// A macro's `(:prologue pat expr)` clauses, in the order written, nested
/// macros' included, bind what its drivers start from: they run once each time
/// the level is entered, before the drivers of the group start. For a group
/// with a clause before it, that is a `:let` just before the group's first
/// driver, which the level above runs once for each entry. For the first group
/// of the list there is no clause before it, and its prologue is answered
/// instead: `desugarLoop` binds it before the loop, and a `(:subloop ...)`
/// form's is put before the form.
///
/// A collector macro (`def/acc-clause`), at the head of the collector in
/// `(:acc [acc] (head ...) [#:when cond])`, is replaced by the clauses it
/// returns, all of them where the `:acc` was and in that order. An
/// `:acc` is not a driver and stands in no driver group, so the clauses may
/// not be drivers, a bare `(:subloop)` or a `(:prologue ...)`.
///
/// `inExpansion` is for a macro's own clauses: every prologue among them, the
/// nested macros' too, is answered as the macro's, wherever it stands.
let rec private placeClauses (inExpansion: bool) (forms: SExpr list) : SExpr list * SExpr list =
    let out = ResizeArray<SExpr>()
    let moved = ResizeArray<SExpr>()
    // The prologue of the group being read, and where in `out` its first
    // driver is.
    let groupPrologue = ResizeArray<SExpr>()
    let mutable groupStart: int option = None
    // What is answered: the first group's prologue, or, in an expansion, all.
    let answered = ResizeArray<SExpr>()

    let startGroup () =
        if groupStart.IsNone then
            groupStart <- Some out.Count

    let flush () =
        out.AddRange moved
        moved.Clear()

        if groupPrologue.Count > 0 then
            match groupStart with
            | Some k when k > 0 -> out.InsertRange(k, groupPrologue |> Seq.map prologueAsLet |> List.ofSeq)
            | _ -> answered.AddRange groupPrologue

            groupPrologue.Clear()

        groupStart <- None

    let macroName (form: SExpr) =
        match form with
        | SList([ _; _; SList(SAtom { Token = Symbol h } :: _, _) ], _) -> headName h
        | _ -> Name.ofString "?"

    let accMacroName (form: SExpr) =
        match form with
        | SList(_ :: SAtom { Token = Symbol _ } :: SList(SAtom { Token = Symbol h } :: _, _) :: _, _)
        | SList(_ :: SList(SAtom { Token = Symbol h } :: _, _) :: _, _) -> headName h
        | _ -> Name.ofString "?"

    for form in forms do
        let expansion =
            match form with
            | SList([ SAtom { Token = Keyword (Name.Is "for") }; _; SList(SAtom { Token = Symbol _ } :: _, _) ], _) ->
                clauseExpandHook form |> Option.map ForClause
            | SList(SAtom { Token = Keyword (Name.Is "acc") } :: _, _) -> accExpandHook form |> Option.map AccClause
            | _ -> None

        // Each kind is asked in its own clause only. One in the other's would
        // read as a call to its transformer, and fail later as a type error.
        if expansion.IsNone then
            match form with
            | SList([ SAtom { Token = Keyword (Name.Is "for") }; _; SList(SAtom { Token = Symbol h } :: _, _) ], r) when isAccMacroName h ->
                failwithf
                    $"'%s{Name.text (headName h)}' at %s{Lexer.formatPos r} is a collector macro, and goes in an (:acc ...): (:acc name (%s{Name.text (headName h)} ...))."
            | SList(SAtom { Token = Keyword (Name.Is "acc") } :: _, r) when (accMacroName form) <> (Name.ofString "?") && isClauseMacroName (accMacroName form) ->
                failwithf
                    $"'%s{Name.text (accMacroName form)}' at %s{Lexer.formatPos r} is a clause macro, and goes in a (:for ...): (:for x (%s{Name.text (accMacroName form)} ...))."
            | _ -> ()

        match expansion with
        | Some(AccClause expansion) ->
            clauseResolves.Value <- expansion.Resolve :: clauseResolves.Value
            let prologue, placed = placeClauses true (spliceBegin expansion.Form)

            let misplaced =
                placed
                |> List.exists (fun c ->
                    isDriverForm c
                    || (match c with
                        | SList([ SAtom { Token = Keyword (Name.Is "subloop") } ], _) -> true
                        | _ -> false))

            if misplaced || not prologue.IsEmpty then
                failwithf
                    $"The collector macro '%s{Name.text (accMacroName form)}' at %s{Lexer.formatPos (getRange form)} returns a driver, a (:subloop) or a (:prologue ...). Its clauses go where the (:acc ...) was, which is in no driver group: a collector macro returns accumulators and the clauses that act on them, such as (:let ...), (:when ...) and (:finish ...)."

            flush ()
            out.AddRange placed
        | Some(ForClause expansion) ->
            clauseResolves.Value <- expansion.Resolve :: clauseResolves.Value
            let prologue, placed = placeClauses true (spliceBegin expansion.Form)
            let drivers = placed |> List.takeWhile isDriverForm
            let rest = placed |> List.skipWhile isDriverForm

            let opensLevel =
                rest
                |> List.tryFind (fun c ->
                    isDriverForm c
                    || (match c with
                        | SList([ SAtom { Token = Keyword (Name.Is "subloop") } ], _) -> true
                        | _ -> false))

            match opensLevel with
            | Some _ ->
                failwithf
                    $"The clause macro '%s{Name.text (macroName form)}' at %s{Lexer.formatPos (getRange form)} answers a driver or a (:subloop) after a clause that is not a driver. That would open a level of the loop inside the level the macro stands in, and the drivers beside the macro would no longer step once for each of its elements. A clause macro's drivers come first, and its other clauses after them; for a nested loop, answer a (:subloop ...) form."
            | None -> ()

            startGroup ()

            if inExpansion then answered.AddRange prologue else groupPrologue.AddRange prologue

            out.AddRange drivers
            moved.AddRange rest
        | None ->
            match form with
            | f when isPrologueForm f ->
                if not inExpansion then
                    failwithf
                        $"(:prologue ...) at %s{Lexer.formatPos (getRange f)} is for a clause macro to answer: it binds what the macro's drivers start from. In a loop, write a (:let ...) before the drivers, or a def before the loop."

                prologueAsLet f |> ignore
                answered.Add f
            // A `(:subloop ...)` form's clauses are placed here, so that the
            // prologue of its first group can go before it, where it runs once
            // for each run of the form.
            | SList((SAtom { Token = Keyword (Name.Is "subloop") } as head) :: (_ :: _ as inner), r) ->
                flush ()
                let isArrow = function SAtom { Token = Symbol (Name.Is "=>") } -> true | _ -> false

                let clauses, export =
                    match inner |> List.tryFindIndex isArrow with
                    | Some i -> List.take i inner, List.skip i inner
                    | None -> inner, []

                let prologue, placed = placeClauses false clauses

                if inExpansion then answered.AddRange prologue else out.AddRange(prologue |> List.map prologueAsLet)

                out.Add(SList(head :: placed @ export, r))
            | f when isDriverForm f ->
                startGroup ()
                out.Add f
            | f ->
                flush ()
                out.Add f

    flush ()
    List.ofSeq answered, List.ofSeq out

/// Whether `(loop ...)` is the loop facility rather than a call to something
/// named `loop`.
///
/// `(let loop ((i 0)) ... (loop (+ i 1)))` is how every named `let` in the
/// language recurses, so the head symbol cannot be claimed outright. A clause is
/// a keyword-headed list and an argument expression is not, which tells the two
/// apart without reserving the name.
let rec internal isLoopForm (args: SExpr list) : bool =
    match args with
    | SList(SAtom { Token = Keyword _ } :: _, _) :: _ -> true
    // A named loop puts its name first, so the clause is one further along.
    // `(loop f (g 1))` — a call to a named `let` taking a function and an
    // argument — still is not one, because `(g 1)` is not keyword-headed.
    | SAtom { Token = Symbol _ } :: SList(SAtom { Token = Keyword _ } :: _, _) :: _ -> true
    | _ -> false

/// An `:acc` clause's trailing `#:when`, which both spellings of the clause
/// take and neither requires.
and private accModifier (rest: SExpr list) (r: Range) : SExpr option =
    match rest with
    | [] -> None
    | [ SAtom { Token = Keyword (Name.Is "when") }; cond ] -> Some cond
    | _ ->
        failwithf
            $"Invalid (:acc ...) at %s{Lexer.formatPos r}. Expected: (:acc [name] (collector ...) [#:when cond])"

/// Reads one clause. Nothing is desugared here.
and private parseLoopClause (s: SExpr) : LoopClause =
    match s with
    | SList(SAtom { Token = Keyword (Name.Is "for") } :: rest, r) ->
        match rest with
        | [ pat; sequence ] -> LFor(pat, sequence, r)
        | _ -> failwithf $"Invalid (:for ...) at %s{Lexer.formatPos r}. Expected: (:for pattern sequence)"

    // Two expressions is a loop-invariant binding, three the usual recurrence,
    // four one that ends the level on its own. Nothing is optional in the
    // middle: an omitted `update` with a given `end` would have to be spelled,
    // and there is no spelling worth inventing for it — write `var` and mean it.
    | SList(SAtom { Token = Keyword (Name.Is "with") } :: rest, r) ->
        match rest with
        | [ pat; start ] -> LWith(pat, start, None, None, r)
        | [ pat; start; update ] -> LWith(pat, start, Some update, None, r)
        | [ pat; start; update; endCond ] -> LWith(pat, start, Some update, Some endCond, r)
        | _ ->
            failwithf
                $"Invalid (:with ...) at %s{Lexer.formatPos r}. Expected: (:with pattern start [update [end]])"

    | SList(SAtom { Token = Keyword((Name.Is "while") | (Name.Is "until") as k) } :: rest, r) ->
        match rest with
        | [ test ] -> LTestDriver(test, (Name.text k = "until"), r)
        | _ -> failwithf $"Invalid (:%s{Name.text k} ...) at %s{Lexer.formatPos r}. Expected: (:%s{Name.text k} test)"

    | SList(SAtom { Token = Keyword (Name.Is "as") } :: rest, r) ->
        match rest with
        | [ pat; value ] -> LAs(pat, value, r)
        | _ -> failwithf $"Invalid (:as ...) at %s{Lexer.formatPos r}. Expected: (:as pattern expr)"

    | SList(SAtom { Token = Keyword (Name.Is "let") } :: rest, r) ->
        match rest with
        | [ pat; value ] -> LLet(pat, value, r)
        | _ -> failwithf $"Invalid (:let ...) at %s{Lexer.formatPos r}. Expected: (:let pattern expr)"

    | SList(SAtom { Token = Keyword (Name.Is "when-let") } :: rest, r) ->
        match rest with
        | [ pat; value ] -> LRefutableLet(pat, value, false, r)
        | _ -> failwithf $"Invalid (:when-let ...) at %s{Lexer.formatPos r}. Expected: (:when-let pattern expr)"

    | SList(SAtom { Token = Keyword((Name.Is "finish-let") | (Name.Is "break-let") as k) } :: rest, r) ->
        if Name.text k = "break-let" then
            Diagnostics.warn $"`:break-let` at %s{Lexer.formatPos r} is deprecated, use `:finish-let`."

        match rest with
        | [ pat; value ] -> LRefutableLet(pat, value, true, r)
        | _ -> failwithf $"Invalid (:%s{Name.text k} ...) at %s{Lexer.formatPos r}. Expected: (:%s{Name.text k} pattern expr)"

    | SList(SAtom { Token = Keyword (Name.Is "do") } :: rest, r) ->
        if rest.IsEmpty then
            failwithf $"Invalid (:do ...) at %s{Lexer.formatPos r}. Expected: (:do expr ...)"

        LDo(rest, r)

    | SList(SAtom { Token = Keyword (Name.Is "when") } :: rest, r) ->
        match rest with
        | [ cond ] -> LWhen(cond, r)
        | _ -> failwithf $"Invalid (:when ...) at %s{Lexer.formatPos r}. Expected: (:when cond)"

    | SList([ SAtom { Token = Keyword (Name.Is "subloop") } ], r) -> LSubloop r

    | SList(SAtom { Token = Keyword (Name.Is "subloop") } :: forms, r) ->
        let isArrow =
            function
            | SAtom { Token = Symbol (Name.Is "=>") } -> true
            | _ -> false

        let clauseForms, export =
            match forms |> List.tryFindIndex isArrow with
            | None -> forms, None
            | Some i when i = forms.Length - 2 ->
                match List.last forms with
                | SList([ SAtom { Token = Symbol name }; expr ], _) -> List.take i forms, Some(name, expr)
                | other ->
                    failwithf
                        $"'=>' in a (:subloop ...) at %s{Lexer.formatPos (getRange other)} must be followed by (name expr): the name the clauses after the form see, and the expression it is bound to."
            | Some i ->
                failwithf
                    $"'=>' in a (:subloop ...) at %s{Lexer.formatPos (getRange forms[i])} must be followed by exactly one (name expr), at the end of the form."

        if clauseForms.IsEmpty then
            failwithf $"Invalid (:subloop ...) at %s{Lexer.formatPos r}: it has no clauses."

        // Placed already, with the loop's clauses: see `placeClauses`.
        let clauses = expandUntilCancelled clauseForms |> List.map parseLoopClause

        if clauses |> List.exists (function LFinal _ -> true | _ -> false) then
            let fr = clauses |> List.pick (function LFinal(_, fr) -> Some fr | _ -> None)
            failwithf
                $"(:final ...) at %s{Lexer.formatPos fr} is not supported inside a (:subloop ...) form. Use (:finish-subloop test) to end the form, or (:finish test) to end the whole loop."

        LSubloopForm(clauses, export, r)

    | SList(SAtom { Token = Keyword((Name.Is "finish-subloop") | (Name.Is "abandon-subloop") as k) } :: rest, r) ->
        match rest with
        | [ cond ] when Name.text k = "finish-subloop" -> LFinishSubloop(cond, r)
        | [ cond ] -> LAbandonSubloop(cond, r)
        | _ -> failwithf $"Invalid (:%s{Name.text k} ...) at %s{Lexer.formatPos r}. Expected: (:%s{Name.text k} test)"

    | SList(SAtom { Token = Keyword((Name.Is "abandon") | (Name.Is "end-subloop-if") as k) } :: rest, r) ->
        if Name.text k = "end-subloop-if" then
            Diagnostics.warn $"`:end-subloop-if` at %s{Lexer.formatPos r} is deprecated, use `:abandon`."

        match rest with
        | [ cond ] -> LAbandon(cond, k, r)
        | _ -> failwithf $"Invalid (:%s{Name.text k} ...) at %s{Lexer.formatPos r}. Expected: (:%s{Name.text k} test)"

    | SList(SAtom { Token = Keyword (Name.Is "acc") } :: SAtom { Token = Symbol name } :: collector :: rest, r) ->
        LAcc(Some name, collector, accModifier rest r, r)

    // The name omitted. A collector form is a list and a name is a symbol, so
    // the two shapes are told apart by what follows `:acc` and neither has to
    // look ahead.
    | SList(SAtom { Token = Keyword (Name.Is "acc") } :: (SList _ as collector) :: rest, r) ->
        LAcc(None, collector, accModifier rest r, r)

    | SList(SAtom { Token = Keyword (Name.Is "acc") } :: _, r) ->
        failwithf
            $"Invalid (:acc ...) at %s{Lexer.formatPos r}. Expected: (:acc [name] (collector ...) [#:when cond]). The name is optional and only worth giving when a later clause, a => or a named loop reads the accumulator back."

    // `:finish` and `:final` take a condition rather than being guarded by a
    // preceding `:when`: clauses do not compose, so there is no bare
    // `(:finish)` to be reached conditionally.
    | SList(SAtom { Token = Keyword((Name.Is "finish") | (Name.Is "break") as k) } :: rest, r) ->
        if Name.text k = "break" then
            Diagnostics.warn $"`:break` at %s{Lexer.formatPos r} is deprecated, use `:finish`."

        match rest with
        | [ cond ] -> LFinish(cond, None, r)
        | [ cond; value ] -> LFinish(cond, Some value, r)
        | _ -> failwithf $"Invalid (:%s{Name.text k} ...) at %s{Lexer.formatPos r}. Expected: (:%s{Name.text k} test) or (:%s{Name.text k} test value)"

    | SList(SAtom { Token = Keyword (Name.Is "final") } :: rest, r) ->
        match rest with
        | [ cond ] -> LFinal(cond, r)
        | _ -> failwithf $"Invalid (:final ...) at %s{Lexer.formatPos r}. Expected: (:final cond)"

    | SList(SAtom { Token = Keyword k } :: _, r) ->
        failwithf $"Unknown (loop ...) clause ':%s{Name.text k}' at %s{Lexer.formatPos r}"

    | _ ->
        let r = getRange s
        failwithf $"Expected a (loop ...) clause at %s{Lexer.formatPos r}, which is a keyword-headed list like (:for x xs)"

/// Binds a `:for` or `:let` pattern.
///
/// The pattern is there to destructure and must always match: it is not a
/// filter, and a pattern that could fail would need somewhere to send the
/// failure. So only the shapes that cannot fail are accepted.
and private bindLoopPattern (pat: SExpr) (value: Expr) (body: Expr) (r: Range) : Expr =
    // Expanded first, so that a pattern macro rewriting to `(Tuple a b)` is one
    // of the shapes below rather than something this refuses. The head is
    // unmarked for the reason `parsePattern` unmarks one: `Tuple` in a template
    // is dispatched on, not bound.
    match patternExpandHook pat with
    | Some expansion -> bindLoopPattern (stripHeadMark expansion.Form) value body r
    | None ->

    match pat with
    // `_` takes the value under a name of its own: bound as `_` it would read
    // as a statement whose value is dropped, which `MustUse` refuses.
    | SAtom { Token = Symbol (Name.Is "_") } -> ELet(Gensym.fresh "unused", false, [], None, value, body, r)
    | SAtom { Token = Symbol name } -> ELet(name, false, [], None, value, body, r)

    // `Tuple` a template wrote arrives renamed, and is dispatched on.
    | SList(SAtom { Token = Symbol t } :: parts, pr) when
        Name.text (headName t) = "Tuple"
        && not parts.IsEmpty
        && parts
           |> List.forall (function
               | SAtom { Token = Symbol _ }
               | SAtom { Token = Comma } -> true
               | _ -> false)
        ->
        let names =
            parts
            |> List.choose (function
                | SAtom { Token = Symbol n } -> Some n
                | _ -> None)

        refuseRepeatedNames "pattern" names pr
        ELetTuple(names, value, body, pr)

    | _ ->
        let pr = getRange pat
        failwithf
            $"Invalid pattern at %s{Lexer.formatPos pr}: a (loop ...) pattern only destructures and must always match, so it has to be a name or (Tuple a b ...)."

/// Splits a collector form into the collector *value* and the per-iteration
/// step expression.
///
/// The convention: the last positional argument is the step expression, and
/// everything before it — plus every keyword argument — constructs the
/// collector. `(listing b)` is `listing` stepping `b`; `(folding #f test)` is
/// `(folding #f)` stepping `test`.
///
/// `#:into` is the one keyword the loop reads itself: the collector starts from
/// that collection rather than from empty. `(vecing x #:into v)` is the
/// collector `(collector-into vecing v)`, which `CollectorInto` in the prelude
/// turns into one that seeds its builder from `v` — once, where the loop makes
/// its collectors, so a step costs what it did.
and private splitCollector (fns: ParseFns) (s: SExpr) : Expr * SExpr =
    match s with
    | SList(SAtom { Token = Symbol head } :: args, r) ->
        let rec split positional keywords rest =
            match rest with
            | [] -> List.rev positional, List.rev keywords
            | (SAtom { Token = Keyword _ } as k) :: value :: tl -> split positional ((k, value) :: keywords) tl
            | [ SAtom { Token = Keyword k } ] ->
                failwithf $"Keyword argument '#:%s{Name.text k}' at %s{Lexer.formatPos r} has no value"
            | SAtom { Token = Comma } :: tl -> split positional keywords tl
            | x :: tl -> split (x :: positional) keywords tl

        let positional, allKeywords = split [] [] args

        let into, keywords =
            allKeywords
            |> List.partition (function
                | SAtom { Token = Keyword (Name.Is "into") }, _ -> true
                | _ -> false)

        let into =
            match into with
            | [] -> None
            | [ (_, seed) ] -> Some seed
            | _ -> failwithf $"Collector at %s{Lexer.formatPos r} has #:into twice. It starts from one collection."

        match List.rev positional with
        | [] ->
            failwithf
                $"Collector at %s{Lexer.formatPos r} has no step expression. The last positional argument is what is accumulated each iteration, as in (listing x)."
        | stepForm :: revConstruction ->
            let construction = List.rev revConstruction

            let collector =
                if construction.IsEmpty && keywords.IsEmpty then
                    EIdent(head, r)
                else
                    let kwArgs =
                        keywords |> List.collect (fun (k, v) -> [ fns.Expr k; fns.Expr v ])

                    EApp(EIdent(head, r), (construction |> List.map fns.Expr) @ kwArgs, r)

            let collector =
                match into with
                | Some seed -> EApp(EIdent(Name.ofString "collector-into", r), [ collector; fns.Expr seed ], r)
                | None -> collector

            collector, stepForm

    | _ ->
        let r = getRange s
        failwithf
            $"Expected a collector at %s{Lexer.formatPos r}, as in (listing x) or (folding seed expr)"

/// `(seql ...)` — a loop that produces a lazy sequence instead of a value.
///
/// A plain rewrite over the clause list, and deliberately nothing more:
///
///     (seql clauses...)        →  (seq (loop clauses'...))
///     (seql clauses... => e)   →  (seq (loop clauses'...) (yield e))
///     (:yield e)               →  (:do (yield e))
///
/// Every level, cursor, `:finish` and `:with` is the loop facility's, unchanged.
/// The loop is emitted inline as `while` loops in the sequence's own iterator
/// method, and a `yield return` inside them is ordinary C# — which is the only
/// reason this can be a rewrite rather than a second implementation. Levels
/// included: an inner level is a `while` nested in the one around it, not a
/// function, so `:subloop` needs nothing special here.
///
/// `:acc` is refused. A `seql` hands its elements out one at a time and has no
/// result to accumulate into, and the ban is also what keeps the rewrite honest:
/// an accumulator would have to be read *after* the loop, which is exactly where
/// the `=>` yield now lives.
///
/// That placement is the one thing here that is not free. The `=>` yield goes
/// *outside* the loop rather than into its finish block, because a finish block
/// is emitted as a C# local function and C# forbids `yield return` inside one.
/// Outside costs nothing: with no accumulators a `=>` expression cannot mention
/// anything the loop bound, and every exit leaves the loop and then reaches the
/// yield — which is what running it in the finish block would have meant.
and internal desugarSeqLoop (fns: ParseFns) (allForms: SExpr list) (r: Range) : Expr =
    let isArrow =
        function
        | SAtom { Token = Symbol (Name.Is "=>") } -> true
        | _ -> false

    let clauseForms, finishForm =
        match allForms |> List.tryFindIndex isArrow with
        | None -> allForms, None
        | Some i when i = allForms.Length - 2 -> allForms |> List.take i, Some(List.last allForms)
        | Some i ->
            let ar = getRange allForms[i]
            failwithf
                $"'=>' at %s{Lexer.formatPos ar} must be followed by exactly one expression, at the end of the seql."

    // Recurses into `:subloop` forms, whose accumulators are theirs rather than
    // the seql's and so are allowed there.
    let rec rewriteClause (inForm: bool) (s: SExpr) : SExpr =
        match s with
        | SList((SAtom { Token = Keyword (Name.Is "subloop") } as head) :: (_ :: _ as inner), cr) ->
            SList(head :: (inner |> List.map (rewriteClause true)), cr)

        | SList(SAtom { Token = Keyword (Name.Is "acc") } :: _, _) when inForm -> s

        | SList(SAtom { Token = Keyword (Name.Is "yield") } :: rest, cr) ->
            match rest with
            | [ value ] ->
                SList(
                    [ SAtom { Token = Keyword (Name.ofString "do"); Range = cr }
                      SList([ SAtom { Token = Symbol (Name.ofString "yield"); Range = cr }; value ], cr) ],
                    cr
                )
            | _ -> failwithf $"Invalid (:yield ...) at %s{Lexer.formatPos cr}. Expected: (:yield expr)"

        | SList(SAtom { Token = Keyword (Name.Is "acc") } :: _, cr) ->
            failwithf
                $"(:acc ...) at %s{Lexer.formatPos cr} has no meaning in a (seql ...): a seql yields its elements one at a time rather than accumulating a result. Use (:yield expr), or write a (loop ...) if you wanted the fold."

        // A seql has no result for the value to be. `SeqFusion` also relies on
        // every producer exit being a call to the finish member.
        | SList(SAtom { Token = Keyword((Name.Is "finish") | (Name.Is "break") as k) } :: [ _; _ ], cr) ->
            failwithf
                $"(:%s{Name.text k} test value) at %s{Lexer.formatPos cr} has no meaning in a (seql ...): a seql has no result to return the value as. Use (:%s{Name.text k} test)."

        | other -> other

    if clauseForms.IsEmpty then
        failwithf $"Invalid seql at %s{Lexer.formatPos r}: it has no clauses"

    let loopExpr = desugarLoop fns (clauseForms |> List.map (rewriteClause false)) r

    let body =
        match finishForm with
        | None -> loopExpr
        // The loop runs for effect and then the trailing yield does; `_` is how
        // every other statement position in this file is spelled.
        | Some e -> ELet(Name.ofString "_", false, [], None, loopExpr, EYield(fns.Expr e, getRange e), r)

    ESeq(body, r)

/// Desugars `{collector expr clause...}`, which the reader hands over as
/// `(comprehension collector expr clause...)`.
///
/// The whole construct is one rewrite:
///
///     {listing (* a a) (:for a (range 0 100))}
///     => (loop (:for a (range 0 100)) (:acc G (listing (* a a))) => G)
///
/// Everything before the first clause is the accumulator form, *verbatim*. That
/// is what lets a collector take however many construction arguments it likes
/// without this function knowing any of their arities:
///
///     {folding 0 a (:for a xs)}  => (:acc G (folding 0 a))
///
/// The clauses are passed through untouched and in order, which is the point of
/// taking them parenthesized: everything `loop` already understands — `:when`,
/// `:finish`, `:let`, `:with`, `:final`, `:subloop` — works here on the day this
/// is written, and keeps meaning exactly what it means in a loop. There is no
/// second dialect of clause to learn.
///
/// Between the accumulator form and the first clause there may be a *loose*
/// `:when`, which becomes the `#:when` on the generated `:acc`:
///
///     {listing a :when (even? a) (:for a xs)}
///     => (loop (:for a xs) (:acc G (listing a) #:when (even? a)) => G)
///
/// A parenthesized `(:when ...)` is the loop's own clause and skips the rest of
/// the iteration; the loose one only gates the step. They are different things,
/// so they are written in different places: the loose one belongs to the
/// accumulator and sits with it, and among the clauses — where it would read as
/// one more clause — it is an error.
///
/// The accumulator's name is invented, and that is what forbids a second one:
/// a comprehension is an expression that produces a value, and with the name
/// out of reach there is nothing for a `(:acc ...)` of the caller's own to be
/// combined with. Writing one is an error rather than a silent second result.
and internal desugarComprehension (fns: ParseFns) (allForms: SExpr list) (r: Range) : Expr =
    let at t = SAtom { Token = t; Range = r }
    let isLoose = function SAtom { Token = Keyword _ } -> true | _ -> false
    let opensClauses = function SList(SAtom { Token = Keyword _ } :: _, _) -> true | f -> isLoose f

    // Everything up to the first clause is the accumulator form, verbatim. A
    // clause is keyword-*headed*, which is what tells the `(:for ...)` ending
    // the form apart from the `(* a a)` inside it.
    //
    // `#:into` and the value after it belong to the accumulator form too:
    // `{vecing x #:into v (:for x xs)}` is the collector `(vecing x #:into v)`.
    // Only that keyword: the lexer reads `:for` and `#:for` alike, so any other
    // loose keyword is a clause written without its parentheses, which the
    // check below explains.
    let rec firstClause i forms =
        match forms with
        | [] -> None
        | SAtom { Token = Keyword (Name.Is "into") } :: value :: rest when not (opensClauses value) ->
            firstClause (i + 2) rest
        | f :: rest -> if opensClauses f then Some i else firstClause (i + 1) rest

    let accParts, tail =
        match firstClause 0 allForms with
        | Some i -> List.take i allForms, List.skip i allForms
        | None -> allForms, []

    if List.length accParts < 2 then
        failwithf
            $"Invalid comprehension at %s{Lexer.formatPos r}. Expected {{collector expr clause...}}, as in {{listing (* a a) (:for a (range 0 100))}}."

    // A loose `:when` gates the accumulation; a parenthesized `(:when ...)` is
    // the loop's own and skips the iteration. It belongs to the head, so that is
    // where it is written — between the accumulator form and the first clause.
    let clauses, accWhen =
        match tail with
        | SAtom { Token = Keyword (Name.Is "when"); Range = kr } :: rest ->
            match rest with
            | guard :: clauses when not (opensClauses guard) -> clauses, Some guard
            | _ -> failwithf $"':when' at %s{Lexer.formatPos kr} has no condition."
        | _ -> tail, None

    // Among the clauses, position no longer tells the two apart: a loose `:when`
    // there reads as one more clause and means something else. It is refused
    // rather than given a second spelling.
    for form in clauses do
        match form with
        | SAtom { Token = Keyword (Name.Is "when"); Range = kr } ->
            failwithf
                $"':when' at %s{Lexer.formatPos kr} must be written (:when ...) here. The loose ':when' gates the accumulation and goes before the first clause: {{listing a :when (even? a) (:for a xs)}}."
        | SAtom { Token = Keyword k; Range = kr } ->
            failwithf
                $"':%s{Name.text k}' at %s{Lexer.formatPos kr} must be written (:%s{Name.text k} ...). Only ':when' may be loose, and only before the first clause."
        | _ -> ()

    // One result, named by the collector — so there is nothing for a second
    // accumulator or a finish expression to do. Anything else that is not a
    // clause `parseLoopClause` rejects, with the message it already has.
    clauses
    |> List.iter (function
        | SList(SAtom { Token = Keyword (Name.Is "acc") } :: _, cr)
        | SAtom { Token = Symbol (Name.Is "=>"); Range = cr } ->
            failwithf
                $"A comprehension at %s{Lexer.formatPos cr} has one result, and its collector names it: (:acc ...) and => mean nothing here. Write a (loop ...) for more than one."
        | _ -> ())

    match accParts with
    // A head that names a macro: the comprehension is a call of it, with the
    // head's arguments, then the clauses, and a loose `:when` as a last
    // `(:when ...)`. A library writes a comprehension that is not a fold this
    // way, as `(std stream)` does `{streaming x (:for x xs)}`.
    | SAtom { Token = Symbol head } :: _ when Hygiene.isMacroName head ->
        let guard = accWhen |> Option.toList |> List.map (fun c -> SList([ at (Keyword (Name.ofString "when")); c ], r))
        fns.Expr(SList(accParts @ clauses @ guard, r))

    // `seqing` yields rather than folds, so it is a `seql` with no accumulator.
    | [ SAtom { Token = Symbol (Name.Is "seqing") }; expr ] ->
        let guard = accWhen |> Option.toList |> List.map (fun c -> SList([ at (Keyword (Name.ofString "when")); c ], r))
        desugarSeqLoop fns (clauses @ guard @ [ SList([ at (Keyword (Name.ofString "yield")); expr ], getRange expr) ]) r

    | SAtom { Token = Symbol (Name.Is "seqing") } :: _ ->
        failwithf $"{{seqing ...}} at %s{Lexer.formatPos r} takes exactly one expression to yield."

    | _ ->
        let name = Gensym.fresh "comp"
        let guard = accWhen |> Option.toList |> List.collect (fun c -> [ at (Keyword (Name.ofString "when")); c ])
        let acc = SList([ at (Keyword (Name.ofString "acc")); at (Symbol name); SList(accParts, r) ] @ guard, r)
        desugarLoop fns (clauses @ [ acc; at (Symbol (Name.ofString "=>")); at (Symbol name) ]) r

/// Rewrites `(:until-cancelled)` and `(:until-cancelled token)` into clauses the
/// loop facility already has.
///
/// For the compute loop with no sync point to hang an `until-cancelled` event
/// on. The zero-arity form becomes two clauses:
///
///     (:with %tok (parameter-ref current-cancel))   ;; loop ENTRY, wherever the
///                                                   ;; clause was written
///     (:finish (cancelled? %tok))                   ;; left exactly where it was
///
/// Two-expression `:with` is already the loop-invariant binding form, so this
/// needs no new machinery. The finish stays put because clause order decides
/// *where in an iteration* the exit happens, and that is the author's to say.
///
/// **The hoist is the point.** `current-cancel` holds a field on `DynEnv` — it
/// is one of the three parameters that do — so `parameter-ref` on it is
/// `FiberContext.Current`, a cast and a null test rather than a champ descent.
/// A thread-static read every iteration is still more than a loop whose body is
/// arithmetic should pay for something that cannot change under it.
///
/// *Why it is safe:* only `parameterize` can rebind it, and that is a
/// `try/finally`, so it has restored before control reaches the loop head again;
/// `parameter-push!`/`dyn-restore!` are not surface API; and `FiberContext` is
/// reinstated around every suspension, so a fiber sees the same token before and
/// after a `sync`.
///
/// *Why loop entry rather than function entry:* a loop inside a `parameterize`
/// in the same function would otherwise read what was ambient *outside* it,
/// which is usually the root token — the one that never fires.
///
/// **The limitation this locks in:** the ambient token cannot change under a
/// running loop. True today, because a fiber's dynamic environment is written
/// only by lexically scoped push/restore on that same fiber. It forecloses a
/// supervisor reaching into a running child to swap its deadline; if that is
/// ever wanted, the way in is a level of indirection — a token whose replacement
/// is itself observable — not mutating another fiber's environment.
///
/// The explicit form does no lookup at all, and is the only way to watch a token
/// that is not the ambient one.
///
/// Either way the test is once per iteration: a single ten-second iteration
/// still takes ten seconds.
and private expandUntilCancelled (clauseForms: SExpr list) : SExpr list =
    let at r t = SAtom { Token = t; Range = r }

    // Every zero-arity clause's binding, in the order the clauses were written.
    let mutable entryBindings = []

    let rewrite (s: SExpr) =
        match s with
        | SList(SAtom { Token = Keyword (Name.Is "until-cancelled") } :: rest, r) ->
            let token =
                match rest with
                | [] ->
                    let name = Gensym.fresh "untilcancel"

                    entryBindings <-
                        entryBindings
                        @ [ SList(
                                [ at r (Keyword (Name.ofString "with"))
                                  at r (Symbol name)
                                  SList([ at r (Symbol (Name.ofString "parameter-ref")); at r (Symbol (Name.ofString "current-cancel")) ], r) ],
                                r
                            ) ]

                    at r (Symbol name)
                | [ token ] -> token
                | _ ->
                    failwithf
                        $"Invalid (:until-cancelled ...) at %s{Lexer.formatPos r}. Expected: (:until-cancelled) for the ambient token, or (:until-cancelled token) for a named one."

            SList([ at r (Keyword (Name.ofString "finish")); SList([ at r (Symbol (Name.ofString "cancelled?")); token ], r) ], r)

        | other -> other

    let rewritten = clauseForms |> List.map rewrite
    entryBindings @ rewritten

/// Desugars `(loop clause... [=> expr])`.
///
/// A loop is a left fold with early exit that always delivers a result: every
/// exit runs the same finish block. That is why the accumulators are hoisted —
/// they hold state across the whole loop and have to be visible at the end.
and desugarLoop (fns: ParseFns) (allForms: SExpr list) (r: Range) : Expr =
    // An optional name comes first, before any clause.
    let userLoopName, forms =
        match allForms with
        | SAtom { Token = Symbol n } :: rest -> Some n, rest
        | _ -> None, allForms

    // `=> expr`, if present, is the last two forms.
    let clauseForms, finishForm =
        let isArrow =
            function
            | SAtom { Token = Symbol (Name.Is "=>") } -> true
            | _ -> false

        match forms |> List.tryFindIndex isArrow with
        | None -> forms, None
        | Some i when i = forms.Length - 2 -> forms |> List.take i, Some(List.last forms)
        | Some i ->
            let ar = getRange forms[i]
            failwithf $"'=>' at %s{Lexer.formatPos ar} must be followed by exactly one result expression, at the end of the loop."

    if clauseForms.IsEmpty then
        failwithf $"Invalid loop at %s{Lexer.formatPos r}: it has no clauses"

    // Clause macros first, so that what they answer is read as written clauses
    // are, `:until-cancelled` included. Their `Resolve`s, those of the
    // `:subloop` forms' macros too, are this loop's; a loop in a clause's
    // expression is desugared later, in `buildGroup`, and keeps its own.
    let outerResolves = clauseResolves.Value
    clauseResolves.Value <- []

    let prologue, placed, resolves =
        try
            let prologue, placed = placeClauses false clauseForms
            prologue, placed, List.rev clauseResolves.Value
        finally
            clauseResolves.Value <- outerResolves

    let resolved (e: Expr) =
        resolves |> List.fold (fun e resolve -> resolve Set.empty e) e

    match prologue with
    | [] -> resolved (desugarPlaced fns userLoopName finishForm placed r)
    | _ ->
        // The prologue of the first group binds before the loop: the loop is
        // read again as a body of a def for each binding, then the loop with
        // the clauses as placed, which have no macro and no prologue left.
        let at t = SAtom { Token = t; Range = r }

        let defs =
            prologue
            |> List.map (function
                | SList([ _; pat; value ], pr) -> SList([ at (Symbol (Name.ofString "def")); pat; value ], pr)
                | other -> prologueAsLet other)

        let loopForm =
            SList(
                at (Symbol (Name.ofString "loop"))
                :: (userLoopName |> Option.map (fun n -> at (Symbol n)) |> Option.toList)
                @ placed
                @ (finishForm |> Option.map (fun f -> [ at (Symbol (Name.ofString "=>")); f ]) |> Option.defaultValue []),
                r
            )

        resolved (fns.Body (defs @ [ loopForm ]) r)

/// The loop of `desugarLoop`, its clauses placed.
and private desugarPlaced
    (fns: ParseFns)
    (userLoopName: Name option)
    (finishForm: SExpr option)
    (placed: SExpr list)
    (r: Range)
    : Expr =
    let clauses = expandUntilCancelled placed |> List.map parseLoopClause

    let guards = ResizeArray()

    let top =
        buildGroup
            fns
            r
            userLoopName
            finishForm
            { Carried = []
              Nested = false
              OuterFinish = None
              AbandonSubloop = None
              Resume = None
              Export = None
              Live = []
              Guards = guards }
            clauses

    // The prologue. Everything loop-invariant is evaluated once, outside: the
    // collectors, and level 0's sequences.
    //
    // `let/mono` rather than `let` because a collector is typically a bare
    // nullary constructor, which `let` would generalize — and then its element
    // type would never pin down.
    List.foldBack
        (fun (n, e, hr) acc -> ELetMono(n, e, acc, hr))
        top.Hoisted
        (guardLoop (List.ofSeq guards) (ELetRec(top.Members, top.Entry, r)) r)

/// The members of one group: a `(loop ...)`'s, or a `:subloop` form's, which
/// its loop merges into its own. A form's members are the members of its
/// levels, a member finishing the form, and, for each form nested in it, the
/// nested form's members and a member resuming after it.
and private buildGroup
    (fns: ParseFns)
    (r: Range)
    (userLoopName: Name option)
    (finishForm: SExpr option)
    (ctx: GroupCtx)
    (clauses: LoopClause list)
    : GroupResult =
    let isSub = ctx.OuterFinish.IsSome

    match clauses with
    | (LFor _ | LWith _ | LTestDriver _) :: _ -> ()
    | c :: _ ->
        let cr = loopClauseRange c
        failwithf
            $"A loop must begin with a (:for ...), (:with ...), (:while ...) or (:until ...) at %s{Lexer.formatPos cr}: every other clause belongs to the level open at its position, and before the first one there is none."
    | [] -> ()

    // Level assignment, in one left-to-right pass. An *iterating* clause — a
    // `:for`, `:with`, `:while` or `:until` — preceded by anything other than
    // another iterating clause opens a new level; every other clause belongs to
    // the level that was current at its own position, so an `:acc` above an
    // inner `:for`, or a `:let` between a `:subloop` and the `:for` it opens,
    // stays in the enclosing level.
    //
    // A `:with` counts here for the same reason it is tested here: it advances
    // with the level, so it is in lockstep with the level's cursors rather than
    // an interruption between two of them. `(:subloop)` is still the only way to
    // separate two iterating clauses.
    let levelOf =
        let mutable current = -1
        let mutable prevWasIter = false

        clauses
        |> List.map (fun c ->
            match c with
            | LFor _
            | LWith _
            | LTestDriver _ ->
                if not prevWasIter then current <- current + 1
                prevWasIter <- true
                current
            // A binding of the group the drivers before it make: it opens
            // nothing and ends nothing.
            | LAs(_, _, ar) ->
                if not prevWasIter then
                    failwithf
                        $"(:as ...) at %s{Lexer.formatPos ar} binds in a group of drivers, after a (:for ...), (:with ...), (:while ...), (:until ...) or another (:as ...). Here there is none before it: use (:let ...)."

                current
            | _ ->
                prevWasIter <- false
                current)

    let maxLevel = List.max levelOf

    let call (name: Name) (args: Expr list) (cr: Range) = EApp(EResolved(name, cr), args, cr)

    /// The names a `:for` or `:let` pattern binds.
    let patternNames (pat: SExpr) =
        match pat with
        | SAtom { Token = Symbol n } -> [ n ]
        | SList(SAtom { Token = Symbol t } :: parts, _) when Name.text (headName t) = "Tuple" ->
            parts
            |> List.choose (function
                | SAtom { Token = Symbol n } -> Some n
                | _ -> None)
        | _ -> []

    /// The names a `:when-let` or `:finish-let` pattern binds.
    ///
    /// Read through the pattern parser rather than off the s-expression:
    /// these patterns destructure constructors, and `patternNames` above only
    /// knows the two shapes an irrefutable clause is allowed to use.
    let refutableNames (pat: SExpr) = fns.Pattern pat |> patternBinders

    /// The slot a `:with` carries its value in.
    ///
    /// A plain identifier names its own slot. That is not only an economy: a
    /// `:with`'s `end` is tested at the very top of the iteration, before
    /// anything has been bound, so the variable has to *be* a parameter of the
    /// member for `end` to name it. A tuple pattern has no single name to give,
    /// so it gets a gensym and is destructured from it.
    let withSlotName (pat: SExpr) =
        match pat with
        | SAtom { Token = Symbol n } -> n
        | _ -> Gensym.fresh "loopwith"

    // One member per level, plus the names each of them needs.
    let levels =
        [ for i in 0..maxLevel ->
            let mine = List.zip levelOf clauses |> List.filter (fst >> (=) i) |> List.map snd

            let fors =
                mine
                |> List.choose (function
                    | LFor(p, sq, cr) -> Some(p, sq, cr)
                    | _ -> None)

            let withs =
                mine
                |> List.choose (function
                    | LWith(p, st, up, en, cr) -> Some(p, st, up, en, cr)
                    | _ -> None)

            // The level's iterating clauses in source order. Termination tests
            // are built from this rather than from the lists in turn: `done?`
            // may be effectful, so which test runs before which is observable
            // and has to be what the author wrote.
            let iterOrder =
                let mutable fi = -1
                let mutable wi = -1

                mine
                |> List.choose (function
                    | LFor _ ->
                        fi <- fi + 1
                        Some(DFor fi)
                    | LWith _ ->
                        wi <- wi + 1
                        Some(DWith wi)
                    | LTestDriver(test, isUntil, cr) -> Some(DTest(test, isUntil, fi + 1, cr))
                    | LAs(pat, value, cr) -> Some(DAs(pat, value, fi + 1, cr))
                    | _ -> None)

            // `:subloop` emits nothing. Its only role is to have not been an
            // iterating clause, which the pass above has already taken account
            // of.
            let others =
                mine
                |> List.filter (function
                    | LFor _
                    | LWith _
                    | LTestDriver _
                    | LAs _
                    | LSubloop _ -> false
                    | _ -> true)

            // A `:with` contributes nothing here: its value travels as a slot of
            // every level from its own inward, so an inner level reads it as a
            // parameter rather than being handed a copy under another name.
            let bound =
                mine
                |> List.collect (function
                    | LFor(p, _, _) -> patternNames p
                    | LAs(p, _, _) -> patternNames p
                    | LLet(p, _, _) -> patternNames p
                    | LRefutableLet(p, _, _, _) -> refutableNames p
                    | LSubloopForm(cs, export, _) -> subloopExports cs export
                    | _ -> [])

            {| Index = i
               Fors = fors
               Withs = withs
               IterOrder = iterOrder
               Others = others
               Bound = bound
               SeqNames = fors |> List.map (fun _ -> Gensym.fresh "loopseq")
               CurNames = fors |> List.map (fun _ -> Gensym.fresh "loopcur")
               WithNames = withs |> List.map (fun (p, _, _, _, _) -> withSlotName p)
               Member = Gensym.fresh "looplevel" |} ]

    for lvl in levels do
        for cn in lvl.CurNames do
            ctx.Guards.Add(guardOf cn)

    // One slot per accumulator, in declaration order across *every* level: an
    // accumulator is hoisted, lives on all members, and is visible in the finish
    // block. `:final` contributes one of its own: a `folding` seeded with false,
    // whose step is the test.
    let accInfo =
        List.zip levelOf clauses
        |> List.choose (fun (level, clause) ->
            match clause with
            | LAcc(name, collector, modifier, cr) ->
                let collectorExpr, stepForm = splitCollector fns collector

                Some
                    { Collector = Gensym.fresh "loopcol"
                      // A clause that gave no name gets a gensym, which is what
                      // makes such an accumulator unreadable rather than merely
                      // unread: there is no name in the source to spell.
                      Name = name |> Option.defaultWith (fun () -> Gensym.fresh "loopacc")
                      CollectorExpr = collectorExpr
                      StepForm = stepForm
                      Modifier = modifier
                      Hidden = false
                      Named = name.IsSome
                      Level = level
                      Range = cr }

            | LFinal(cond, cr) ->
                Some
                    { Collector = Gensym.fresh "loopcol"
                      // A gensym, so a user accumulator that happens to be
                      // called `tmp` cannot be captured by it.
                      Name = Gensym.fresh "loopfinal"
                      CollectorExpr = call (Name.ofString "folding") [ EBool(false, cr) ] cr
                      StepForm = cond
                      Modifier = None
                      Hidden = true
                      Named = false
                      Level = level
                      Range = cr }

            | _ -> None)

    let accNames = accInfo |> List.map (fun slot -> slot.Name)

    /// A `:subloop` form's collectors, which are made on each entry to the
    /// form and carried on its members beside the accumulators: the form is
    /// `(:let name (loop ...))` run where it stands, so its collectors see the
    /// enclosing level's variables. A loop's own collectors are made once,
    /// before it starts, and are not carried. Neither is a bare `(:subloop)`'s
    /// accumulator's, which belongs to the whole loop.
    /// A `Nested` form's members read its collectors where they are bound.
    let subCollectors =
        if isSub && not ctx.Nested then accInfo |> List.map (fun slot -> slot.Collector) else []

    /// The enclosing level's names this group's level 0 and finish carry. A
    /// `Nested` form reads them where they are bound.
    let carriedSlots = if ctx.Nested then [] else ctx.Carried

    /// The accumulators a named loop may override, which are the ones the author
    /// can write: an `:acc` that gave no name has none to put after `#:`, and
    /// `:final`'s is not the author's at all.
    let overridableAccNames =
        accInfo |> List.choose (fun slot -> if slot.Named then Some slot.Name else None)

    /// Every name a `:with` clause binds, at any level.
    let withVarNames =
        levels
        |> List.collect (fun lvl -> lvl.Withs |> List.collect (fun (p, _, _, _, _) -> patternNames p))

    /// The `:with` variables a named loop may override — the plain-identifier
    /// ones, whose slot *is* the variable. A tuple pattern has no single name to
    /// put after `#:`, and offering one of its parts would override a part of a
    /// slot that is written whole.
    let overridableWithNames =
        levels
        |> List.collect (fun lvl -> lvl.Withs)
        |> List.choose (fun (p, _, _, _, _) ->
            match p with
            | SAtom { Token = Symbol n } -> Some n
            | _ -> None)

    // Refuses a clause binding a name that is carried between members under
    // that name: an accumulator, a `:with` variable of this or an enclosing
    // level, or a variable bound in an enclosing level. A jump fills each slot
    // from whatever the slot's name means at the jump, so the clause's value
    // would be written into the carried one.
    do
        let named = overridableAccNames |> Set.ofList

        let withNamesOf (i: int) =
            levels[i].Withs |> List.collect (fun (p, _, _, _, _) -> patternNames p)

        let refuse (n: Name) (cr: Range) (what: string) =
            failwithf
                $"'%s{Name.text n}' at %s{Lexer.formatPos cr} is already %s{what} of this loop. Binding it again inside the loop is not supported: the loop carries that variable from one iteration to the next by its name, and the new binding would be carried in its place. Use another name."

        let mutable withsSeen = Set.empty

        // A `:subloop` form's members carry the enclosing loop's names, so
        // the form may not bind any of them either, an accumulator included.
        let carried = Set.ofList ctx.Carried

        for slot in accInfo do
            if slot.Named && Set.contains slot.Name carried then
                refuse slot.Name slot.Range "a variable of an enclosing level"

        for level, clause in List.zip levelOf clauses do
            let enclosingBound =
                [ for j in 0 .. level - 1 do
                      yield! levels[j].Bound ]
                |> Set.ofList
                |> Set.union carried

            let withsHere =
                [ for j in 0..level do
                      yield! withNamesOf j ]
                |> Set.ofList

            let check (names: Name list) (cr: Range) (isWith: bool) =
                for n in names do
                    if Set.contains n named then
                        refuse n cr "an accumulator"
                    elif isWith && Set.contains n withsSeen then
                        refuse n cr "a (:with ...) variable"
                    elif not isWith && Set.contains n withsHere then
                        refuse n cr "a (:with ...) variable"
                    elif Set.contains n enclosingBound then
                        refuse n cr "a variable of an enclosing level"

            match clause with
            | LFor(p, _, cr)
            | LLet(p, _, cr) -> check (patternNames p) cr false
            | LRefutableLet(p, _, _, cr) -> check (refutableNames p) cr false
            | LWith(p, _, _, _, cr) ->
                check (patternNames p) cr true
                withsSeen <- Set.union withsSeen (Set.ofList (patternNames p))
            | LSubloopForm(cs, export, cr) -> check (subloopExports cs export) cr false
            | _ -> ()

    /// The slot vector of level `i`, in emission order: what changes from one
    /// iteration of the level to the next.
    ///
    /// - The level's own sequences, cursors and `:with` slots.
    /// - The accumulators, on every level: an inner level steps them, and the
    ///   jump back out hands them to the level around it.
    /// - Nothing of an enclosing level. Each level is a loop of its own,
    ///   nested in the body of the level around it at the place that enters
    ///   it, so an enclosing level's cursors, `:with` variables and bindings
    ///   are read where they are bound. A jump back out names them there.
    ///
    /// Level 0's sequences are absent by design: they are loop-invariant, so
    /// they sit in the prologue and are lexically in scope for the whole loop.
    ///
    /// A `:subloop` form's level 0 carries its sequences like any inner
    /// level's: they are evaluated each time the form is entered. If it is a
    /// member beside the level holding the form, not `Nested`, it also
    /// carries that level's names first (`Carried`) and its collectors. The
    /// form's own inner levels are nested in its level 0 and read them there.
    let slotNames (i: int) : Name list =
        [ if i = 0 then yield! carriedSlots
          if i > 0 || isSub then yield! levels[i].SeqNames
          yield! levels[i].CurNames
          yield! levels[i].WithNames
          yield! accNames
          yield! subCollectors ]

    /// A jump to level `target`, filling every slot: with `overrides` where one
    /// is given, and with the slot's value otherwise.
    ///
    /// A `TRecur` carries one argument per slot, so a partial update has to be
    /// completed here rather than left to the emitter.
    ///
    /// The slot's value is what is in scope under its name, except where
    /// `aliases` names it otherwise: a jump written inside user code that binds
    /// the name reads it through an alias bound outside that code. See the
    /// named loop's final `:do` in `buildClauses`.
    let jumpWith (aliases: Map<Name, Name>) (target: int) (overrides: Map<Name, Expr>) (cr: Range) =
        let args =
            slotNames target
            |> List.map (fun n ->
                match Map.tryFind n overrides with
                | Some e -> e
                | None -> EIdent(Map.tryFind n aliases |> Option.defaultValue n, cr))

        EApp(EIdent(levels[target].Member, cr), args, cr)

    let jump (target: int) (overrides: Map<Name, Expr>) (cr: Range) = jumpWith Map.empty target overrides cr

    /// Level `i`'s cursors, as (sequence, cursor) pairs.
    let levelCursors (i: int) = List.zip levels[i].SeqNames levels[i].CurNames

    /// This group's cursors that are live in an iteration of level `i`: those
    /// of level `i` and of every level around it.
    let groupCursors (i: int) =
        [ for j in 0..i do
              yield! levelCursors j ]

    /// The guard cell of cursor `cn`. See `guardLoop`.
    let cellOf (cn: Name) =
        ctx.Guards |> Seq.pick (fun (c, cell, _, _) -> if c = cn then Some cell else None)

    /// Sets the guard cell of `cn` to `None`, then `rest`: the cursor is no
    /// longer live, and the guard must not end it.
    let released (cn: Name) (cr: Range) (rest: Expr) =
        ELet(Name.ofString "_", false, [], None, ESet(cellOf cn, EResolved(Name.ofString "None", cr), cr), rest, cr)

    /// `iterable-end` on each of `cursors`, then `rest`. An exit that leaves a
    /// walk before its `done?` answered true goes through this, so that a
    /// cursor holding a resource for the walk, such as an open file, releases
    /// it now. The guard cell is cleared before the call, so an `iterable-end`
    /// that throws is not called again by the guard.
    ///
    /// `cursors` are outer levels first. The calls are in the reverse order,
    /// as the guard's: inner levels first, and in a level the last driver
    /// first.
    let ending (cursors: (Name * Name) list) (cr: Range) (rest: Expr) =
        List.foldBack
            (fun (sn, cn) acc ->
                released
                    cn
                    cr
                    (ELet(Name.ofString "_", false, [], None, call (Name.ofString "iterable-end") [ EIdent(sn, cr); EIdent(cn, cr) ] cr, acc, cr)))
            (List.rev cursors)
            rest

    /// Level `i` one step on: its cursors advanced and its `:with` slots
    /// updated.
    ///
    /// Both go into the *same* override map, which `jump` turns into one
    /// complete argument vector. That is what makes a level's updates
    /// simultaneous: every one of them is computed from this iteration's values
    /// before any slot is written, so `(:with a 0 b) (:with b 1 (+ a b))` is
    /// fibonacci rather than a sequence of assignments. An author who wants the
    /// sequential reading names the new value with a `:let` first.
    ///
    /// `aliases` is `jumpWith`'s: a `:with` update reads the iteration's
    /// values, not what user code around the jump bound under their names.
    let advanced (aliases: Map<Name, Name>) (i: int) (cr: Range) =
        let cursors =
            List.map2
                (fun sn cn -> cn, call (Name.ofString "iterable-next") [ EIdent(sn, cr); EIdent(cn, cr) ] cr)
                levels[i].SeqNames
                levels[i].CurNames

        // No update is a loop-invariant `:with`: contributing no override leaves
        // the slot holding what it held, and emits nothing at all rather than a
        // self-assignment.
        let withs =
            List.zip levels[i].WithNames levels[i].Withs
            |> List.choose (fun (slot, (_, _, update, _, _)) ->
                update |> Option.map (fun u -> slot, renameFree aliases (fns.Expr u)))

        cursors @ withs |> Map.ofList

    /// The next iteration of level `i`: its own cursors advanced, everything
    /// else as it stands.
    let advanceLevelAliased (aliases: Map<Name, Name>) (i: int) (extra: Map<Name, Expr>) (cr: Range) =
        let overrides = Map.fold (fun acc k v -> Map.add k v acc) (advanced aliases i cr) extra
        jumpWith aliases i overrides cr

    let advanceLevelWith (i: int) (extra: Map<Name, Expr>) (cr: Range) =
        advanceLevelAliased Map.empty i extra cr

    let advanceLevel (i: int) (cr: Range) = advanceLevelWith i Map.empty cr

    // The level's termination tests, in clause order, short-circuiting: a
    // `:for`'s `done?` and a `:with`'s `end` interleaved exactly as written.
    // When one holds the level is over and no later test runs.
    //
    // The order is not a detail. `done?` may be effectful — an enumerator-backed
    // cursor advances in it — so a `:with` whose `end` holds must leave a later
    // `:for`'s cursor un-advanced, and that only follows if the tests are built
    // from the source order rather than from the two lists in turn.
    //
    // A `:with` with no `end` contributes nothing, so the common case emits no
    // branch instead of a folded constant. A level of nothing but such `:with`
    // clauses yields `false` and never ends on its own — the same as a `:for`
    // over an infinite sequence, and equally the author's business.
    //
    // A `:while` or `:until` test may name the variables of the `:for`s before
    // it in the level. Those are bound around the test alone, from
    // `iterable-current`, so the exit edges outside it still see the slots the
    // variables might shadow. The body reads `current` again in `bindCurrents`.
    // Each test's node carries its clause's range, so a test that is not a
    // bool is reported at the clause.
    // The `:for` variables of level `i` that `form` names, among the first
    // `forsBefore`, bound around `inner` from `iterable-current`.
    let bindForsNamed (i: int) (forsBefore: int) (form: SExpr) (inner: Expr) =
        let mentioned = sexprSymbols form

        let named =
            List.zip3 levels[i].Fors levels[i].SeqNames levels[i].CurNames
            |> List.take forsBefore
            |> List.filter (fun ((pat, _, _), _, _) ->
                // A pattern macro's names are not known before
                // expansion, so such a pattern is always bound.
                match patternNames pat with
                | [] -> true
                | names -> names |> List.exists (fun n -> Set.contains n mentioned))

        List.foldBack
            (fun ((pat, _, fr), sn, cn) acc ->
                bindLoopPattern pat (call (Name.ofString "iterable-current") [ EIdent(sn, fr); EIdent(cn, fr) ] fr) acc fr)
            named
            inner

    // Whether a driver ends level `i`: `None` for a `:with` with no `end` and
    // for an `:as`, which end nothing.
    let driverEnds (i: int) (d: Driver) : (Expr * Range) option =
        match d with
        | DFor fi ->
            Some(call (Name.ofString "iterable-done?") [ EIdent(levels[i].SeqNames[fi], r); EIdent(levels[i].CurNames[fi], r) ] r, r)
        | DWith wi ->
            let (_, _, _, endCond, wr) = levels[i].Withs[wi]
            endCond |> Option.map (fun e -> fns.Expr e, wr)
        | DTest(test, isUntil, forsBefore, cr) ->
            let t = fns.Expr test
            let ends = if isUntil then t else EIf(t, EBool(false, cr), EBool(true, cr), cr)
            Some(bindForsNamed i forsBefore test ends, cr)
        | DAs _ -> None

    let exhausted (i: int) =
        let tests = levels[i].IterOrder |> List.choose (driverEnds i)

        let rec anyOf ts =
            match ts with
            | [ last, _ ] -> last
            | (t, tr) :: tl -> EIf(t, EBool(true, tr), anyOf tl, tr)
            | [] -> EBool(false, r)

        anyOf tests

    // Every exit runs this. Each accumulator is rebound to its *finished* value,
    // shadowing the slot, so `=> expr` sees the finished one by name.
    //
    // It is a member of the group rather than something spliced at each exit:
    // exhaustion, every `:finish`, every `:final` and a named loop's declining
    // `:do` all reach it, and inlining it at each one would emit as many copies
    // of the `=>` expression as there are ways out.
    //
    // A `:subloop` form's finish is a `looplevel` member: it jumps on to the
    // member resuming after the form, and `SeqFusion` reads `loopexit` as the
    // finish of the whole loop.
    let exitName = Gensym.fresh (if isSub then "looplevel" else "loopexit")

    /// Refuses a `:with` variable named in the finish block.
    ///
    /// The finish block is reached from *every* exit, including one taken from a
    /// level where an inner `:with` does not exist — so "sometimes in scope"
    /// would be the only honest alternative to "never". Accumulators are hoisted
    /// and so have no such problem, which is why they are the way to carry a
    /// value out.
    ///
    /// Scope-aware, because a finish block is an ordinary expression and may
    /// perfectly well bind a name of its own that happens to collide — which is
    /// why this is `freeNamesWith` rather than a search for the spelling. It
    /// used to be a walker of its own, and that walker had already drifted: its
    /// pattern case did not see a `(:is T e)` binder, so a finish block that
    /// rebound the name that way was refused for shadowing it.
    let rejectWithInFinish (e: Expr) : unit =
        let names = Set.ofList withVarNames

        freeNamesWith
            (fun n ir _ ->
                if Set.contains n names then
                    failwithf
                        $"'%s{Name.text n}' at %s{Lexer.formatPos ir} is a (:with ...) variable, and a loop variable is not in scope after the loop: the finish block is reached from every exit, and an inner level's variables do not exist at an exit taken from an outer one. Carry it out with an accumulator — (:acc last (folding 0 %s{Name.text n})) — and name that in the '=>' instead.")
            false
            Set.empty
            e

    /// Whether no exit of this `(loop ...)` leads to its finish block, and one
    /// leaves it with a value. The finish block is reached when the first
    /// level runs out (an inner level running out goes on with the level above
    /// it), and by a `:finish` without a value, a `:final` and a `:finish-let`
    /// at any depth. A `:with` without an end test, or with `#f`, never runs
    /// out; any other driver may.
    let finishUnreachable =
        let rec reachesFinish (cls: LoopClause list) =
            cls
            |> List.exists (function
                | LFinish(_, None, _)
                | LFinal _
                | LRefutableLet(_, _, true, _) -> true
                | LSubloopForm(inner, _, _) -> reachesFinish inner
                | _ -> false)

        let firstLevelEnds =
            List.zip levelOf clauses
            |> List.exists (fun (level, c) ->
                level = 0
                && match c with
                   | LFor _
                   | LTestDriver _ -> true
                   | LWith(_, _, _, None, _)
                   | LWith(_, _, _, Some(SAtom { Token = BoolLit false }), _) -> false
                   | LWith _ -> true
                   | _ -> false)

        let rec leavesWithValue (cls: LoopClause list) =
            cls
            |> List.exists (function
                | LFinish(_, Some _, _) -> true
                | LSubloopForm(inner, _, _) -> leavesWithValue inner
                | _ -> false)

        not isSub
        && finishForm.IsNone
        && not firstLevelEnds
        && not (reachesFinish clauses)
        && leavesWithValue clauses

    let finishBlockBody =
        // `:final`'s accumulator is not the author's and has no business in the
        // result, so only the declared ones are delivered or even finished.
        let declared = accInfo |> List.filter (fun slot -> not slot.Hidden)

        let result =
            match finishForm with
            | Some e ->
                let parsed = fns.Expr e
                rejectWithInFinish parsed
                parsed
            | None ->
                match declared with
                // A loop that leaves only by `(:finish test value)`: the finish
                // block is never reached, so it has no value to give and no
                // type to impose on the values. A call that does not return
                // takes the type of the `:finish` values.
                | [] when finishUnreachable ->
                    call defPanicWithName [ EString("a loop reached its end, which no exit of it leads to", r) ] r
                // Nothing to deliver: a loop with no accumulators and no `=>`
                // is pure effect, and types as `void` rather than as unit so
                // that it can be the body of a `void` function. `when` is the
                // language's only void-typed expression form, and with a
                // constant-false condition it is also the emptiest one.
                | [] -> EWhen(EBool(false, r), ETuple([], r), false, r)
                | [ slot ] -> EIdent(slot.Name, slot.Range)
                | _ -> ETuple(declared |> List.map (fun slot -> EIdent(slot.Name, slot.Range)), r)

        List.foldBack
            (fun slot acc ->
                ELet(
                    slot.Name,
                    false,
                    [],
                    None,
                    call (Name.ofString "collector-finish") [ EIdent(slot.Collector, slot.Range); EIdent(slot.Name, slot.Range) ] slot.Range,
                    acc,
                    slot.Range
                ))
            declared
            result

    /// Ending this group normally: hand the accumulators as they stand to the
    /// finish member. They are in scope under their own names at every exit,
    /// whether as a slot or as a rebinding an `:acc` clause made earlier this
    /// iteration.
    ///
    /// `aliases` is `jumpWith`'s, for an exit taken inside user code that
    /// binds one of those names.
    let ownFinishAliased (aliases: Map<Name, Name>) (cr: Range) =
        EApp(
            EIdent(exitName, cr),
            carriedSlots @ accNames @ subCollectors
            |> List.map (fun n -> EIdent(Map.tryFind n aliases |> Option.defaultValue n, cr)),
            cr
        )

    let ownFinish (cr: Range) = ownFinishAliased Map.empty cr

    /// Leaving the whole loop from level `level`. Inside a `:subloop` form that
    /// is the enclosing loop's finish, and the form's accumulators are dropped.
    /// Every live cursor is ended on the way: this group's here, and the
    /// enclosing loop's in its own `finishBlockAliased`.
    let finishBlockAliased (aliases: Map<Name, Name>) (level: int) (cr: Range) =
        ending
            (groupCursors level)
            cr
            (match ctx.OuterFinish with
             | Some outer -> outer aliases cr
             | None -> ownFinishAliased aliases cr)

    let finishBlock (level: int) (cr: Range) = finishBlockAliased Map.empty level cr

    /// A `:subloop` form's finish member: its accumulators finished, its export
    /// bound, and then the clauses after the form. Only the accumulators the
    /// author named are finished, since only those can be exported or read.
    let subExitBody =
        let named = accInfo |> List.filter (fun slot -> slot.Named)

        let resume =
            match ctx.Resume with
            | Some resume -> resume r
            | None -> EBool(false, r)

        let exported =
            match ctx.Export with
            | Some(name, e) ->
                let parsed = fns.Expr e
                rejectWithInFinish parsed
                ELet(name, false, [], None, parsed, resume, getRange e)
            | None -> resume

        List.foldBack
            (fun slot acc ->
                ELet(
                    slot.Name,
                    false,
                    [],
                    None,
                    call (Name.ofString "collector-finish") [ EIdent(slot.Collector, slot.Range); EIdent(slot.Name, slot.Range) ] slot.Range,
                    acc,
                    slot.Range
                ))
            named
            exported

    /// Steps one accumulator, then carries on.
    let stepAcc (slot: AccSlot) (rest: Expr) =
        let cr = slot.Range

        let stepped =
            call (Name.ofString "collector-step") [ EIdent(slot.Collector, cr); EIdent(slot.Name, cr); fns.Expr slot.StepForm ] cr

        let value =
            match slot.Modifier with
            | None -> stepped
            | Some cond -> EIf(fns.Expr cond, stepped, EIdent(slot.Name, cr), cr)

        ELet(slot.Name, false, [], None, value, rest, cr)

    // The finish member. A loop's calls nothing, so `LetRecify` gives it a
    // component of its own and it is bound ahead of the loop rather than
    // becoming a member of a level's group — which costs one call on the way
    // out and saves a copy of the block at every other exit. A form's resumes
    // the level holding the form, so it is a member of that level's group. A
    // `Nested` form's gives the exports, and is bound ahead of the form.
    let exitMember =
        let args = carriedSlots @ accNames @ subCollectors |> List.map (fun n -> MandatoryArg(n, None))
        (exitName, true, args, None, (if isSub then subExitBody else finishBlockBody))

    /// The members of level `i`'s group: the level's member and the members of
    /// its `:subloop` forms. Set once the clauses can be built; see
    /// `levelGroupOf`. A cell, because entering a level builds it, and the
    /// clauses that enter it are built from the levels around it.
    let levelGroup : (int -> (Name * bool * DefunArg list * FType option * Expr) list) ref =
        ref (fun _ -> failwith "internal error: a loop level was entered before the levels were built")

    /// Entering level `i` from its parent: its sequences are evaluated *here*,
    /// because an inner sequence usually names an outer loop variable and so is
    /// not loop-invariant; its cursors are freshly started from them.
    ///
    /// The sequences are bound to temporaries first — the jump needs their
    /// values, and `start` needs them too, so evaluating the expression twice
    /// would be both wrong and slow.
    /// Its `:with` clauses take their `start` here too, for the same reason and
    /// on the same edge as a cursor's: `start` is per *entry to the level that
    /// owns the clause*, so a `:with` inside a subloop is reset on every entry
    /// to that subloop. This is the opposite of an accumulator, which is hoisted
    /// and persists across the outer iterations.
    ///
    /// `extra` fills more slots on the same jump: a `:subloop` form's
    /// accumulators, which start over on each entry to the form.
    ///
    /// Level `i` > 0 is a loop of its own, made here: a group of its member
    /// (and the members of its `:subloop` forms), entered by a call. Every
    /// value the call gives is bound to a temporary first, in slot order, so
    /// that the call's arguments are names whose types are known when the
    /// member's body is checked, as they were when the level was entered by a
    /// jump from a member checked before it. A `:subloop` form's level 0 is a
    /// member beside the level holding the form, and is entered by a jump. A
    /// `Nested` form's level 0 is a loop of its own as level `i` > 0 is, and
    /// its group also holds the form's finish member.
    let enterLevelWith (i: int) (extra: Map<Name, Expr>) (cr: Range) =
        let temps = levels[i].Fors |> List.map (fun _ -> Gensym.fresh "loopenter")

        let overrides =
            (List.map2 (fun sn t -> sn, EIdent(t, cr)) levels[i].SeqNames temps)
            @ (List.map2 (fun cn t -> cn, call (Name.ofString "iterable-start") [ EIdent(t, cr) ] cr) levels[i].CurNames temps)
            @ (List.zip levels[i].WithNames levels[i].Withs
               |> List.map (fun (slot, (_, start, _, _, _)) -> slot, fns.Expr start))
            @ Map.toList extra
            |> Map.ofList

        let entry =
            if i = 0 && not ctx.Nested then
                jump i overrides cr
            else
                let group = if i = 0 then levelGroup.Value 0 @ [ exitMember ] else levelGroup.Value i

                let inits =
                    slotNames i
                    |> List.choose (fun n ->
                        Map.tryFind n overrides
                        |> Option.map (fun e ->
                            match e with
                            | EIdent _ -> n, None, e
                            | _ -> n, Some(Gensym.fresh "loopinit"), e))

                let named =
                    inits
                    |> List.map (fun (n, t, e) ->
                        match t with
                        | Some t -> n, EIdent(t, cr)
                        | None -> n, e)
                    |> Map.ofList

                List.foldBack
                    (fun (_, t, e) acc ->
                        match t with
                        | Some t -> ELetMono(t, e, acc, cr)
                        | None -> acc)
                    inits
                    (ELetRec(group, jump i named cr, cr))

        List.foldBack
            (fun (t, (_, sequence, fr)) acc -> ELetMono(t, fns.Expr sequence, acc, fr))
            (List.zip temps levels[i].Fors)
            entry

    let enterLevel (i: int) (cr: Range) = enterLevelWith i Map.empty cr

    /// Leaving level `i`: level 0 is the end of the group, and any other level
    /// hands back to its parent with the parent's cursors advanced — the same
    /// edge an `:abandon` takes.
    let exitLevel (i: int) (cr: Range) =
        if i = 0 then ownFinish cr else advanceLevel (i - 1) cr

    // Filled by `buildClauses` at each `:subloop` form: the form's members and
    // the member resuming after it, and the form's collectors.
    //
    // The members go into the group of the level holding the form, beside the
    // level's own member. `levelGroup` gives each level a list of its own while
    // its body is built, which is why this is a cell: building a level builds
    // the levels inside it on the way.
    let extraMembers = ref (ResizeArray<Name * bool * DefunArg list * FType option * Expr>())
    let extraHoisted = ResizeArray<Name * Expr * Range>()

    /// The names a member body has bound ahead of level `i`'s clauses: the
    /// level's `:for` variables, and the parts of every tuple-pattern `:with`
    /// up to it. With the slots, they are what a `:subloop` form in the level
    /// carries.
    let levelLocals (i: int) =
        (levels[i].Fors |> List.collect (fun (p, _, _) -> patternNames p))
        @ (levels[i].IterOrder |> List.collect (function DAs(p, _, _, _) -> patternNames p | _ -> []))
        @ [ for j in 0..i do
                for (p, _, _, _, _) in levels[j].Withs do
                    match p with
                    | SAtom { Token = Symbol _ } -> ()
                    | _ -> yield! patternNames p ]

    // The clauses of one level, in order. The last of them falls into the next
    // level if there is one, and otherwise into the next iteration of this one —
    // unless a named loop's final `:do` has taken that edge over.
    //
    // `locals` are the names bound so far in this iteration of the level, which
    // a `:subloop` form carries along with the level's slots.
    /// The names bound on the way to the tail positions of a named loop's final
    /// `:do`: the places `continueEdge` looks for the jump.
    let rec edgeBinders (e: Expr) : Name list =
        match e with
        | EIf(_, t, f, _) -> edgeBinders t @ edgeBinders f
        | ELet(n, _, _, _, _, body, _) -> n :: edgeBinders body
        | ELetTuple(names, _, body, _) -> names @ edgeBinders body
        | ELetRec(bindings, body, _) -> (bindings |> List.map (fun (n, _, _, _, _) -> n)) @ edgeBinders body
        | ELetMutable(n, _, _, body, _) -> n :: edgeBinders body
        | _ -> []

    let rec buildClauses (level: int) (cs: LoopClause list) (accsLeft: AccSlot list) (locals: Name list) =
        let continueEdgeOf (cr: Range) =
            if level < maxLevel then enterLevel (level + 1) cr else advanceLevel level cr

        let next tl = buildClauses level tl accsLeft locals

        match cs with
        | [] -> continueEdgeOf r

        | LLet(pat, value, cr) :: tl ->
            bindLoopPattern pat (fns.Expr value) (buildClauses level tl accsLeft (locals @ patternNames pat)) cr

        // The `:let` whose pattern may fail. `bindLoopPattern` refuses one of
        // these because it has nowhere to send the failure; the second arm is
        // that somewhere.
        //
        // Clauses above it have already run, so an accumulator stepped before
        // this one keeps what it was given — the same as `:when` and `:finish`.
        | LRefutableLet(pat, value, stops, cr) :: tl ->
            let missed = if stops then finishBlock level cr else advanceLevel level cr

            EMatch(
                fns.Expr value,
                [ fns.Pattern pat, None, buildClauses level tl accsLeft (locals @ refutableNames pat)
                  PWildcard cr, None, missed ],
                cr
            )

        // A nested loop that no exit leaves outward and that does not yield
        // (see `staysInGroup`): `(:let exports (loop ...))` run where it
        // stands. It is a loop of its own in value
        // position, which reads this level's names where they are bound, and
        // its finish gives the exports. The clauses after it follow it here.
        | LSubloopForm(subClauses, export, cr) :: tl when not (staysInGroup subClauses) ->
            let exports = subloopExports subClauses export

            let value (vr: Range) =
                match exports with
                | [ n ] -> EIdent(n, vr)
                | ns -> ETuple(ns |> List.map (fun n -> EIdent(n, vr)), vr)

            let sub =
                buildGroup
                    fns
                    cr
                    None
                    None
                    { Carried = slotNames level @ locals |> List.distinct
                      Nested = true
                      OuterFinish = Some(fun _ _ -> failwith "internal error: a nested :subloop form left the loop")
                      AbandonSubloop = None
                      Resume = Some value
                      Export = export
                      Live = ctx.Live @ groupCursors level
                      Guards = ctx.Guards }
                    subClauses

            extraHoisted.AddRange sub.Hoisted
            let rest = buildClauses level tl accsLeft (locals @ exports |> List.distinct)

            match exports with
            | [ n ] -> ELetMono(n, sub.Entry, rest, cr)
            | [] -> ELet(Name.ofString "_", false, [], None, sub.Entry, rest, cr)
            | ns -> ELetTuple(ns, sub.Entry, rest, cr)

        // A nested loop. Its levels are members of this group; entering it is a
        // jump to its level 0, and its finish jumps to a member that runs the
        // clauses after it with the exports bound. Both carry this level's
        // slots and the names bound so far, so the clauses after the form see
        // what they would have seen without it.
        | LSubloopForm(subClauses, export, cr) :: tl ->
            let exports = subloopExports subClauses export
            let carried = slotNames level @ locals |> List.distinct
            let resumeParams = (carried |> List.filter (fun n -> not (List.contains n exports))) @ exports
            let resumeName = Gensym.fresh "looplevel"

            let sub =
                buildGroup
                    fns
                    cr
                    None
                    None
                    { Carried = carried
                      Nested = false
                      OuterFinish = Some(fun aliases fr -> finishBlockAliased aliases level fr)
                      AbandonSubloop = Some(fun ar -> advanceLevel level ar)
                      Resume =
                        Some(fun rr -> EApp(EIdent(resumeName, rr), resumeParams |> List.map (fun n -> EIdent(n, rr)), rr))
                      Export = export
                      Live = ctx.Live @ groupCursors level
                      Guards = ctx.Guards }
                    subClauses

            // Members are checked in order, and a slot's type comes from the
            // jump that enters its member. So the form's members follow the one
            // entering the form, and the resume member — which enters what comes
            // after — precedes the members of any form after this one.
            let mine = extraMembers.Value
            mine.AddRange sub.Members
            extraHoisted.AddRange sub.Hoisted
            let at = mine.Count

            let resumeBody =
                buildClauses level tl accsLeft (locals @ exports |> List.distinct)

            mine.Insert(at, (resumeName, true, resumeParams |> List.map (fun n -> MandatoryArg(n, None)), None, resumeBody))
            sub.Entry

        // Ends the nearest `:subloop` form as if it had run out: exports from
        // the accumulators as they stand, then the clauses after the form.
        | LFinishSubloop(cond, cr) :: tl ->
            if not isSub then
                failwithf
                    $"(:finish-subloop ...) at %s{Lexer.formatPos cr} is only allowed inside a (:subloop ...) form. Use (:finish test) to end the loop, or (:abandon test) to end the current level."

            EIf(fns.Expr cond, ending (groupCursors level) cr (ownFinish cr), next tl, cr)

        // Drops the nearest `:subloop` form and its accumulators, and goes to
        // the next iteration of the level holding it.
        | LAbandonSubloop(cond, cr) :: tl ->
            match ctx.AbandonSubloop with
            | Some abandon -> EIf(fns.Expr cond, ending (groupCursors level) cr (abandon cr), next tl, cr)
            | None ->
                failwithf
                    $"(:abandon-subloop ...) at %s{Lexer.formatPos cr} is only allowed inside a (:subloop ...) form. Use (:abandon test) to end the current level, or (:when test) to skip an iteration."

        // In a named loop the *final* `:do` owns the continue edge: if it tail
        // calls the loop, that is the jump, and if it completes without one the
        // loop leaves through the finish block like any other exit.
        //
        // The jump in it may sit inside user code that binds one of the slot
        // names — `(let ((total 1000)) (lp))` — and a slot the call does not
        // override has to carry the iteration's value, not that binding. Each
        // such name is read through an alias bound before the user code.
        //
        // The `:do` is a body, so a `def` in it binds over the forms after it,
        // the jump included. `continueEdge` follows the body's lets to the
        // jump, and refuses the loop name in any form that is not the jump.
        | [ LDo(exprs, cr) ] when userLoopName.IsSome && level = maxLevel ->
            let name = userLoopName.Value
            let body = fns.Body exprs cr

            // In the order of the slots' text, which is the order the fresh
            // names are drawn and the bindings are nested in.
            let aliasList =
                Set.intersect (Set.ofList (edgeBinders body)) (Set.ofList (slotNames level))
                |> Name.sortByText
                |> List.map (fun n -> n, Gensym.fresh (Name.text n))

            let aliases = Map.ofList aliasList

            List.foldBack
                (fun (slot, alias) acc -> ELet(alias, false, [], None, EIdent(slot, cr), acc, cr))
                aliasList
                (continueEdge aliases level name body cr)

        // A body, as a `let`'s is: a `def` in it scopes over the forms after
        // it in the same `:do`, and no further.
        | LDo([], _) :: tl -> next tl
        | LDo(exprs, cr) :: tl -> ELet(Name.ofString "_", false, [], None, fns.Body exprs cr, next tl, cr)

        // Skips the rest of *this* iteration of *this* level. Clauses above it
        // have already run, so an accumulator stepped before it keeps what it
        // was given.
        | LWhen(cond, cr) :: tl ->
            EIf(fns.Expr cond, next tl, advanceLevel level cr, cr)

        // Abandons this level and resumes the enclosing one — an early return
        // from a level, not an iteration skip. At level 0 the two would
        // coincide, which is a coincidence rather than a definition.
        | LAbandon(cond, spelled, cr) :: tl ->
            if level = 0 then
                let instead = if isSub then "`:abandon-subloop`" else "`:finish`"
                failwithf $"`:%s{Name.text spelled}` has no level above here; use %s{instead}.\n  at %s{Lexer.formatPos cr}"

            EIf(fns.Expr cond, ending (levelCursors level) cr (exitLevel level cr), next tl, cr)

        // Leaves the whole loop from any level. Accumulators stepped earlier in
        // this iteration keep what they were given. With a value, the value is
        // the result in place of the finish block's.
        //
        // The value sits under an `if #f` whose other arm is the finish block,
        // so its type is checked against the loop's result type here, at this
        // clause. Left in tail position on its own, a mismatch would be found
        // only where the level's branches meet, and reported at the loop.
        // `Simplify` removes the dead arm.
        | LFinish(cond, value, cr) :: tl ->
            let leave =
                match value with
                | None -> finishBlock level cr
                | Some v ->
                    EIf(
                        EApp(EResolved(finishValueMarker, cr), [], cr),
                        finishBlock level cr,
                        ending (ctx.Live @ groupCursors level) cr (fns.Expr v),
                        cr
                    )

            EIf(fns.Expr cond, leave, next tl, cr)

        // Records the verdict in the hidden accumulator and nothing else. It is
        // read at the head of the next iteration, before anything of it runs:
        // see `levelMembers`.
        | LFinal _ :: tl ->
            match accsLeft with
            | slot :: restAcc -> stepAcc slot (buildClauses level tl restAcc locals)
            | [] -> failwith "internal error: :final without its accumulator"

        | LAcc _ :: tl ->
            match accsLeft with
            | slot :: restAcc -> stepAcc slot (buildClauses level tl restAcc locals)
            | [] -> failwith "internal error: accumulator clause without its info"

        | (LFor _ | LWith _ | LTestDriver _ | LAs _ | LSubloop _) :: _ -> failwith "internal error: clause should have been rejected"

    /// Rewrites the tail positions of a named loop's final `:do`.
    ///
    /// Every tail position either *is* a call to the loop — which becomes the
    /// jump, keeping it a tail call so it can be one — or is not, in which case
    /// it runs for its effect and the loop leaves through the finish block.
    and continueEdge (aliases: Map<Name, Name>) (level: int) (name: Name) (e: Expr) (cr: Range) : Expr =
        match e with
        | EApp(EIdent(n, ir), args, ar) when n = name ->
            for a in args do
                rejectLoopName name a

            advanceLevelAliased aliases level (parseOverrides name args ir) ar

        | EIf(cond, t, f, ir) ->
            rejectLoopName name cond
            EIf(cond, continueEdge aliases level name t cr, continueEdge aliases level name f cr, ir)

        | ELet(n, isFun, args, ann, value, body, ir) ->
            rejectLoopName name value
            ELet(n, isFun, args, ann, value, continueEdge aliases level name body cr, ir)

        | ELetTuple(names, value, body, ir) ->
            rejectLoopName name value
            ELetTuple(names, value, continueEdge aliases level name body cr, ir)

        // The definitions of a body in the `:do`.
        | ELetRec(bindings, body, ir) ->
            for (_, _, _, _, value) in bindings do
                rejectLoopName name value

            ELetRec(bindings, continueEdge aliases level name body cr, ir)

        | ELetMutable(n, ann, value, body, ir) ->
            rejectLoopName name value
            ELetMutable(n, ann, value, continueEdge aliases level name body cr, ir)

        // Anything else completes, and then the loop is over. That includes a
        // `def` whose pattern can fail: its failure part gives the body a value
        // of its own, which would not reach the finish block.
        | other ->
            rejectLoopName name other
            ELet(Name.ofString "_", false, [], None, other, finishBlockAliased aliases level cr, cr)

    /// `(lp #:name expr ...)` — the slots the call overrides.
    and parseOverrides (name: Name) (args: Expr list) (cr: Range) : Map<Name, Expr> =
        let rec go acc rest =
            match rest with
            | [] -> acc
            | EKeyword(k, kr) :: value :: tl ->
                if not (List.contains k overridableAccNames || List.contains k overridableWithNames) then
                    let known = overridableAccNames @ overridableWithNames |> List.map Name.text |> String.concat ", "

                    let known = if known = "" then "(none)" else known

                    failwithf
                        $"'%s{Name.text name}' at %s{Lexer.formatPos kr} has no slot called '#:%s{Name.text k}'. A named loop can override the slots it carries — %s{known} — but not a (:for ...) variable, which is derived from its cursor rather than carried. A variable you want to jump ahead is a (:with ...), not a (:for ...)."

                go (Map.add k value acc) tl
            | EKeyword(k, kr) :: [] -> failwithf $"'#:%s{Name.text k}' at %s{Lexer.formatPos kr} has no value"
            | other :: _ ->
                let orr = exprRange other
                failwithf
                    $"'%s{Name.text name}' at %s{Lexer.formatPos orr} takes only keyword arguments: write ('%s{Name.text name}') to advance everything, or ('%s{Name.text name}' #:acc expr) to override one accumulator."

        go Map.empty args

    /// The loop name is a jump target, not a value: it has no lowering anywhere
    /// but tail position, so anything else is refused where it is written.
    and rejectLoopName (name: Name) (e: Expr) : unit =
        let rec go (x: Expr) =
            match x with
            | EIdent(n, ir) when n = name ->
                failwithf
                    $"'%s{Name.text name}' at %s{Lexer.formatPos ir} is a loop name, which may only be tail called from the loop's last (:do ...). It is a jump, so it cannot be used as a value or called from anywhere else."
            | _ -> exprChildren x |> List.iter go

        go e

    let bindCurrents (i: int) (inner: Expr) =
        List.foldBack
            (fun ((pat, _, cr), (sn, cn)) acc ->
                bindLoopPattern pat (call (Name.ofString "iterable-current") [ EIdent(sn, cr); EIdent(cn, cr) ] cr) acc cr)
            (List.zip levels[i].Fors (List.zip levels[i].SeqNames levels[i].CurNames))
            inner

    /// Destructures the tuple-pattern `:with` slots of level `i`.
    ///
    /// A plain identifier needs nothing — it names its own slot, so it is
    /// already a parameter. Only a tuple pattern has a gensym slot to unpack.
    /// An inner level is nested in this level's member, so it reads the parts
    /// bound here.
    ///
    /// This wraps the whole member body, ahead of the termination test, because
    /// a `:with`'s `end` is tested before anything else runs and names its own
    /// variable. It deliberately does not reach the `:for` elements: those come
    /// from `current`, which `bindCurrents` binds only once the test has passed.
    let bindWiths (i: int) (inner: Expr) =
        let tuplePatterned =
            List.zip levels[i].WithNames levels[i].Withs
            |> List.filter (fun (_, (p, _, _, _, _)) ->
                match p with
                | SAtom { Token = Symbol _ } -> false
                | _ -> true)

        List.foldBack
            (fun (slot, (pat, _, _, _, wr)) acc -> bindLoopPattern pat (EIdent(slot, wr)) acc wr)
            tuplePatterned
            inner

    // One member per level, each a loop of its own, nested in the member of
    // the level around it at the place that enters it. Every level transition
    // is a tail call by construction: entering a level is the call that starts
    // its loop, and leaving it is a jump to a loop around it, which
    // `LoopLowering` gives the depth of and `Codegen` emits as a `goto` to the
    // top of that loop. So each level is a `while` of its own in the C#, with
    // no dispatch between levels and no copies of an enclosing level's
    // variables.
    let asArgs (names: Name list) = names |> List.map (fun n -> MandatoryArg(n, None))

    // The level's member, then the members its `:subloop` forms added, so a
    // member is checked after the one that enters it.
    let levelGroupOf (i: int) =
        let lvl = levels[i]
        let saved = extraMembers.Value
        extraMembers.Value <- ResizeArray()

        try
            let accsHere = accInfo |> List.filter (fun slot -> slot.Level = lvl.Index)

            // A level that one driver ends was ended by that driver's `done?`,
            // so nothing is left to end. With several, the one that ended the
            // level is not known here, and the others have not reached their
            // end, so every cursor is ended; `iterable-end` after `done?`
            // answered true does nothing.
            let enders =
                lvl.IterOrder
                |> List.filter (function
                    | DWith wi ->
                        let (_, _, _, endCond, _) = lvl.Withs[wi]
                        endCond.IsSome
                    | DFor _
                    | DTest _ -> true
                    | DAs _ -> false)
                |> List.length

            // With one driver, its cursor is exhausted and only its guard cell
            // is cleared.
            let exhaustedExit =
                if enders > 1 then
                    ending (levelCursors lvl.Index) r (exitLevel lvl.Index r)
                else
                    List.foldBack (fun cn acc -> released cn r acc) lvl.CurNames (exitLevel lvl.Index r)

            let body =
                bindCurrents lvl.Index (buildClauses lvl.Index lvl.Others accsHere (levelLocals lvl.Index))

            // A group with an `(:as ...)` is a chain in clause order: each
            // driver's end, and each binding around what comes after it, so
            // that the tests after a binding and the level's clauses read it,
            // and it is evaluated once a step. A group without one keeps the
            // one test of all its ends.
            let iteration =
                if lvl.IterOrder |> List.exists (function DAs _ -> true | _ -> false) then
                    let rec chain (ds: Driver list) =
                        match ds with
                        | [] -> body
                        | DAs(pat, value, forsBefore, ar) :: rest ->
                            bindForsNamed lvl.Index forsBefore value (bindLoopPattern pat (fns.Expr value) (chain rest) ar)
                        | d :: rest ->
                            match driverEnds lvl.Index d with
                            | Some(ends, er) -> EIf(ends, exhaustedExit, chain rest, er)
                            | None -> chain rest

                    chain lvl.IterOrder
                else
                    EIf(exhausted lvl.Index, exhaustedExit, body, r)

            // `(:final test)` ends the loop after the iteration in which the
            // test held. So its verdict is read here, at the head of the next
            // iteration, before the termination test pulls an element and
            // before any clause runs for it. Every way back to this level or
            // an inner one comes through a member head, so an iteration that
            // ends early — a `:when`, a named loop's jump — is seen too. A
            // level outside the `:final`'s reads it as well, for an inner level
            // left through its parent.
            //
            // One test per iteration, as when it was read at the clause.
            let finals = accInfo |> List.filter (fun slot -> slot.Hidden && slot.Level >= lvl.Index)

            let headed =
                List.foldBack
                    (fun (slot: AccSlot) rest ->
                        EIf(EIdent(slot.Name, slot.Range), finishBlock lvl.Index slot.Range, rest, slot.Range))
                    finals
                    iteration

            // The level's cursors are live from here, for the guard. The cells
            // are written on each iteration, because a cursor can be a new
            // value after each `iterable-next`.
            let live =
                List.foldBack2
                    (fun sn cn acc ->
                        let value = call (Name.ofString "Some") [ ETuple([ EIdent(sn, r); EIdent(cn, r) ], r) ] r
                        ELet(Name.ofString "_", false, [], None, ESet(cellOf cn, value, r), acc, r))
                    lvl.SeqNames
                    lvl.CurNames
                    headed

            let withsBound = bindWiths lvl.Index live

            // A member that yields is a producer `SeqFusion` may splice a
            // consumer into, at the yield. A consumer that stops early there
            // must end this member's live cursors, and after `TraitInline`
            // nothing can make an `iterable-end` call for them any more. So
            // the calls are made here, in a local function `SeqFusion` calls
            // in place of the consumer's own. `SeqFusion` removes every one,
            // called or not, so none reaches the output.
            let yields =
                lvl.Others
                |> List.exists (fun c ->
                    let forms =
                        match c with
                        | LDo(es, _) -> es
                        | LLet(_, v, _)
                        | LRefutableLet(_, v, _, _) -> [ v ]
                        | _ -> []

                    forms
                    |> List.exists (fun f ->
                        let names = sexprSymbols f
                        Set.contains (Name.ofString "yield") names || Set.contains (Name.ofString "yield-from") names))

            let body =
                if yields then
                    let unitExpr = EWhen(EBool(false, r), ETuple([], r), false, r)
                    let ends = ending (ctx.Live @ groupCursors lvl.Index) r unitExpr
                    ELet(Gensym.fresh "loopends", true, [], None, ends, withsBound, r)
                else
                    withsBound

            (lvl.Member, true, asArgs (slotNames lvl.Index), None, body)
            :: List.ofSeq extraMembers.Value
        finally
            extraMembers.Value <- saved

    levelGroup.Value <- levelGroupOf

    // A `Nested` form's entry builds its group; see `enterLevelWith`.
    let members = if ctx.Nested then [] else levelGroupOf 0 @ [ exitMember ]

    // A loop's collectors are made once, before it starts: an accumulator of
    // the loop, a bare `(:subloop)`'s included, starts once and runs to the
    // end, so its collector cannot see a loop variable.
    let collectors =
        accInfo |> List.map (fun slot -> slot.Collector, slot.CollectorExpr, slot.Range)

    if isSub then
        // A form's level 0 is entered like an inner level, its sequences
        // evaluated on every entry, and its accumulators start over, from
        // collectors made on the entry, where the enclosing level's variables
        // are in scope. They fill the form's collector slots by name.
        let inits =
            accInfo
            |> List.map (fun slot -> slot.Name, call (Name.ofString "collector-init") [ EIdent(slot.Collector, slot.Range) ] slot.Range)
            |> Map.ofList

        let entry =
            List.foldBack
                (fun (slot: AccSlot) acc -> ELetMono(slot.Collector, slot.CollectorExpr, acc, slot.Range))
                accInfo
                (enterLevelWith 0 inits r)

        { Members = members
          Entry = entry
          Hoisted = List.ofSeq extraHoisted }
    else
        // In `slotNames 0`'s order: level 0's cursors, then its `:with` slots,
        // then the accumulators.
        let initialArgs =
            (levels[0].SeqNames
             |> List.map (fun sn -> call (Name.ofString "iterable-start") [ EIdent(sn, r) ] r))
            @ (levels[0].Withs |> List.map (fun (_, start, _, _, _) -> fns.Expr start))
            @ (accInfo |> List.map (fun slot -> call (Name.ofString "collector-init") [ EIdent(slot.Collector, slot.Range) ] slot.Range))

        // Level 0's sequences are loop-invariant and evaluated once, outside.
        // An inner level's usually names an outer loop variable, so it is
        // evaluated at the entering jump instead.
        let sequences =
            List.zip levels[0].SeqNames levels[0].Fors
            |> List.map (fun (sn, (_, sequence, cr)) -> sn, fns.Expr sequence, cr)

        { Members = members
          Entry = EApp(EIdent(levels[0].Member, r), initialArgs, r)
          Hoisted = sequences @ collectors @ List.ofSeq extraHoisted }

