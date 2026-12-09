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

module Bjolang.TypeVisitor

open Bjolang.TypedAST

/// Generic traversal helpers over the typed AST.
///
/// This module owns the *single* exhaustive match over `TExprNode`. Every other
/// pass (trait-constraint collection, dictionary lowering, tail-call analysis)
/// should delegate its boring structural cases here so that adding a new node
/// only requires updating this file.

// ---------------------------------------------------------------------------
// Shallow (one level) mapping
// ---------------------------------------------------------------------------

/// Maps `f` over `xs`, returning the original list with zero allocations when every element is unchanged.
let private mapListIfChanged (f: 'a -> 'a) (xs: 'a list) : 'a list =
    let rec findChange (idx: int) (rest: 'a list) =
        match rest with
        | [] -> xs
        | h :: t ->
            let h' = f h

            if obj.ReferenceEquals(h', h) then
                findChange (idx + 1) t
            else
                let tail' = List.map f t

                let rec copyPrefix (n: int) (src: 'a list) =
                    if n = 0 then
                        h' :: tail'
                    else
                        match src with
                        | x :: rem -> x :: copyPrefix (n - 1) rem
                        | [] -> h' :: tail'

                copyPrefix idx xs

    findChange 0 xs

/// Maps `f` over `opt`, returning the original option when the inner value is unchanged.
let private mapOptionIfChanged (f: 'a -> 'a) (opt: 'a option) : 'a option =
    match opt with
    | None -> opt
    | Some x ->
        let x' = f x
        if obj.ReferenceEquals(x', x) then opt else Some x'

/// Maps `f` over the second element of each pair, returning the original list when unchanged.
let private mapPairSndIfChanged (f: 'b -> 'b) (xs: ('a * 'b) list) : ('a * 'b) list =
    let rec findChange (idx: int) (rest: ('a * 'b) list) =
        match rest with
        | [] -> xs
        | (k, v) :: t ->
            let v' = f v

            if obj.ReferenceEquals(v', v) then
                findChange (idx + 1) t
            else
                let tail' = t |> List.map (fun (k2, v2) -> k2, f v2)

                let rec copyPrefix (n: int) (src: ('a * 'b) list) =
                    if n = 0 then
                        (k, v') :: tail'
                    else
                        match src with
                        | x :: rem -> x :: copyPrefix (n - 1) rem
                        | [] -> (k, v') :: tail'

                copyPrefix idx xs

    findChange 0 xs

/// Maps `f` over the third element of each triple, returning the original list when unchanged.
let private mapTripleThdIfChanged (f: 'c -> 'c) (xs: ('a * 'b * 'c) list) : ('a * 'b * 'c) list =
    let rec findChange (idx: int) (rest: ('a * 'b * 'c) list) =
        match rest with
        | [] -> xs
        | (a, b, c) :: t ->
            let c' = f c

            if obj.ReferenceEquals(c', c) then
                findChange (idx + 1) t
            else
                let tail' = t |> List.map (fun (a2, b2, c2) -> a2, b2, f c2)

                let rec copyPrefix (n: int) (src: ('a * 'b * 'c) list) =
                    if n = 0 then
                        (a, b, c') :: tail'
                    else
                        match src with
                        | x :: rem -> x :: copyPrefix (n - 1) rem
                        | [] -> (a, b, c') :: tail'

                copyPrefix idx xs

    findChange 0 xs

/// Rebuilds `pat` applying `f` to every expression held *directly* inside it and
/// `fp` to every directly nested sub-pattern. Returns `pat` unchanged when nothing changed.
let mapPatternChildrenWith (f: TypedExpr -> TypedExpr) (fp: TypedPattern -> TypedPattern) (pat: TypedPattern) : TypedPattern =
    match pat.Node with
    | TPWildcard
    | TPInt _
    | TPString _
    | TPChar _
    | TPBool _
    | TPKeyword _
    | TPSymbol _
    | TPIdent _
    | TPTypeTest _
    | TPCompare _ -> pat
    | TPList(items, tailOpt) ->
        let items' = mapListIfChanged fp items
        let tailOpt' = mapOptionIfChanged fp tailOpt
        if obj.ReferenceEquals(items', items) && obj.ReferenceEquals(tailOpt', tailOpt) then pat
        else { pat with Node = TPList(items', tailOpt') }
    | TPVec(items, tailOpt) ->
        let items' = mapListIfChanged fp items
        let tailOpt' = mapOptionIfChanged fp tailOpt
        if obj.ReferenceEquals(items', items) && obj.ReferenceEquals(tailOpt', tailOpt) then pat
        else { pat with Node = TPVec(items', tailOpt') }
    | TPArray(items, tailOpt) ->
        let items' = mapListIfChanged fp items
        let tailOpt' = mapOptionIfChanged fp tailOpt
        if obj.ReferenceEquals(items', items) && obj.ReferenceEquals(tailOpt', tailOpt) then pat
        else { pat with Node = TPArray(items', tailOpt') }
    | TPTuple items ->
        let items' = mapListIfChanged fp items
        if obj.ReferenceEquals(items', items) then pat else { pat with Node = TPTuple items' }
    | TPConstruct(name, args) ->
        let args' = mapListIfChanged fp args
        if obj.ReferenceEquals(args', args) then pat else { pat with Node = TPConstruct(name, args') }
    | TPRecord(name, fields) ->
        let fields' = mapPairSndIfChanged fp fields
        if obj.ReferenceEquals(fields', fields) then pat else { pat with Node = TPRecord(name, fields') }
    | TPApp(expr, inner) ->
        let expr' = f expr
        let inner' = fp inner
        if obj.ReferenceEquals(expr', expr) && obj.ReferenceEquals(inner', inner) then pat
        else { pat with Node = TPApp(expr', inner') }
    | TPAs(inner, name) ->
        let inner' = fp inner
        if obj.ReferenceEquals(inner', inner) then pat else { pat with Node = TPAs(inner', name) }
    | TPOr alts ->
        let alts' = mapListIfChanged fp alts
        if obj.ReferenceEquals(alts', alts) then pat else { pat with Node = TPOr alts' }
    | TPAnd alts ->
        let alts' = mapListIfChanged fp alts
        if obj.ReferenceEquals(alts', alts) then pat else { pat with Node = TPAnd alts' }

/// A local function's keyword defaults, each mapped by `f`.
let private mapLocalFun (f: TypedExpr -> TypedExpr) (fn: LocalFun) : LocalFun =
    if fn.KeywordArgs.IsEmpty then
        fn
    else
        let kw' = mapTripleThdIfChanged f fn.KeywordArgs
        if obj.ReferenceEquals(kw', fn.KeywordArgs) then fn else { fn with KeywordArgs = kw' }

/// Applies `f` to the expressions in `p` (view steps, literals) at any depth.
let private mapPatWith (f: TypedExpr -> TypedExpr) (p: TypedPattern) : TypedPattern =
    let rec go p = mapPatternChildrenWith f go p
    go p

/// Applies `f` to a clause's pattern expressions, guard and body, and returns
/// `c` itself when none changed.
let private mapClauseWith (f: TypedExpr -> TypedExpr) (c: TMatchClause) : TMatchClause =
    let pat' = mapPatWith f c.Pattern
    let guard' = mapOptionIfChanged f c.Guard
    let body' = f c.Body
    if obj.ReferenceEquals(pat', c.Pattern) && obj.ReferenceEquals(guard', c.Guard) && obj.ReferenceEquals(body', c.Body) then
        c
    else
        { Pattern = pat'; Guard = guard'; Body = body' }

/// Applies `f` to each *immediate* sub-expression of `expr` and rebuilds the node
/// only when at least one child changed. `f` is responsible for any further recursion.
///
/// The pattern and clause helpers are module-level functions, so a node that
/// has no pattern allocates no closure for them.
let mapChildren (f: TypedExpr -> TypedExpr) (expr: TypedExpr) : TypedExpr =
    match expr.Node with
    // Leaves: return `expr` directly with zero allocations.
    | TInt _
    | TString _
    | TChar _
    | TBool _
    | TIdent _
    | TKeyword _
    | TSymbol _
    | TForeignStaticGet _ -> expr

    | TLet(name, isFun, fn, value, body) ->
        let fn' = mapLocalFun f fn
        let value' = f value
        let body' = f body
        if obj.ReferenceEquals(fn', fn) && obj.ReferenceEquals(value', value) && obj.ReferenceEquals(body', body) then expr
        else { expr with Node = TLet(name, isFun, fn', value', body') }
    | TLetRec(bindings, body) ->
        let bindings' =
            mapListIfChanged
                (fun ((n, isFun, fn, e) as b) ->
                    let fn' = mapLocalFun f fn
                    let e' = f e
                    if obj.ReferenceEquals(fn', fn) && obj.ReferenceEquals(e', e) then b else (n, isFun, fn', e'))
                bindings
        let body' = f body
        if obj.ReferenceEquals(bindings', bindings) && obj.ReferenceEquals(body', body) then expr
        else { expr with Node = TLetRec(bindings', body') }
    | TLetTuple(names, value, body) ->
        let value' = f value
        let body' = f body
        if obj.ReferenceEquals(value', value) && obj.ReferenceEquals(body', body) then expr
        else { expr with Node = TLetTuple(names, value', body') }
    | TLambda(args, body) ->
        let body' = f body
        if obj.ReferenceEquals(body', body) then expr else { expr with Node = TLambda(args, body') }
    | TApply(target, args, kwArgs) ->
        let target' = f target
        let args' = mapListIfChanged f args
        let kwArgs' = mapPairSndIfChanged f kwArgs
        if obj.ReferenceEquals(target', target) && obj.ReferenceEquals(args', args) && obj.ReferenceEquals(kwArgs', kwArgs) then expr
        else { expr with Node = TApply(target', args', kwArgs') }
    | TTupleMake items ->
        let items' = mapListIfChanged f items
        if obj.ReferenceEquals(items', items) then expr else { expr with Node = TTupleMake items' }
    | TListMake items ->
        let items' = mapListIfChanged f items
        if obj.ReferenceEquals(items', items) then expr else { expr with Node = TListMake items' }
    | TVecMake items ->
        let items' = mapListIfChanged f items
        if obj.ReferenceEquals(items', items) then expr else { expr with Node = TVecMake items' }
    | TRecordMake fields ->
        let fields' = mapPairSndIfChanged f fields
        if obj.ReferenceEquals(fields', fields) then expr else { expr with Node = TRecordMake fields' }
    | TRecordUpdate(name, fields) ->
        let fields' = mapPairSndIfChanged f fields
        if obj.ReferenceEquals(fields', fields) then expr else { expr with Node = TRecordUpdate(name, fields') }
    | TRecordSet(name, fields) ->
        let fields' = mapPairSndIfChanged f fields
        if obj.ReferenceEquals(fields', fields) then expr else { expr with Node = TRecordSet(name, fields') }
    | TLetMutable(name, value, body) ->
        let value' = f value
        let body' = f body
        if obj.ReferenceEquals(value', value) && obj.ReferenceEquals(body', body) then expr
        else { expr with Node = TLetMutable(name, value', body') }
    | TSet(name, value) ->
        let value' = f value
        if obj.ReferenceEquals(value', value) then expr else { expr with Node = TSet(name, value') }
    | TIf(c, t, e) ->
        let c' = f c
        let t' = f t
        let e' = f e
        if obj.ReferenceEquals(c', c) && obj.ReferenceEquals(t', t) && obj.ReferenceEquals(e', e) then expr
        else { expr with Node = TIf(c', t', e') }
    | TWhen(c, body, negated) ->
        let c' = f c
        let body' = f body
        if obj.ReferenceEquals(c', c) && obj.ReferenceEquals(body', body) then expr
        else { expr with Node = TWhen(c', body', negated) }
    | TTryFinally(body, cleanup) ->
        let body' = f body
        let cleanup' = f cleanup
        if obj.ReferenceEquals(body', body) && obj.ReferenceEquals(cleanup', cleanup) then expr
        else { expr with Node = TTryFinally(body', cleanup') }
    | TTryCatch(body, exceptions) ->
        let body' = f body
        if obj.ReferenceEquals(body', body) then expr else { expr with Node = TTryCatch(body', exceptions) }
    | TSeq body ->
        let body' = f body
        if obj.ReferenceEquals(body', body) then expr else { expr with Node = TSeq body' }
    | THoist body ->
        let body' = f body
        if obj.ReferenceEquals(body', body) then expr else { expr with Node = THoist body' }
    | TBjo(body, kind) ->
        let body' = f body
        if obj.ReferenceEquals(body', body) then expr else { expr with Node = TBjo(body', kind) }
    | TTaskEvent(receiver, clrType, name, args, payload, isVoid) ->
        let receiver' = mapOptionIfChanged f receiver
        let args' = mapListIfChanged f args
        if obj.ReferenceEquals(receiver', receiver) && obj.ReferenceEquals(args', args) then expr
        else { expr with Node = TTaskEvent(receiver', clrType, name, args', payload, isVoid) }
    | TYield value ->
        let value' = f value
        if obj.ReferenceEquals(value', value) then expr else { expr with Node = TYield value' }
    | TYieldFrom source ->
        let source' = f source
        if obj.ReferenceEquals(source', source) then expr else { expr with Node = TYieldFrom source' }
    | TMatch(target, clauses) ->
        let target' = f target
        let clauses' = mapListIfChanged (mapClauseWith f) clauses
        if obj.ReferenceEquals(target', target) && obj.ReferenceEquals(clauses', clauses) then expr
        else { expr with Node = TMatch(target', clauses') }
    | TWithReturn(label, body) ->
        let body' = f body
        if obj.ReferenceEquals(body', body) then expr else { expr with Node = TWithReturn(label, body') }
    | TReturn(label, value) ->
        let value' = mapOptionIfChanged f value
        if obj.ReferenceEquals(value', value) then expr else { expr with Node = TReturn(label, value') }
    | TDefMatch(binder, scrutinee, sequel, arms) ->
        let binder' = mapPatWith f binder
        let scrutinee' = f scrutinee
        let sequel' = f sequel
        let arms' =
            mapListIfChanged
                (fun (a: TDefMatchArm) ->
                    let pat' = mapPatWith f a.Pattern
                    let body' = f a.Body
                    if obj.ReferenceEquals(pat', a.Pattern) && obj.ReferenceEquals(body', a.Body) then a
                    else { Pattern = pat'; Body = body' })
                arms
        if
            obj.ReferenceEquals(binder', binder)
            && obj.ReferenceEquals(scrutinee', scrutinee)
            && obj.ReferenceEquals(sequel', sequel)
            && obj.ReferenceEquals(arms', arms)
        then expr
        else { expr with Node = TDefMatch(binder', scrutinee', sequel', arms') }
    | TInterfaceCall(iType, mName, mType, dict, args) ->
        let dict' = f dict
        let args' = mapListIfChanged f args
        if obj.ReferenceEquals(dict', dict) && obj.ReferenceEquals(args', args) then expr
        else { expr with Node = TInterfaceCall(iType, mName, mType, dict', args') }
    | TTraitCall(tref, args, kwArgs) ->
        let args' = mapListIfChanged f args
        let kwArgs' = mapPairSndIfChanged f kwArgs
        if obj.ReferenceEquals(args', args) && obj.ReferenceEquals(kwArgs', kwArgs) then expr
        else { expr with Node = TTraitCall(tref, args', kwArgs') }
    | TDynPack(traitName, hole, value) ->
        let value' = f value
        if obj.ReferenceEquals(value', value) then expr else { expr with Node = TDynPack(traitName, hole, value') }
    | TThrow e ->
        let e' = f e
        if obj.ReferenceEquals(e', e) then expr else { expr with Node = TThrow e' }
    | TIsInst(tgt, t) ->
        let tgt' = f tgt
        if obj.ReferenceEquals(tgt', tgt) then expr else { expr with Node = TIsInst(tgt', t) }
    | TIsInstCase(tgt, t, caseName) ->
        let tgt' = f tgt
        if obj.ReferenceEquals(tgt', tgt) then expr else { expr with Node = TIsInstCase(tgt', t, caseName) }
    | TCast(tgt, t) ->
        let tgt' = f tgt
        if obj.ReferenceEquals(tgt', tgt) then expr else { expr with Node = TCast(tgt', t) }
    | TCaseCast(tgt, t, caseName) ->
        let tgt' = f tgt
        if obj.ReferenceEquals(tgt', tgt) then expr else { expr with Node = TCaseCast(tgt', t, caseName) }
    | TGetField(tgt, name) ->
        let tgt' = f tgt
        if obj.ReferenceEquals(tgt', tgt) then expr else { expr with Node = TGetField(tgt', name) }
    | TTypeEq(a, b) ->
        let a' = f a
        let b' = f b
        if obj.ReferenceEquals(a', a) && obj.ReferenceEquals(b', b) then expr else { expr with Node = TTypeEq(a', b') }
    | TArrayMake items ->
        let items' = mapListIfChanged f items
        if obj.ReferenceEquals(items', items) then expr else { expr with Node = TArrayMake items' }
    | TLoop(members, bodyOpt) ->
        let members' =
            mapListIfChanged
                (fun (m: TLoopMember) ->
                    let body' = f m.Body
                    if obj.ReferenceEquals(body', m.Body) then m else { m with Body = body' })
                members
        let bodyOpt' = mapOptionIfChanged f bodyOpt
        if obj.ReferenceEquals(members', members) && obj.ReferenceEquals(bodyOpt', bodyOpt) then expr
        else { expr with Node = TLoop(members', bodyOpt') }
    | TRecur(depth, index, args) ->
        let args' = mapListIfChanged f args
        if obj.ReferenceEquals(args', args) then expr else { expr with Node = TRecur(depth, index, args') }
    | TDotMethodCall(target, name, args, meta) ->
        let target' = f target
        let args' = mapListIfChanged f args
        if obj.ReferenceEquals(target', target) && obj.ReferenceEquals(args', args) then expr
        else { expr with Node = TDotMethodCall(target', name, args', meta) }
    | TDotPropertyGet(target, name, t, m) ->
        let target' = f target
        if obj.ReferenceEquals(target', target) then expr else { expr with Node = TDotPropertyGet(target', name, t, m) }
    | TDotPropertySet(target, name, value, m) ->
        let target' = f target
        let value' = f value
        if obj.ReferenceEquals(target', target) && obj.ReferenceEquals(value', value) then expr
        else { expr with Node = TDotPropertySet(target', name, value', m) }
    | TNewObject(clrName, args, meta) ->
        let args' = mapListIfChanged f args
        if obj.ReferenceEquals(args', args) then expr else { expr with Node = TNewObject(clrName, args', meta) }
    | TForeignStaticCall(clrType, name, args, meta) ->
        let args' = mapListIfChanged f args
        if obj.ReferenceEquals(args', args) then expr else { expr with Node = TForeignStaticCall(clrType, name, args', meta) }
    | TClrMemberCall(traitName, method, implType, args) ->
        let args' = mapListIfChanged f args
        if obj.ReferenceEquals(args', args) then expr else { expr with Node = TClrMemberCall(traitName, method, implType, args') }
    | TForeignStaticSet(clrType, name, value, m) ->
        let value' = f value
        if obj.ReferenceEquals(value', value) then expr else { expr with Node = TForeignStaticSet(clrType, name, value', m) }
    | TEventHandler(receiver, clrType, name, delegateType, arity, handler, add) ->
        let receiver' = mapOptionIfChanged f receiver
        let handler' = f handler
        if obj.ReferenceEquals(receiver', receiver) && obj.ReferenceEquals(handler', handler) then expr
        else { expr with Node = TEventHandler(receiver', clrType, name, delegateType, arity, handler', add) }

/// Calls `f` on every expression held directly inside `pat`.
let rec private iterPatternExprs (f: TypedExpr -> unit) (pat: TypedPattern) : unit =
    match pat.Node with
    | TPWildcard
    | TPInt _
    | TPString _
    | TPChar _
    | TPBool _
    | TPKeyword _
    | TPSymbol _
    | TPIdent _
    | TPTypeTest _
    | TPCompare _ -> ()
    | TPList(items, tailOpt)
    | TPVec(items, tailOpt)
    | TPArray(items, tailOpt) ->
        for item in items do iterPatternExprs f item
        match tailOpt with Some t -> iterPatternExprs f t | None -> ()
    | TPTuple items
    | TPConstruct(_, items)
    | TPOr items
    | TPAnd items ->
        for item in items do iterPatternExprs f item
    | TPRecord(_, fields) ->
        for _, p in fields do iterPatternExprs f p
    | TPApp(expr, inner) ->
        f expr
        iterPatternExprs f inner
    | TPAs(inner, _) ->
        iterPatternExprs f inner

/// Returns true if `p` holds for any expression held directly inside `pat`.
let rec private existsPatternExpr (p: TypedExpr -> bool) (pat: TypedPattern) : bool =
    match pat.Node with
    | TPWildcard
    | TPInt _
    | TPString _
    | TPChar _
    | TPBool _
    | TPKeyword _
    | TPSymbol _
    | TPIdent _
    | TPTypeTest _
    | TPCompare _ -> false
    | TPList(items, tailOpt)
    | TPVec(items, tailOpt)
    | TPArray(items, tailOpt) ->
        List.exists (existsPatternExpr p) items
        || (match tailOpt with Some t -> existsPatternExpr p t | None -> false)
    | TPTuple items
    | TPConstruct(_, items)
    | TPOr items
    | TPAnd items ->
        List.exists (existsPatternExpr p) items
    | TPRecord(_, fields) ->
        List.exists (fun (_, pat) -> existsPatternExpr p pat) fields
    | TPApp(expr, inner) ->
        p expr || existsPatternExpr p inner
    | TPAs(inner, _) ->
        existsPatternExpr p inner

/// Calls `f` on every immediate sub-expression of `expr` in structural order.
let iterChildren (f: TypedExpr -> unit) (expr: TypedExpr) : unit =
    let iterLocalFun (fn: LocalFun) =
        for _, _, d in fn.KeywordArgs do f d

    match expr.Node with
    | TInt _
    | TString _
    | TChar _
    | TBool _
    | TIdent _
    | TKeyword _
    | TSymbol _
    | TForeignStaticGet _ -> ()
    | TLet(_, _, fn, value, body) ->
        iterLocalFun fn
        f value
        f body
    | TLetRec(bindings, body) ->
        for _, _, fn, e in bindings do
            iterLocalFun fn
            f e
        f body
    | TLetTuple(_, value, body)
    | TLetMutable(_, value, body)
    | TTryFinally(value, body)
    | TWhen(value, body, _)
    | TTypeEq(value, body)
    | TDotPropertySet(value, _, body, _) ->
        f value
        f body
    | TLambda(_, body)
    | TSet(_, body)
    | TTryCatch(body, _)
    | TSeq body
    | THoist body
    | TBjo(body, _)
    | TYield body
    | TYieldFrom body
    | TWithReturn(_, body)
    | TDynPack(_, _, body)
    | TThrow body
    | TIsInst(body, _)
    | TIsInstCase(body, _, _)
    | TCast(body, _)
    | TCaseCast(body, _, _)
    | TGetField(body, _)
    | TDotPropertyGet(body, _, _, _)
    | TForeignStaticSet(_, _, body, _) ->
        f body
    | TApply(target, args, kwArgs) ->
        f target
        for a in args do f a
        for _, e in kwArgs do f e
    | TTupleMake items
    | TListMake items
    | TVecMake items
    | TArrayMake items
    | TRecur(_, _, items)
    | TNewObject(_, items, _)
    | TForeignStaticCall(_, _, items, _)
    | TClrMemberCall(_, _, _, items) ->
        for item in items do f item
    | TRecordMake fields
    | TRecordUpdate(_, fields)
    | TRecordSet(_, fields) ->
        for _, v in fields do f v
    | TIf(c, t, e) ->
        f c
        f t
        f e
    | TTaskEvent(receiver, _, _, args, _, _) ->
        match receiver with Some r -> f r | None -> ()
        for a in args do f a
    | TMatch(target, clauses) ->
        f target
        for c in clauses do
            iterPatternExprs f c.Pattern
            match c.Guard with Some g -> f g | None -> ()
            f c.Body
    | TReturn(_, value) ->
        match value with Some v -> f v | None -> ()
    | TDefMatch(binder, scrutinee, sequel, arms) ->
        iterPatternExprs f binder
        f scrutinee
        f sequel
        for a in arms do
            iterPatternExprs f a.Pattern
            f a.Body
    | TInterfaceCall(_, _, _, target, args)
    | TDotMethodCall(target, _, args, _) ->
        f target
        for a in args do f a
    | TTraitCall(_, args, kwArgs) ->
        for a in args do f a
        for _, e in kwArgs do f e
    | TLoop(members, bodyOpt) ->
        for m in members do f m.Body
        match bodyOpt with Some b -> f b | None -> ()
    | TEventHandler(receiver, _, _, _, _, handler, _) ->
        match receiver with Some r -> f r | None -> ()
        f handler

/// Returns true if `p` holds for any immediate sub-expression of `expr`.
let existsChild (p: TypedExpr -> bool) (expr: TypedExpr) : bool =
    let existsLocalFun (fn: LocalFun) =
        not fn.KeywordArgs.IsEmpty && List.exists (fun (_, _, d) -> p d) fn.KeywordArgs

    match expr.Node with
    | TInt _
    | TString _
    | TChar _
    | TBool _
    | TIdent _
    | TKeyword _
    | TSymbol _
    | TForeignStaticGet _ -> false
    | TLet(_, _, fn, value, body) ->
        existsLocalFun fn || p value || p body
    | TLetRec(bindings, body) ->
        List.exists (fun (_, _, fn, e) -> existsLocalFun fn || p e) bindings || p body
    | TLetTuple(_, value, body)
    | TLetMutable(_, value, body)
    | TTryFinally(value, body)
    | TWhen(value, body, _)
    | TTypeEq(value, body)
    | TDotPropertySet(value, _, body, _) ->
        p value || p body
    | TLambda(_, body)
    | TSet(_, body)
    | TTryCatch(body, _)
    | TSeq body
    | THoist body
    | TBjo(body, _)
    | TYield body
    | TYieldFrom body
    | TWithReturn(_, body)
    | TDynPack(_, _, body)
    | TThrow body
    | TIsInst(body, _)
    | TIsInstCase(body, _, _)
    | TCast(body, _)
    | TCaseCast(body, _, _)
    | TGetField(body, _)
    | TDotPropertyGet(body, _, _, _)
    | TForeignStaticSet(_, _, body, _) ->
        p body
    | TApply(target, args, kwArgs) ->
        p target || List.exists p args || List.exists (fun (_, e) -> p e) kwArgs
    | TTupleMake items
    | TListMake items
    | TVecMake items
    | TArrayMake items
    | TRecur(_, _, items)
    | TNewObject(_, items, _)
    | TForeignStaticCall(_, _, items, _)
    | TClrMemberCall(_, _, _, items) ->
        List.exists p items
    | TRecordMake fields
    | TRecordUpdate(_, fields)
    | TRecordSet(_, fields) ->
        List.exists (fun (_, v) -> p v) fields
    | TIf(c, t, e) ->
        p c || p t || p e
    | TTaskEvent(receiver, _, _, args, _, _) ->
        (match receiver with Some r -> p r | None -> false) || List.exists p args
    | TMatch(target, clauses) ->
        p target
        || List.exists
            (fun (c: TMatchClause) ->
                existsPatternExpr p c.Pattern
                || (match c.Guard with Some g -> p g | None -> false)
                || p c.Body)
            clauses
    | TReturn(_, value) ->
        match value with Some v -> p v | None -> false
    | TDefMatch(binder, scrutinee, sequel, arms) ->
        existsPatternExpr p binder
        || p scrutinee
        || p sequel
        || List.exists (fun (a: TDefMatchArm) -> existsPatternExpr p a.Pattern || p a.Body) arms
    | TInterfaceCall(_, _, _, target, args)
    | TDotMethodCall(target, _, args, _) ->
        p target || List.exists p args
    | TTraitCall(_, args, kwArgs) ->
        List.exists p args || List.exists (fun (_, e) -> p e) kwArgs
    | TLoop(members, bodyOpt) ->
        List.exists (fun (m: TLoopMember) -> p m.Body) members
        || (match bodyOpt with Some b -> p b | None -> false)
    | TEventHandler(receiver, _, _, _, _, handler, _) ->
        (match receiver with Some r -> p r | None -> false) || p handler

/// Returns true if `p` holds for every immediate sub-expression of `expr`.
let forallChildren (p: TypedExpr -> bool) (expr: TypedExpr) : bool =
    not (existsChild (fun e -> not (p e)) expr)

/// Collects every *immediate* sub-expression of `expr`.
///
/// Where the list is only iterated or tested, `iterChildren`, `existsChild`
/// and `forallChildren` visit the same children and allocate no list.
let children (expr: TypedExpr) : TypedExpr list =
    let mutable acc = []
    iterChildren (fun e -> acc <- e :: acc) expr
    List.rev acc

// ---------------------------------------------------------------------------
// Deep traversals
// ---------------------------------------------------------------------------

/// Deep, bottom-up rewrite: children are rewritten before `f` is applied to the node.
let rec mapExpr (f: TypedExpr -> TypedExpr) (expr: TypedExpr) : TypedExpr =
    expr |> mapChildren (mapExpr f) |> f

/// Deep pre-order fold over `expr` and all of its sub-expressions.
let foldExpr (f: 'S -> TypedExpr -> 'S) (state: 'S) (expr: TypedExpr) : 'S =
    let mutable acc = state

    let rec walk (e: TypedExpr) =
        acc <- f acc e
        iterChildren walk e

    walk expr
    acc

// ---------------------------------------------------------------------------
// Declarations
// ---------------------------------------------------------------------------

/// Applies `f` to every expression directly held by `decl`, recursing into
/// nested declaration groups (`TModule`, `TImpl`).
/// The nodes of a loop guard (see `LoopDesugar.guardLoop`) that `expr` holds at
/// its own level: the binding of a guard cell or a yield flag with its initial
/// value and, for the innermost one, the `try` and its cleanup; or a store into
/// a cell. The nodes of the loop in the guard are not included.
let guardNodesAt (expr: TypedExpr) : int =
    let size (e: TypedExpr) = foldExpr (fun n _ -> n + 1) 0 e

    match expr.Node with
    | TLetMutable(n, init, body) when LoopDesugar.isGuardCell n || LoopDesugar.isYieldFlag n ->
        let tryNodes =
            match body.Node with
            | TTryFinally(_, cleanup) -> 1 + size cleanup
            | _ -> 0

        1 + size init + tryNodes
    | TLet((Name.Is "_"), false, _, ({ Node = TSet(n, _) } as store), _) when LoopDesugar.isGuardCell n -> 1 + size store
    | _ -> 0

/// The size of `expr` in nodes, without the nodes of loop guards. Inlining
/// limits are measured with this, so that a guard that `Simplify` later
/// removes does not change what is inlined.
let guardFreeSize (expr: TypedExpr) : int =
    foldExpr (fun n e -> n + 1 - guardNodesAt e) 0 expr

let rec mapDecl (f: TypedExpr -> TypedExpr) (decl: TDecl) : TDecl =
    match decl with
    | TDef(name, value, t, r) ->
        let value' = f value
        if obj.ReferenceEquals(value', value) then decl else TDef(name, value', t, r)
    | TDefTuple(names, value, t, r) ->
        let value' = f value
        if obj.ReferenceEquals(value', value) then decl else TDefTuple(names, value', t, r)
    | TDefPattern(pattern, value, binders, r) ->
        let rec mapPat p = mapPatternChildrenWith f mapPat p
        let pattern' = mapPat pattern
        let value' = f value
        if obj.ReferenceEquals(pattern', pattern) && obj.ReferenceEquals(value', value) then decl
        else TDefPattern(pattern', value', binders, r)
    | TDefMutable(name, value, t, r) ->
        let value' = f value
        if obj.ReferenceEquals(value', value) then decl else TDefMutable(name, value', t, r)
    | TDefun(name, tyArgs, args, kwArgs, restArg, retType, effect, body, r) ->
        let kwArgs' = mapTripleThdIfChanged f kwArgs
        let body' = f body
        if obj.ReferenceEquals(kwArgs', kwArgs) && obj.ReferenceEquals(body', body) then decl
        else TDefun(name, tyArgs, args, kwArgs', restArg, retType, effect, body', r)
    | TModule(name, decls, r) ->
        let decls' = mapListIfChanged (mapDecl f) decls
        if obj.ReferenceEquals(decls', decls) then decl else TModule(name, decls', r)
    | TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods, r) ->
        let methods' = mapListIfChanged (mapDecl f) methods
        if obj.ReferenceEquals(methods', methods) then decl
        else TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods', r)
    | TImport _
    | TAlias _
    | TExport _
    | TReExport _
    | TType _
    | TTypeRec _
    | TTrait _
    | TExtern _
    | TImportExtern _
    | TImportClass _ -> decl

/// As `mapDecl`, but `f` is also handed the declaration that directly holds the
/// expression.
///
/// For passes whose answer depends on the enclosing definition rather than on
/// the expression alone — a body's colour is its `TDefun`'s effect, and nothing
/// in the body says so.
let rec mapDeclWithContext (f: TDecl -> TypedExpr -> TypedExpr) (decl: TDecl) : TDecl =
    match decl with
    | TModule(name, decls, r) ->
        let decls' = mapListIfChanged (mapDeclWithContext f) decls
        if obj.ReferenceEquals(decls', decls) then decl else TModule(name, decls', r)
    | TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods, r) ->
        let methods' = mapListIfChanged (mapDeclWithContext f) methods
        if obj.ReferenceEquals(methods', methods) then decl
        else TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods', r)
    | _ -> mapDecl (f decl) decl

/// Does a value of type `supplied` need lifting to sit in a `wanted` slot?
///
/// True exactly where subeffecting was allowed by `unifyEffect` and the two
/// types are still spelled differently in C#: an ordinary arrow accepted into a
/// suspending one. `Codegen` wraps such a positional argument in
/// `Colour.Lift`, `InferExpr.bridgeToSuspending` wraps such a record field,
/// keyword argument, return value or element of a literal in a bjoroutine, and the blocking lint
/// reads the same question to decide whether a fiber has reached ordinary code
/// through a value.
///
/// One definition for all of them, for the reason `reachesAwait` has one: the
/// lint deciding differently from the emitter would mean either a wrapper with
/// no edge — a fiber parking with nothing to say so — or an edge with no
/// wrapper, which is a warning about a call that is not there.
let liftsToSuspending (wanted: HMType) (supplied: HMType) : bool =
    match wanted, supplied with
    | TFun(_, _, w), TFun(_, _, s) -> groundEffect w = EAsync && groundEffect s = ESync
    | _ -> false

/// Does evaluating this expression *in the member it is written in* reach an
/// `await`?
///
/// "In the member it is written in" is the whole content of the question, and
/// is why the sub-member cases answer `false` without looking inside: a lambda,
/// a sequence and a body-local function each open a C# member of their own, so
/// an await in one of them is that member's business and not this one's. A
/// local function that awaits still makes its *caller* await — but through the
/// call, which is the `TApply` case, not through the definition.
///
/// `bjo` is the one shape where the distinction is live: its operands are
/// evaluated here and its call is not.
///
/// `EffectGraph` uses it to decide whether a body-local function is async.
let rec reachesAwait (expr: TypedExpr) : bool = reachesAwaitExcept (fun _ -> false) expr

/// `reachesAwait`, not counting a call to a name `idle` holds: one about to be
/// pointed at a callee that does not suspend.
and reachesAwaitExcept (idle: Name -> bool) (expr: TypedExpr) : bool =
    let reachesAwait = reachesAwaitExcept idle

    match expr.Node with
    // A function-shaped binding's value is a `TLambda`, so both are covered
    // here, and a `TLetRec` group's members likewise.
    | TLambda _
    | TSeq _
    // A hoisted body runs in a method of its own, and `HoistCheck` and
    // `ColourCheck` make sure it cannot await there either.
    | THoist _ -> false
    | TBjo(body, _) ->
        match body.Node with
        | TApply(target, args, kwArgs) ->
            reachesAwait target
            || List.exists reachesAwait args
            || kwArgs |> List.exists (snd >> reachesAwait)
        | _ -> false
    // A call to a member of the loop is a jump, or a call into a group whose
    // colour its bodies decide. It awaits only if some member awaits something
    // else. The call alone is no evidence: `EffectGraph` grounds the arrow of an
    // inlined loop's name to the colour of the member around it, so in a
    // bjoroutine every loop entry reads as suspending.
    | TLoop(members, bodyOpt) ->
        // Both spellings: the `TApply` case asks `idle` with the written one.
        let names =
            members
            |> List.collect (fun m -> [ m.LoopName; Name.ofString(Naming.writtenName (Name.text m.LoopName)) ])
            |> Set.ofList
        let exceptMembers = reachesAwaitExcept (fun n -> idle n || Set.contains n names)

        members |> List.exists (fun m -> exceptMembers m.Body)
        || bodyOpt |> Option.exists exceptMembers
    | TForeignStaticCall(_, _, _, Some meta) when meta.Await -> true
    | TDotMethodCall(_, _, _, Some meta) when meta.Await -> true
    | TApply(target, _, _) when
        callSuspends target.Type
        && not (
            match target.Node with
            | TIdent(name, _) -> idle (Name.ofString(Naming.writtenName (Name.text name)))
            | _ -> false
        )
        ->
        true
    // A dispatched trait method whose trait declared `-bjo->`. The colour is on
    // the node rather than on an arrow, so the case above cannot see it.
    | TInterfaceCall(_, _, methodType, _, _) when callSuspends methodType -> true
    | _ -> existsChild reachesAwait expr

/// Calls `f` on every expression directly held by `decl`, recursing into nested declarations.
let rec iterDecl (f: TypedExpr -> unit) (decl: TDecl) : unit =
    match decl with
    | TDef(_, value, _, _)
    | TDefTuple(_, value, _, _)
    | TDefMutable(_, value, _, _) -> f value
    | TDefPattern(pattern, value, _, _) ->
        iterPatternExprs f pattern
        f value
    | TDefun(_, _, _, kwArgs, _, _, _, body, _) ->
        for _, _, e in kwArgs do f e
        f body
    | TModule(_, decls, _) ->
        for d in decls do iterDecl f d
    | TImpl(_, _, _, _, _, _, methods, _) ->
        for m in methods do iterDecl f m
    | TImport _
    | TAlias _
    | TExport _
    | TReExport _
    | TType _
    | TTypeRec _
    | TTrait _
    | TExtern _
    | TImportExtern _
    | TImportClass _ -> ()

/// Deep pre-order fold over every expression contained in `decl`.
let foldDecl (f: 'S -> TypedExpr -> 'S) (state: 'S) (decl: TDecl) : 'S =
    let mutable acc = state
    iterDecl (fun e -> acc <- foldExpr f acc e) decl
    acc
