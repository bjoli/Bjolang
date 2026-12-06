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

module Bjolang.Simplify

open Bjolang.TypedAST

/// Cleans up what trait inlining leaves behind around a local bound to a union
/// case, as in the collector of a `(loop ... (:acc ...))`:
///
///   * A `match` on the local picks its arm at compile time.
///   * A local nothing reads, whose value has no effects, is dropped.
///   * An `if` on a literal condition is replaced by the arm it takes.
///   * `(if c #f #t)`, as `(not c)` is once spliced, is `!c` (see
///     `strictNot`), `(if c #t #f)` is `c`, and `!!c` is `c`. An `if` on
///     `!c` keeps its arms in their order: C# tests `!c` with the opposite
///     branch, at no cost, and the order of the arms is the order the JIT
///     lays the code out in.
///   * A loop guard (see `LoopDesugar.guardLoop`) whose `iterable-cleanup` calls
///     do nothing once spliced is removed: the `try`, the cells and the
///     stores into them. The loop is then in the position it had without the
///     guard, which `LoopLowering` needs to emit it inline.
///   * A local function that only returns its arguments, as a loop's
///     `loopexit` is for `folding`, is replaced by them at each call.
///   * A record that is made at a binding and only read, as the `Range` of a
///     loop over `(range a b)`, becomes a local for each field.
///   * A local that is a copy of a name that nothing assigns is that name.
///
/// The last two make the C# method smaller, and the JIT inlines a smaller
/// method into more callers.
///
/// Runs on the typed tree before `Lowering`, which turns matches into type
/// tests that no longer say which case they test for.
///
/// Names are not unique yet at this point, so a binding is only touched when
/// nothing inside its scope binds the same name again.

// ---------------------------------------------------------------------------
// Names
// ---------------------------------------------------------------------------

/// Keyword defaults of a local function sit outside `TypeVisitor.children`.
let private kwDefaults (expr: TypedExpr) : TypedExpr list =
    let ofFun (fn: LocalFun) = fn.KeywordArgs |> List.map (fun (_, _, d) -> d)

    match expr.Node with
    | TLet(_, _, fn, _, _) -> ofFun fn
    | TLetRec(bindings, _) -> bindings |> List.collect (fun (_, _, fn, _) -> ofFun fn)
    | _ -> []

/// Checks whether `pat` binds `name` without allocating an intermediate list.
let rec private patternBinds (name: Name) (pat: TypedPattern) : bool =
    let rec anyIn (pats: TypedPattern list) =
        match pats with
        | [] -> false
        | h :: t -> patternBinds name h || anyIn t

    let rec anyField (fields: (Name * TypedPattern) list) =
        match fields with
        | [] -> false
        | (_, p) :: t -> patternBinds name p || anyField t

    match pat.Node with
    | TPWildcard
    | TPInt _
    | TPString _
    | TPChar _
    | TPBool _
    | TPKeyword _
    | TPSymbol _
    | TPCompare _ -> false
    | TPIdent n -> n = name
    | TPTypeTest(_, binder) ->
        match binder with
        | Some n -> n = name
        | None -> false
    | TPList(items, tailOpt)
    | TPVec(items, tailOpt)
    | TPArray(items, tailOpt) ->
        anyIn items
        || (match tailOpt with
            | Some t -> patternBinds name t
            | None -> false)
    | TPTuple items
    | TPConstruct(_, items)
    | TPOr items
    | TPAnd items -> anyIn items
    | TPRecord(_, fields) -> anyField fields
    | TPApp(_, inner) -> patternBinds name inner
    | TPAs(inner, n) -> n = name || patternBinds name inner

/// Whether `fn` binds `name` as a parameter.
let private funBinds (name: Name) (fn: LocalFun) : bool =
    let rec hasKw (kws: (Name * _ * _) list) =
        match kws with
        | [] -> false
        | (n, _, _) :: t -> n = name || hasKw t

    List.contains name fn.Params
    || hasKw fn.KeywordArgs
    || (match fn.RestArg with
        | Some(n, _) -> n = name
        | None -> false)

/// Whether `expr` binds `name` at its own node.
let private bindsHere (name: Name) (expr: TypedExpr) : bool =
    match expr.Node with
    | TLet(n, _, fn, _, _) -> n = name || funBinds name fn
    | TLetRec(bindings, _) ->
        let rec loop bs =
            match bs with
            | [] -> false
            | (n, _, fn, _) :: t -> n = name || funBinds name fn || loop t

        loop bindings
    | TLetTuple(names, _, _) -> List.contains name names
    | TLetMutable(n, _, _) -> n = name
    | TLambda(args, _) -> List.contains name args
    | TMatch(_, clauses) ->
        let rec loop cs =
            match cs with
            | [] -> false
            | (c: TMatchClause) :: t -> patternBinds name c.Pattern || loop t

        loop clauses
    | TDefMatch(binder, _, _, arms) ->
        let rec loop (as': TDefMatchArm list) =
            match as' with
            | [] -> false
            | a :: t -> patternBinds name a.Pattern || loop t

        patternBinds name binder || loop arms
    | TLoop(members, _) ->
        let rec hasSlot (slots: (Name * _) list) =
            match slots with
            | [] -> false
            | (n, _) :: t -> n = name || hasSlot t

        let rec loop (ms: TLoopMember list) =
            match ms with
            | [] -> false
            | m :: t -> m.LoopName = name || hasSlot m.Slots || List.contains name m.Locals || loop t

        loop members
    | _ -> false

/// Whether some node in `expr` binds `name`.
///
/// Tests each node in place: building each node's binder list was 0.9% of
/// what a compile allocated.
let private rebinds (name: Name) (expr: TypedExpr) : bool =
    let rec go (e: TypedExpr) = bindsHere name e || TypeVisitor.existsChild go e
    go expr

let rec private mentions (name: Name) (expr: TypedExpr) : bool =
    match expr.Node with
    | TIdent(n, _)
    | TSet(n, _)
    | TRecordUpdate(n, _)
    | TRecordSet(n, _) when n = name -> true
    | _ -> TypeVisitor.existsChild (mentions name) expr

// ---------------------------------------------------------------------------
// Values
// ---------------------------------------------------------------------------

type private Ctx =
    { Cases: Set<Name>
      /// The names that a `set!` assigns or a `let-mutable` binds anywhere
      /// in the program. Names are not unique here, so this is by name.
      Written: Set<Name> }

/// `(K a ...)` or a bare nullary `K`, as the case and its arguments.
let private asCase (ctx: Ctx) (expr: TypedExpr) : (Name * TypedExpr list) option =
    match expr.Node with
    | TIdent(k, _) when Set.contains k ctx.Cases -> Some(k, [])
    | TApply({ Node = TIdent(k, _) }, args, []) when Set.contains k ctx.Cases -> Some(k, args)
    | _ -> None

let private isLiteral (expr: TypedExpr) : bool =
    match expr.Node with
    | TInt _
    | TBool _
    | TString _
    | TChar _
    | TKeyword _
    | TSymbol _ -> true
    | _ -> false

/// Evaluating it has no effect, so it may be left out.
let rec private isPure (ctx: Ctx) (expr: TypedExpr) : bool =
    isLiteral expr
    || (match expr.Node with
        | TIdent _ -> true
        | TTupleMake items -> List.forall (isPure ctx) items
        // The empty `void`, which a no-op `iterable-end` or
        // `iterable-cleanup` is once spliced.
        | TWhen({ Node = TBool false }, _, false) -> true
        | _ ->
            match asCase ctx expr with
            | Some(_, args) -> List.forall (isPure ctx) args
            | None -> false)

// ---------------------------------------------------------------------------
// `and` and `or` without a branch
// ---------------------------------------------------------------------------

/// The comparisons and the arithmetic that cannot throw or do anything else
/// at a primitive number type. Division is not here: an integer divided by 0
/// throws.
let private cheapComparisons = set [ "<"; ">"; "<="; ">="; "clr-eq" ] |> Set.map Name.ofString
let private cheapArithmetic = set [ "+"; "-"; "*" ] |> Set.map Name.ofString

/// What `and` and `or` become, which `Codegen` writes as C#'s `&` and `|`.
let strictAnd = Name.ofString "bool-and"
let strictOr = Name.ofString "bool-or"

/// What `(if c #f #t)` becomes, which `Codegen` writes as C#'s `!`. It has no
/// branch, and it is an expression where the `if` would be statements.
let strictNot = Name.ofString "bool-not"

let rec private settled (t: HMType) : HMType =
    match t with
    | TMeta { Value = Some inner } -> settled inner
    | _ -> t

/// A number type whose operators are C#'s own: they do nothing but compute,
/// and the ones in `cheapArithmetic` cannot throw. `decimal` is not one: its
/// addition throws on overflow.
let private isPrimitiveNumber (t: HMType) : bool =
    match settled t with
    | TCon(((Name.Is TypeConstants.Int32Name) | (Name.Is TypeConstants.Int64Name) | (Name.Is TypeConstants.DoubleName) | (Name.Is TypeConstants.SingleName)), []) -> true
    | _ -> false

let private isBool (t: HMType) : bool =
    match settled t with
    | TCon((Name.Is TypeConstants.BooleanName), []) -> true
    | _ -> false

/// The most nodes a side of an `and` or `or` may have to be evaluated when
/// it would not have been: a few comparisons, which cost less than the jump.
[<Literal>]
let private CheapNodes = 9

/// An expression that cannot throw, has no effect, and costs a few
/// instructions: variables, literals, and comparisons and arithmetic of them
/// at primitive number types. Evaluating it when `and` would not have changes
/// nothing a program can see.
let private isCheapAndPure (expr: TypedExpr) : bool =
    let budget = ref CheapNodes

    let rec go (e: TypedExpr) =
        budget.Value <- budget.Value - 1

        budget.Value >= 0
        && (match e.Node with
            | TBool _
            | TInt _ -> true
            // A variable or a value of the module. A function is not one: a
            // reference to one may make a delegate.
            | TIdent(_, []) ->
                (match settled e.Type with
                 | TFun _ -> false
                 | _ -> true)
            | TApply({ Node = TIdent(op, _) }, [ a; b ], []) when Set.contains op cheapComparisons ->
                isPrimitiveNumber a.Type && isPrimitiveNumber b.Type && go a && go b
            | TApply({ Node = TIdent(op, _) }, [ a; b ], []) when Set.contains op cheapArithmetic ->
                isPrimitiveNumber e.Type && isPrimitiveNumber a.Type && isPrimitiveNumber b.Type && go a && go b
            | TApply({ Node = TIdent(op, _) }, [ a; b ], []) when op = strictAnd || op = strictOr -> go a && go b
            | TApply({ Node = TIdent(op, _) }, [ a ], []) when op = strictNot -> go a
            | _ -> false)

    go expr

/// `!c`, at the type of `whole`.
let private notOf (c: TypedExpr) (whole: TypedExpr) : TypedExpr =
    let callee: TypedExpr =
        { Type = TFun([ c.Type ], whole.Type, ESync)
          Range = whole.Range
          Node = TIdent(strictNot, []) }

    { whole with Node = TApply(callee, [ c ], []) }

/// `c` when `expr` is `!c`.
let private (|Not|_|) (expr: TypedExpr) : TypedExpr option =
    match expr.Node with
    | TApply({ Node = TIdent(op, _) }, [ c ], []) when op = strictNot -> Some c
    | _ -> None

/// `a & b` or `a | b`, both sides evaluated, and no branch between them.
let private strictly (op: Name) (a: TypedExpr) (b: TypedExpr) (whole: TypedExpr) : TypedExpr =
    let callee: TypedExpr =
        { Type = TFun([ a.Type; b.Type ], whole.Type, ESync)
          Range = whole.Range
          Node = TIdent(op, []) }

    ({ whole with Node = TApply(callee, [ a; b ], []) }: TypedExpr)

/// A pattern that matches every value of its type: a name, `_`, or a tuple of
/// such patterns.
let rec private isIrrefutable (p: TypedPattern) : bool =
    match p.Node with
    | TPWildcard
    | TPIdent _ -> true
    | TPTuple items -> List.forall isIrrefutable items
    | _ -> false

/// A pattern that only takes a value apart: matching it runs no code.
let rec private isPlainPattern (p: TypedPattern) : bool =
    match p.Node with
    | TPWildcard
    | TPIdent _ -> true
    | TPTuple items
    | TPConstruct(_, items) -> List.forall isPlainPattern items
    | _ -> false

/// Whether the clauses of a match take every value, so that the match cannot
/// fail: one clause is irrefutable, or the clauses are `Some` and `None` with
/// irrefutable parts, as in a loop guard's cleanup.
let private coversAll (clauses: TMatchClause list) : bool =
    let plain = clauses |> List.filter (fun c -> c.Guard.IsNone)

    let caseOf (c: TMatchClause) =
        match c.Pattern.Node with
        | TPConstruct(n, items) when List.forall isIrrefutable items -> Some n
        | _ -> None

    plain |> List.exists (fun c -> isIrrefutable c.Pattern)
    || (let cases = plain |> List.choose caseOf |> Set.ofList
        Set.contains (Name.ofString "Some") cases && Set.contains (Name.ofString "None") cases)

/// The test of a loop guard's cleanup on its yield flag, `(seq-stopped-at-yield?
/// flag)` (see `LoopDesugar.guardLoop`): the flag.
let private (|YieldTest|_|) (expr: TypedExpr) : Name option =
    match expr.Node with
    | TApply({ Node = TIdent((Name.Is "seq-stopped-at-yield?"), _) }, [ { Node = TIdent(flag, _) } ], []) when
        LoopDesugar.isYieldFlag flag
        ->
        Some flag
    | _ -> None

/// Evaluating it has no effect and gives no value: the empty `void`, unit, and
/// bindings, sequences and matches that cannot fail of such expressions. A
/// no-op `iterable-cleanup` in a loop guard's cleanup has this shape once spliced.
let rec private isNoop (ctx: Ctx) (expr: TypedExpr) : bool =
    match expr.Node with
    | TWhen({ Node = TBool false }, _, false) -> true
    | TTupleMake [] -> true
    | TLet((Name.Is "_"), false, fn, value, body) when fn = noParams -> isNoop ctx value && isNoop ctx body
    | TLet(_, false, fn, value, body) when fn = noParams -> isPure ctx value && isNoop ctx body
    | TLetTuple(_, value, body) -> isPure ctx value && isNoop ctx body
    | TMatch(scrutinee, clauses) ->
        isPure ctx scrutinee
        && coversAll clauses
        && clauses
           |> List.forall (fun c -> c.Guard.IsNone && isPlainPattern c.Pattern && isNoop ctx c.Body)
    // A guard's cleanup on its yield flag (`LoopDesugar.guardLoop`).
    | TIf(YieldTest _, a, b) -> isNoop ctx a && isNoop ctx b
    | _ -> false

let private isGuardCell = LoopDesugar.isGuardCell

/// A value the loop guard stores in a cell: `None`, or `Some` of a tuple of
/// names. Storing it has no effect except on the cell.
let private isGuardValue (ctx: Ctx) (expr: TypedExpr) : bool =
    match expr.Node with
    | TIdent _ -> true
    | TApply({ Node = TIdent _ }, [ { Node = TTupleMake items } ], []) -> List.forall (isPure ctx) items
    | _ -> false

/// `body` without the statements that write `cell`, or `None` if `cell`
/// occurs in it in some other way.
let private withoutStores (ctx: Ctx) (cell: Name) (body: TypedExpr) : TypedExpr option =
    let rec strip (e: TypedExpr) : TypedExpr =
        let e = TypeVisitor.mapChildren strip e

        match e.Node with
        | TLet((Name.Is "_"), false, fn, { Node = TSet(n, value) }, rest) when fn = noParams && n = cell && isGuardValue ctx value ->
            rest
        // A statement that did nothing but the store, as a consumer's call
        // of `loopends` is once inlined.
        | TLet((Name.Is "_"), false, fn, value, rest) when fn = noParams && (isPure ctx value || isNoop ctx value) -> rest
        | _ -> e

    let stripped = strip body
    if mentions cell stripped then None else Some stripped

let private letIn (name: Name) (value: TypedExpr) (body: TypedExpr) : TypedExpr =
    { Type = body.Type
      Range = value.Range
      Node = TLet(name, false, noParams, value, body) }

// ---------------------------------------------------------------------------
// Case of a known case
// ---------------------------------------------------------------------------

type private Pick =
    | Take of TypedExpr
    | Skip
    | GiveUp

/// What clause `c` does with a value known to be `(k args ...)`, where `local`
/// names that value.
let private pick (ctx: Ctx) (local: TypedExpr) (k: Name) (args: TypedExpr list) (c: TMatchClause) : Pick =
    match c.Pattern.Node with
    | TPConstruct(n, _) when n <> k && Set.contains n ctx.Cases -> Skip
    | _ when c.Guard.IsSome -> GiveUp
    | TPWildcard -> Take c.Body
    | TPIdent n -> Take(letIn n local c.Body)
    | TPConstruct(n, subs) when n = k && subs.Length = args.Length ->
        let bind (sub: TypedPattern) (arg: TypedExpr) (body: TypedExpr option) =
            body
            |> Option.bind (fun body ->
                match sub.Node with
                | TPWildcard -> Some body
                | TPIdent s -> Some(letIn s arg body)
                | _ -> None)

        match List.foldBack2 bind subs args (Some c.Body) with
        | Some body -> Take body
        | None -> GiveUp
    | _ -> GiveUp

/// Rewrites every `match` on `name` inside `expr` that can be decided, and
/// counts them in `decided`.
let rec private decide
    (ctx: Ctx)
    (decided: int ref)
    (name: Name)
    (k: Name)
    (args: TypedExpr list)
    (expr: TypedExpr)
    : TypedExpr =
    let expr = TypeVisitor.mapChildren (decide ctx decided name k args) expr

    match expr.Node with
    | TMatch({ Node = TIdent(n, _) } as local, clauses) when n = name ->
        let rec first clauses =
            match clauses with
            | [] -> None
            | c :: rest ->
                match pick ctx local k args c with
                | Take body -> Some body
                | Skip -> first rest
                | GiveUp -> None

        match first clauses with
        | Some body ->
            decided.Value <- decided.Value + 1
            { body with Type = expr.Type; Range = expr.Range }
        | None -> expr
    | _ -> expr

/// Binds each `(fresh, arg)` around `inner`, first outermost, so the arguments
/// are evaluated in the order they were written. One nothing reads is dropped
/// when it has no effect.
let private wrapInOrder (ctx: Ctx) (named: (Name * TypedExpr) list) (inner: TypedExpr) : TypedExpr =
    List.foldBack
        (fun (fresh, arg) (acc: TypedExpr) ->
            if not (mentions fresh acc) && isPure ctx arg then acc else letIn fresh arg acc)
        named
        inner

// ---------------------------------------------------------------------------
// A local function that only returns its arguments
// ---------------------------------------------------------------------------

/// The body of a local function that only gives back what it was given: one
/// of its parameters, a tuple of its parameters and literals, or something
/// with no effect and no value. A loop's `loopexit` is one once the
/// collectors' `collector-finish` calls are spliced, as for `folding`.
let private isForwarding (ctx: Ctx) (ps: Name list) (body: TypedExpr) : bool =
    let isParam (e: TypedExpr) =
        match e.Node with
        | TIdent(p, []) -> List.contains p ps
        | _ -> false

    match body.Node with
    | TIdent _ -> isParam body
    | TTupleMake items -> items |> List.forall (fun item -> isParam item || isLiteral item)
    | _ -> isNoop ctx body && ps |> List.forall (fun p -> not (mentions p body))

/// Whether every occurrence of `name` in `expr` is the callee of a call with
/// `arity` arguments, each of which has no effect and does not mention
/// `name`. Then each call can be replaced by the body, and the arguments that
/// the body does not use can be left out.
let rec private onlyCalled (ctx: Ctx) (name: Name) (arity: int) (expr: TypedExpr) : bool =
    match expr.Node with
    | TApply({ Node = TIdent(n, _) }, args, kw) when n = name ->
        kw.IsEmpty
        && args.Length = arity
        && args |> List.forall (fun a -> isPure ctx a && not (mentions name a))
    | TIdent(n, _)
    | TSet(n, _)
    | TRecordUpdate(n, _)
    | TRecordSet(n, _) when n = name -> false
    | _ ->
        TypeVisitor.forallChildren (onlyCalled ctx name arity) expr
        && kwDefaults expr |> List.forall (onlyCalled ctx name arity)

/// `expr` with each call of `name` replaced by `body`, its parameters `ps`
/// replaced by the arguments of the call.
let rec private inlineCalls (name: Name) (ps: Name list) (body: TypedExpr) (expr: TypedExpr) : TypedExpr =
    let expr = TypeVisitor.mapChildren (inlineCalls name ps body) expr

    match expr.Node with
    | TApply({ Node = TIdent(n, _) }, args, []) when n = name ->
        let argOf = List.zip ps args |> Map.ofList

        let substitute (e: TypedExpr) =
            match e.Node with
            | TIdent(p, []) when argOf.ContainsKey p -> argOf[p]
            | _ -> e

        let replaced =
            match body.Node with
            | TIdent _ -> substitute body
            | TTupleMake items -> { body with Node = TTupleMake(List.map substitute items) }
            | _ -> body

        { replaced with Type = expr.Type; Range = expr.Range }
    | _ -> expr

// ---------------------------------------------------------------------------
// A record that is only read
// ---------------------------------------------------------------------------

/// Whether every occurrence of `name` in `expr` reads a field of it. Then the
/// record is not passed on, compared, written or captured whole, and each
/// field can be a local of its own.
let rec private onlyFieldReads (name: Name) (expr: TypedExpr) : bool =
    match expr.Node with
    | TGetField({ Node = TIdent(n, _) }, _) when n = name -> true
    | TIdent(n, _)
    | TSet(n, _)
    | TRecordUpdate(n, _)
    | TRecordSet(n, _) when n = name -> false
    | _ ->
        TypeVisitor.forallChildren (onlyFieldReads name) expr
        && kwDefaults expr |> List.forall (onlyFieldReads name)

/// `expr` with each read of a field of `name` replaced by the local of that
/// field.
let rec private readLocals (name: Name) (locals: Map<Name, TExprNode>) (expr: TypedExpr) : TypedExpr =
    match expr.Node with
    | TGetField({ Node = TIdent(n, _) }, field) when n = name && locals.ContainsKey field ->
        { expr with Node = locals[field] }
    | _ -> TypeVisitor.mapChildren (readLocals name locals) expr

/// The value of a binding as the locals that inlining put around it and what
/// is left: `(let ((a 1)) (Range (lo a) (hi 9)))` is `[a, 1]` and the
/// `Range`. Only locals that `scope` does not mention, so that each can be
/// bound around the whole of `scope`.
let rec private peelLocals (scope: TypedExpr) (value: TypedExpr) : (Name * TypedExpr) list * TypedExpr =
    match value.Node with
    | TLet(n, false, fn, v, inner) when fn = noParams && not (mentions n scope) ->
        let outer, core = peelLocals scope inner
        (n, v) :: outer, core
    | _ -> [], value

/// A name that has the one value in all of `scope`: no `set!` assigns it,
/// no `let-mutable` binds it, `scope` does not bind it again, and it is not a
/// union case or a function. It can be read where a copy of it would be.
let private isSteadyName (ctx: Ctx) (scope: TypedExpr) (e: TypedExpr) : bool =
    match e.Node with
    | TIdent(b, []) ->
        not (Set.contains b ctx.Written)
        && not (Set.contains b ctx.Cases)
        && not (rebinds b scope)
        && (match settled e.Type with
            | TFun _ -> false
            | _ -> true)
    | _ -> false

/// `expr` with each reference to `a` made a reference to `b`.
let rec private renameRefs (a: Name) (b: Name) (expr: TypedExpr) : TypedExpr =
    match expr.Node with
    | TIdent(n, tys) when n = a -> { expr with Node = TIdent(b, tys) }
    | TRecordSet(n, fields) when n = a ->
        { expr with Node = TRecordSet(b, fields |> List.map (fun (k, v) -> k, renameRefs a b v)) }
    | TRecordUpdate(n, fields) when n = a ->
        { expr with Node = TRecordUpdate(b, fields |> List.map (fun (k, v) -> k, renameRefs a b v)) }
    | _ -> TypeVisitor.mapChildren (renameRefs a b) expr

let rec private simplify (ctx: Ctx) (expr: TypedExpr) : TypedExpr =
    simplifyNode ctx (TypeVisitor.mapChildren (simplify ctx) expr)

/// The rules at `expr` itself, whose children are simplified already.
and private simplifyNode (ctx: Ctx) (expr: TypedExpr) : TypedExpr =
    match expr.Node with
    // A local function that only returns its arguments, such as the
    // `loopexit` of a loop whose collectors are `folding`: each call is
    // replaced by what it returns, and the function is not emitted. A C#
    // local function and its call make the method larger, and a larger
    // method is inlined less often by the JIT.
    | TLet(name, true, fn, { Node = TLambda(ps, lambdaBody) }, rest) when
        fn.KeywordArgs.IsEmpty
        && fn.RestArg.IsNone
        && isForwarding ctx ps lambdaBody
        && not (rebinds name rest)
        && onlyCalled ctx name ps.Length rest
        ->
        { inlineCalls name ps lambdaBody rest with Type = expr.Type }

    // A local that is the whole of its scope, as `(: value Type)` writes:
    // the value itself.
    | TLet(name, false, fn, value, { Node = TIdent(read, []) }) when fn = noParams && read = name && Name.text name <> "_" ->
        value

    // A binding whose value is a binding, `(let ((a (let ((x e)) v))) body)`,
    // as `(let ((a (begin e v))) body)` is: the inner binding goes first,
    // `(let ((x e)) (let ((a v)) body))`. `e`, `v` and `body` are evaluated
    // in the order they were. Then the rules apply to `(let ((a v)) body)`,
    // and `v` is often a name, as the value of a collector's step is.
    | TLet(a, false, fn, { Node = TLet(x, false, fnx, xv, rest) }, body) when
        fn = noParams
        && fnx = noParams
        && x <> a
        && (Name.text x = "_" || (not (mentions x body) && not (rebinds x body)))
        ->
        let inner = simplifyNode ctx { expr with Node = TLet(a, false, fn, rest, body) }
        simplifyNode ctx { expr with Node = TLet(x, false, fnx, xv, inner) }

    // A local that is a copy of another name, as `(let ((xs ys)) ...)` that a
    // loop over `ys` or an inlined body leaves: each reference reads the
    // other name. Neither name is assigned anywhere, so both have the one
    // value, also in a closure. Not a union case, which the rule below
    // decides matches on, and not a function, which a read of a module's
    // function would make a delegate of each time. `a` may be `b`: a loop's
    // collector step gives back its accumulator, which is bound to the name
    // of the accumulator again.
    | TLet(a, false, fn, ({ Node = TIdent(b, []) } as v), body) when
        fn = noParams
        && Name.text a <> "_"
        && not (Set.contains b ctx.Cases)
        && not (Set.contains a ctx.Written)
        && not (Set.contains b ctx.Written)
        && not (rebinds a body)
        && not (rebinds b body)
        && (match settled v.Type with
            | TFun _ -> false
            | _ -> true)
        ->
        { renameRefs a b body with Type = expr.Type }

    // A statement with no effect. `_` is never read, so a `_` bound again
    // inside `body` does not matter, as it does for the case below.
    | TLet((Name.Is "_"), false, fn, value, body) when fn = noParams && (isPure ctx value || isNoop ctx value) -> body

    // A record made here and only read, as the `Range` of
    // `(:for i (range a b))` once `range` is inlined: each field is a local
    // of its own, and each read of a field reads the local. The fields are
    // evaluated in the order they were before. A C# struct and the reads of
    // its properties make the method larger, and a larger method is inlined
    // less often by the JIT.
    | TLet(name, false, fn, value, body) when
        fn = noParams
        && Name.text name <> "_"
        && not (rebinds name body)
        && onlyFieldReads name body
        && (match (snd (peelLocals body value)).Node with
            | TRecordMake _ -> true
            | _ -> false)
        ->
        let outer, core = peelLocals body value

        match core.Node with
        | TRecordMake fields ->
            // A literal field is read as the literal. Any other value is
            // evaluated once, where the record was made.
            let named =
                fields
                |> List.map (fun (field, v) ->
                    field, (if isLiteral v || isSteadyName ctx body v then None else Some(Gensym.fresh (Name.text field))), v)

            let locals =
                named
                |> List.map (fun (field, fresh, v) ->
                    match fresh with
                    | Some fresh -> field, TIdent(fresh, [])
                    | None -> field, v.Node)
                |> Map.ofList

            let inner = readLocals name locals body
            let bound = wrapInOrder ctx (named |> List.choose (fun (_, fresh, v) -> fresh |> Option.map (fun f -> f, v))) inner
            let wrapped = List.foldBack (fun (n, v) acc -> letIn n v acc) outer bound
            { wrapped with Type = expr.Type }
        | _ -> expr

    | TLet(name, false, fn, value, body) when fn = noParams && not (rebinds name body) ->
        match asCase ctx value with
        | Some(k, args) ->
            // Every argument that is not a literal or a steady name goes into
            // a fresh local ahead of the case. A fresh name cannot be shadowed,
            // so it can be copied into any arm.
            let named =
                args
                |> List.map (fun arg ->
                    if isLiteral arg || isSteadyName ctx body arg then
                        None, arg
                    else
                        let fresh = Gensym.fresh "case"
                        Some(fresh, arg), { arg with Node = TIdent(fresh, []) })

            let argRefs = named |> List.map snd
            let count = ref 0
            let decided = decide ctx count name k argRefs body

            if count.Value = 0 then
                if mentions name body || not (isPure ctx value) then expr else body
            else
                let caseValue =
                    match value.Node with
                    | TApply(target, _, kw) -> { value with Node = TApply(target, argRefs, kw) }
                    | _ -> value

                let inner =
                    if mentions name decided then
                        { expr with Node = TLet(name, false, noParams, caseValue, decided) }
                    else
                        decided

                { wrapInOrder ctx (named |> List.choose fst) inner with Type = expr.Type }

        | None when not (mentions name body) && isPure ctx value -> body
        | None -> expr

    // A `try` whose cleanup does nothing, such as a loop guard whose every
    // `iterable-cleanup` is a no-op. Without the `try`, the loop is in the
    // position it had before the guard, so `LoopLowering` can emit it inline.
    | TTryFinally(body, cleanup) when isNoop ctx cleanup -> { body with Type = expr.Type }

    // A cleanup is run for its effect only, so a last statement that does
    // nothing is dropped. The case above has dropped the others. A loop guard
    // that ends one cursor for real then no longer reads the cells of the
    // others, and the case below removes them.
    | TTryFinally(body, ({ Node = TLet((Name.Is "_"), false, fn, value, last) } as cleanup)) when
        fn = noParams && isNoop ctx last
        ->
        { expr with Node = TTryFinally(body, { value with Range = cleanup.Range }) }

    // A loop guard cell that nothing reads, after the case above removed the
    // cleanup: its stores and its binding go too.
    | TLetMutable(cell, init, body) when isGuardCell cell && isGuardValue ctx init && not (rebinds cell body) ->
        match withoutStores ctx cell body with
        | Some stripped -> { stripped with Type = expr.Type }
        | None -> expr

    // A yield flag that nothing reads, after a case above removed its guard's
    // cleanup. `markYields` writes it later, and only where the cleanup is.
    | TLetMutable(flag, _, body) when LoopDesugar.isYieldFlag flag && not (mentions flag body) ->
        { body with Type = expr.Type }

    // A constant condition, as the type check of `(:finish test value)` leaves.
    | TIf({ Node = TBool true }, t, _) -> { t with Type = expr.Type }
    | TIf({ Node = TBool false }, _, f) -> { f with Type = expr.Type }

    // `(if c #f #t)`, as `(not c)` is once spliced, is `!c`, and `(if c #t #f)`
    // is `c`. Both before the `and` rule below, which would make the second
    // `c & true`.
    //
    // An `if` on `!c` is not made an `if` on `c` with its arms exchanged. C#
    // compiles the `!` in a test into the opposite branch, so that saves no
    // IL, and it changes the order of the arms, which is the order the JIT
    // lays them out in. Measured: with the exchange, bjostat's normal-quantile
    // row took 57.6-57.8 µs against 55.4-55.5 without it.
    | TIf(c, { Node = TBool false }, { Node = TBool true }) when isBool expr.Type && isBool c.Type ->
        match c with
        | Not inner -> { inner with Type = expr.Type }
        | _ -> notOf c expr
    | TIf(c, { Node = TBool true }, { Node = TBool false }) when isBool c.Type -> { c with Type = expr.Type }

    // `(and a b)` is `(if a b #f)`, and `(or a b)` is `(if a #t b)`. When `b`
    // is cheap and can neither throw nor do anything, both are evaluated, and
    // the result is C#'s `a & b` or `a | b`: no jump, which a test that goes
    // either way at random mispredicts half the time.
    | TIf(a, b, { Node = TBool false }) when isBool expr.Type && isBool a.Type && isCheapAndPure b ->
        strictly strictAnd a b expr
    | TIf(a, { Node = TBool true }, b) when isBool expr.Type && isBool a.Type && isCheapAndPure b ->
        strictly strictOr a b expr

    | _ -> expr

// ---------------------------------------------------------------------------
// The pass
// ---------------------------------------------------------------------------

/// `expr` with each yield flag (`LoopDesugar.guardLoop`) set around the
/// yields in its guard's `try`: true from just before a yield until the
/// sequence resumes. A consumer that stops at the yield disposes the sequence,
/// which runs the guard's `finally` with the flag set.
///
/// - A yielded value that is not a name is bound first, so that an exception
///   it raises runs the `finally` with the flag clear.
/// - Runs after the rules, which have removed each guard whose `finally` does
///   nothing, and after `SeqFusion`, which has put a fused consumer's yields
///   inside the producer's `try`.
/// - Required for correctness, not an optimization: `markYieldFlags` runs it
///   whether or not `run` does.
/// - Nested guards each set their own flag.
let rec private markYields (expr: TypedExpr) : TypedExpr =
    let expr = TypeVisitor.mapChildren markYields expr

    match expr.Node with
    | TTryFinally(body, ({ Node = TIf(YieldTest flag, _, _) } as cleanup)) ->
        { expr with Node = TTryFinally(flagYields flag body, cleanup) }
    | _ -> expr

/// `expr` with `flag` set around each yield it holds outside a nested `seq`.
/// See `markYields`. The loop's members are still local functions here, and
/// `LoopLowering` puts a member that yields in the sequence's own body: only
/// such a lambda can hold a yield of this sequence.
and private flagYields (flag: Name) (expr: TypedExpr) : TypedExpr =
    let at (t: HMType) (node: TExprNode) : TypedExpr = { Type = t; Range = expr.Range; Node = node }

    let store (value: bool) (rest: TypedExpr) =
        let set = at TypeConstants.unitType (TSet(flag, at TypeConstants.boolType (TBool value)))
        at rest.Type (TLet(Name.ofString "_", false, noParams, set, rest))

    let flagged (yieldOf: TypedExpr -> TExprNode) (value: TypedExpr) =
        let around (v: TypedExpr) =
            let unset = at TypeConstants.unitType (TSet(flag, at TypeConstants.boolType (TBool false)))
            store true (at expr.Type (TLet(Name.ofString "_", false, noParams, at expr.Type (yieldOf v), unset)))

        match value.Node with
        | TIdent _ -> around value
        | _ ->
            let name = Gensym.fresh "yielded"
            at expr.Type (TLet(name, false, noParams, value, around { value with Node = TIdent(name, []) }))

    match expr.Node with
    | TYield value -> flagged TYield value
    | TYieldFrom value -> flagged TYieldFrom value
    | TSeq _ -> expr
    | _ -> TypeVisitor.mapChildren (flagYields flag) expr

let run (env: Env) (decls: TDecl list) : TDecl list =
    let cases =
        env.Registry.Unions
        |> Map.toSeq
        |> Seq.collect (fun (_, (_, cases)) -> cases |> Seq.map (fun (n, _) -> n))
        |> Set.ofSeq

    let written =
        let acc = System.Collections.Generic.HashSet<Name>()

        let collect (e: TypedExpr) =
            e
            |> TypeVisitor.foldExpr
                (fun () x ->
                    match x.Node with
                    | TLetMutable(n, _, _)
                    | TSet(n, _) -> acc.Add n |> ignore
                    | _ -> ())
                ()

            e

        decls |> List.iter (fun d -> TypeVisitor.mapDecl collect d |> ignore)
        Set.ofSeq acc

    let ctx = { Cases = cases; Written = written }
    decls |> List.map (TypeVisitor.mapDecl (simplify ctx))

/// Sets each loop guard's yield flag around the yields in its `try`. See
/// `markYields`.
///
/// - Runs after `run`, or in its place when the optimizations are off.
/// - Without it, a consumer that stops a `seql` at a yield ends the walk with
///   `iterable-cleanup`, as if an exception had left it, instead of
///   `iterable-end`.
let markYieldFlags (decls: TDecl list) : TDecl list =
    decls |> List.map (TypeVisitor.mapDecl markYields)

// ---------------------------------------------------------------------------
// Copies left by the later passes
// ---------------------------------------------------------------------------

/// Removes the copies that the passes after `run` leave, just before code
/// generation. Dictionary lowering and loop lowering bind a name to another
/// name, or to a block that only returns a local, and each becomes a line of
/// C# that copies a variable. In prelude/core.bjo they were 6% of the lines.
///
/// - `(let ((a b)) body)`: each read of `a` reads `b`, under the conditions
///   the rule in `simplifyNode` has. In addition, `b` is not a slot or a local
///   of a lowered loop: a recur assigns those, and a C# closure that read `b`
///   would see the next iteration's value.
/// - `(let ((a v)) a)`: `v`. The block no longer needs a temporary in C#.
let propagateCopies (env: Env) (decls: TDecl list) : TDecl list =
    let cases =
        env.Registry.Unions
        |> Map.toSeq
        |> Seq.collect (fun (_, (_, cases)) -> cases |> Seq.map (fun (n, _) -> n))
        |> Set.ofSeq

    let written =
        let acc = System.Collections.Generic.HashSet<Name>()

        let collect (e: TypedExpr) =
            e
            |> TypeVisitor.foldExpr
                (fun () x ->
                    match x.Node with
                    | TLetMutable(n, _, _)
                    | TSet(n, _)
                    | TRecordSet(n, _) -> acc.Add n |> ignore
                    | TLoop(members, _) ->
                        for m in members do
                            for (slot, _) in m.Slots do
                                acc.Add slot |> ignore

                            for local in m.Locals do
                                acc.Add local |> ignore
                    | _ -> ())
                ()

            e

        decls |> List.iter (fun d -> TypeVisitor.mapDecl collect d |> ignore)
        acc

    let rec go (expr: TypedExpr) : TypedExpr =
        let expr = TypeVisitor.mapChildren go expr

        match expr.Node with
        | TLet(a, false, fn, ({ Node = TIdent(b, []) } as v), body) when
            fn = noParams
            && Name.text a <> "_"
            && not (cases.Contains b)
            && not (written.Contains a)
            && not (written.Contains b)
            && not (rebinds a body)
            && not (rebinds b body)
            && (match settled v.Type with
                | TFun _ -> false
                | _ -> true)
            ->
            { renameRefs a b body with Type = expr.Type }
        | TLet(a, false, fn, value, { Node = TIdent(read, []) }) when fn = noParams && read = a && Name.text a <> "_" ->
            value
        | _ -> expr

    decls |> List.map (TypeVisitor.mapDecl go)
