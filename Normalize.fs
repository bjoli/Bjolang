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

module Bjolang.Normalize

open Bjolang.Ast
open Bjolang.Hygiene

/// Source-to-source rewriting of the *untyped* AST, run before `LetRecify`.
///
/// So far it does one thing: an application whose callee is a literal `fun`
/// becomes a chain of `let` bindings. That shape is not something people write
/// by hand — it is what a macro expands to whenever it wants to name its
/// operands, and what several desugarings leave behind — and every later pass
/// pays for it. A lambda that survives to `Codegen` is an allocated `Func<>`
/// with a call through it; the `let` chain it should have been is a plain local
/// and a straight-line body that `LoopLowering` can still see tail calls
/// through.
///
/// Two decisions shape everything here.
///
/// **It is a guarantee, not a heuristic.** Wherever the shape matches and the
/// preconditions hold, the rewrite fires. A macro author is meant to be able to
/// rely on it, so there is no size cutoff and no "only if used once" test — the
/// argument is *bound*, never substituted, so firing can never duplicate work
/// or lose an effect and there is nothing for a heuristic to protect.
///
/// **It is type-preserving.** Exactly the same set of programs typechecks
/// before and after; see `betaReduce` on `isFun`. Whether a program compiles
/// must not depend on whether an optimization ran, so any rewrite that would
/// change generalization does not belong in this pass.
///
/// Because this normalization pass runs *before* the type checker, we don't
/// have enough type information to know if a function call is pure (side-effect
/// free). Without knowing if a function is pure, it is unsafe to perform
/// standard compiler optimizations like constant folding, dead-code elimination,
/// or eta-reduction at this stage, so they are not implemented here.
/// A general inliner needs the same information plus a cost model, and
/// would break the guarantee above by having to decline.

// ---------------------------------------------------------------------------
// Beta-reduction
// ---------------------------------------------------------------------------

/// `((fun (x y) body) a b)` => `(let ((x a)) (let ((y b)) body))`.
///
/// A nullary lambda falls out of the same fold: no parameters means no
/// bindings, so `((fun () body))` is `body`. That is not a second rule to keep
/// in step with this one, and writing it as one would mean deciding what an
/// empty `let` chain means instead.
///
/// `funRange` is the lambda's, `appRange` the application's; both are only for
/// diagnostics, because every node this builds takes the range of the argument
/// it came from.
let private betaReduce
    (parameters: Name list)
    (body: Expr)
    (args: Expr list)
    (funRange: Lexer.Range)
    (appRange: Lexer.Range)
    : Expr =

    // Raised here rather than left for `Inference`. At this node both counts
    // are known and the callee is a literal lambda, so the mistake can be
    // stated as one; by the time inference sees it, it is two arrow types that
    // will not unify, and the message names neither the lambda nor the count.
    if List.length parameters <> List.length args then
        failwithf
            $"The lambda at %s{Lexer.formatPos funRange} takes %d{List.length parameters} argument(s) but is applied to %d{List.length args} at %s{Lexer.formatPos appRange}. Give it one argument per parameter, or add the missing parameters to the (fun (...) ...) list."

    // Application arguments are *simultaneous* — every one of them is evaluated
    // in the enclosing scope — and a chain of nested `ELet`s is sequential. That
    // difference is a capture:
    //
    //     (def x 1) (def y 2)
    //     ((fun (x y) (- x y)) y x)   ; (- 2 1), and naively (- 2 2)
    //
    // Which is exactly the problem `(let ((x a) (y b)) ...)` has, so it is
    // exactly the same call: `Hygiene.simultaneous` freshens the parameters a
    // later argument would otherwise see, and hands back the names to bind and
    // a substitution for the body. Sharing it is the point — two
    // implementations of one rule would be one implementation and one latent
    // capture, and the one that fires less often would be the wrong one.
    // A `_` parameter binds its argument under a name of its own. Bound as `_`
    // it would read as a statement whose value the body drops, which
    // `MustUse` refuses, and the lambda left as written takes the argument
    // without a word.
    let parameters = parameters |> List.map (fun p -> if Name.text p = "_" then Gensym.fresh "unused" else p)

    let boundNameLists, bodySubst =
        simultaneous (List.map2 (fun p arg -> [ p ], arg) parameters args)

    let boundNames = boundNameLists |> List.map List.head

    // The substitution goes to the body, never to the arguments: the arguments
    // are the caller's expressions and mean what they meant where they were
    // written.
    let renamedBody = renameFree bodySubst body

    List.foldBack
        (fun (name, arg) rest ->
            ELet(
                name,
                // Not function-shaped, and that is the reason this pass is safe
                // to run at all: `Inference` generalizes a function-shaped
                // `let` and never a lambda parameter, so `isFun = false` is
                // what makes the rewrite type-preserving. With `isFun = true`,
                //
                //     ((fun (id) (Tuple (id 1) (id "a"))) (fun (y) y))
                //
                // would start compiling — but only because the optimization
                // fired, which is not a property a program may depend on.
                false,
                [],
                None,
                arg,
                rest,
                // The argument's own range, not the application's. Every
                // generated node sharing one range is what makes a long chain
                // of `bind` calls — a `(do ...)` block, say — report each of
                // its errors at the same character.
                exprRange arg
            ))
        (List.zip boundNames args)
        renamedBody

/// One bottom-up pass. Children first, so that a rewrite at this node sees
/// operands that are already normalized and the driver's fixpoint is only
/// needed for rewrites that expose *new* shapes further up.
let rec private rewriteExpr (expr: Expr) : Expr =
    match expr with
    | EInt _
    | EString _
    | EChar _
    | EBool _
    | EResolved _
    | EQuotedSymbol _
    | EKeyword _
    | EIdent _ -> expr

    | ETuple(exprs, r) -> ETuple(List.map rewriteExpr exprs, r)
    | EList(exprs, r) -> EList(List.map rewriteExpr exprs, r)
    | EVec(exprs, r) -> EVec(List.map rewriteExpr exprs, r)
    | EArray(exprs, r) -> EArray(List.map rewriteExpr exprs, r)
    // The splice itself is not a redex and never becomes one: what it wraps is
    // normalized, and it stays where it is so that the literal around it still
    // sees a splice where the reader wrote one.
    | ESplice(expr, r) -> ESplice(rewriteExpr expr, r)
    | ECast(t, e, r) -> ECast(t, rewriteExpr e, r)
    | EDynPack(traitName, e, r) -> EDynPack(traitName, rewriteExpr e, r)

    | EApp(target, args, r) ->
        let target' = rewriteExpr target
        let args' = List.map rewriteExpr args

        match target' with
        | EFun(parameters, body, Ordinary, funRange) -> betaReduce parameters body args' funRange r

        // A `bjoroutine` in head position is left exactly as it is. Its body
        // may suspend, and hoisting that body into the caller would move a
        // yield point into a function that is not coloured to have one —
        // precisely the property `ColourCheck` decides later, from the shape
        // this pass would have destroyed.
        | EFun(_, _, Suspending, _) -> EApp(target', args', r)

        | _ -> EApp(target', args', r)

    | ELet(name, isFun, args, typeAnn, value, body, r) ->
        ELet(name, isFun, rewriteArgs args, typeAnn, rewriteExpr value, rewriteExpr body, r)

    | ELetMono(name, value, body, r) -> ELetMono(name, rewriteExpr value, rewriteExpr body, r)

    | ELetRec(bindings, body, r) ->
        let bindings' =
            bindings
            |> List.map (fun (n, isFun, args, t, value) -> (n, isFun, rewriteArgs args, t, rewriteExpr value))

        ELetRec(bindings', rewriteExpr body, r)

    | ELetTuple(names, value, body, r) -> ELetTuple(names, rewriteExpr value, rewriteExpr body, r)

    | ELetMutable(name, typeAnn, value, body, r) -> ELetMutable(name, typeAnn, rewriteExpr value, rewriteExpr body, r)

    | ESet(name, value, r) -> ESet(name, rewriteExpr value, r)

    | EIf(cond, t, f, r) -> EIf(rewriteExpr cond, rewriteExpr t, rewriteExpr f, r)
    | EWhen(cond, body, negated, r) -> EWhen(rewriteExpr cond, rewriteExpr body, negated, r)

    // The lambda itself is untouched whatever its colour: only a lambda in head
    // position is rewritten, and one that is a value has a caller this pass
    // cannot see.
    | EFun(args, body, colour, r) -> EFun(args, rewriteExpr body, colour, r)

    | ERecordUpdate(baseRec, fields, r) -> ERecordUpdate(baseRec, fields |> List.map (fun (k, v) -> k, rewriteExpr v), r)
    | ERecordSet(baseRec, fields, r) -> ERecordSet(baseRec, fields |> List.map (fun (k, v) -> k, rewriteExpr v), r)

    | EGetField(target, field, r) -> EGetField(rewriteExpr target, field, r)

    | EMatch(target, clauses, r) ->
        let clauses' =
            clauses
            |> List.map (fun (p, guard, b) ->
                (Ast.mapPatternSteps rewriteExpr p, Option.map rewriteExpr guard, rewriteExpr b))

        EMatch(rewriteExpr target, clauses', r)

    | ETryFinally(body, cleanup, r) -> ETryFinally(rewriteExpr body, rewriteExpr cleanup, r)
    | ETryCatch(body, exceptions, r) -> ETryCatch(rewriteExpr body, exceptions, r)
    | EHoist(body, r) -> EHoist(rewriteExpr body, r)

    | ESeq(body, r) -> ESeq(rewriteExpr body, r)
    | EBjo(body, kind, r) -> EBjo(rewriteExpr body, kind, r)
    | ETaskEvent(body, r) -> ETaskEvent(rewriteExpr body, r)
    | EYield(value, r) -> EYield(rewriteExpr value, r)
    | EYieldFrom(value, r) -> EYieldFrom(rewriteExpr value, r)

    | EWithReturn(name, body, r) -> EWithReturn(name, rewriteExpr body, r)

    | EDefMatch(binder, scrutinee, failure, sequel, r) ->
        EDefMatch(
            Ast.mapPatternSteps rewriteExpr binder,
            rewriteExpr scrutinee,
            Ast.mapDefFailure rewriteExpr (Ast.mapPatternSteps rewriteExpr) failure,
            rewriteExpr sequel,
            r
        )

/// A keyword parameter's default is an expression like any other, and is the
/// only expression an argument list holds.
and private rewriteArgs (args: DefunArg list) : DefunArg list =
    args
    |> List.map (function
        | KeywordArg(n, defaultExpr) -> KeywordArg(n, rewriteExpr defaultExpr)
        | other -> other)

// ---------------------------------------------------------------------------
// Driver
// ---------------------------------------------------------------------------

/// Enough for any nesting a program actually contains: one pass reduces every
/// applied lambda in the tree, and a further pass is only needed where reducing
/// one exposed another that was not syntactically visible before.
let private iterationCap = 20

/// Rewrites to a fixpoint.
///
/// Iterating rather than trusting a single pass is what will keep this correct
/// once there is more than one rule: rewrites feed each other, and "run
/// everything once in the right order" is an ordering constraint nobody can
/// check. The cap is an assertion, not a budget — hitting it means two rules
/// undo each other, and a silent cap would turn that into a slow compiler
/// instead of a bug report.
let normalizeExpr (expr: Expr) : Expr =
    let rec go (n: int) (current: Expr) =
        if n > iterationCap then
            failwithf
                $"Internal error: Normalize did not reach a fixpoint within %d{iterationCap} iterations on the expression at %s{Lexer.formatPos (exprRange current)}. Two rewrite rules are undoing each other; this is a compiler bug, please report it with the source that triggered it."

        let next = rewriteExpr current
        if next = current then current else go (n + 1) next

    go 1 expr

/// The names `Codegen` emits by their spelling: an operator arm in
/// `generateApply` turns `(+ a b)` into `a + b` on the name alone, whatever
/// inference resolved `+` to. A parameter or a local of one of these names is
/// renamed here, before inference, where it can still be told apart from the
/// operator the compiler itself wrote. Keep in step with those arms.
let private emittedBySpelling : Set<Name> =
    [ "+"; "-"; "*"; "/"; "%"
      "bitwise-and"; "bitwise-ior"; "bitwise-xor"
      "shift-left"; "shift-right"; "shift-right-logical"
      "negate"; "recip"; "bitwise-not"
      "<"; ">"; "<="; ">="
      "clr-eq" ]
    |> List.map Name.ofString
    |> Set.ofList

/// The operators above, and every builtin. After inference a builtin and a
/// local of its name are both `TIdent name`, so a local of a builtin's name
/// is renamed here too. A template's builtin is an `EResolved`, which keeps
/// its name.
let private spelledNames = Compilation.Per((fun () -> emittedBySpelling))

let private freshenOperators (args: DefunArg list) (body: Expr) : DefunArg list * Expr =
    Hygiene.freshenNamed spelledNames.Value args body

let private freshenOperatorsIn (body: Expr) : Expr = snd (freshenOperators [] body)

/// What `freshenOperators` renamed the parameters to, as a substitution.
let private operatorParams (before: DefunArg list) (after: DefunArg list) : Map<Name, Name> =
    List.zip before after
    |> List.choose (function
        | MandatoryArg(a, _), MandatoryArg(b, _)
        | RestArg a, RestArg b when a <> b -> Some(a, b)
        | _ -> None)
    |> Map.ofList

/// What `normalizeDecl` returned for each declaration. See `keptPass`. The
/// result depends on `spelledNames` too, which is the same in each compilation
/// that keeps it: `Prelude.builtinNames` and the names spelling emits.
let private normalized =
    System.Runtime.CompilerServices.ConditionalWeakTable<Decl, Decl>()

/// Walks declarations, normalizing every body.
let rec normalizeDecl (decl: Decl) : Decl =
    match decl with
    | DDef(name, expr, r) -> DDef(name, normalizeExpr (freshenOperatorsIn expr), r)
    | DDefTuple(names, expr, r) -> DDefTuple(names, normalizeExpr (freshenOperatorsIn expr), r)
    | DDefPattern(pattern, expr, r) ->
        DDefPattern(Ast.mapPatternSteps normalizeExpr pattern, normalizeExpr (freshenOperatorsIn expr), r)
    | DDefMutable(name, expr, r) -> DDefMutable(name, normalizeExpr (freshenOperatorsIn expr), r)
    | DDefun(name, args, body, colour, r) ->
        let args, body = freshenOperators args body

        let normalizedArgs =
            args
            |> List.map (function
                | KeywordArg(n, defaultExpr) -> KeywordArg(n, normalizeExpr defaultExpr)
                | other -> other)

        DDefun(name, normalizedArgs, normalizeExpr body, colour, r)

    | DDefDouble(name, args, syncBody, bjoBody, r) ->
        // Both bodies under one renaming of the parameters: they share them.
        let args', syncBody = freshenOperators args syncBody
        let bjoBody = freshenOperatorsIn (Hygiene.renameFree (operatorParams args args') bjoBody)
        let args = args'

        let normalizedArgs =
            args
            |> List.map (function
                | KeywordArg(n, defaultExpr) -> KeywordArg(n, normalizeExpr defaultExpr)
                | other -> other)

        DDefDouble(name, normalizedArgs, normalizeExpr syncBody, normalizeExpr bjoBody, r)
    | DModule(name, decls, r) -> DModule(name, normalizeModule decls, r)
    | DTrait(name, implementor, arity, assocTypes, signatures, defaults, clr, supers, r) ->
        // A trait default is a `DDefun` whose body is checked once per impl, so
        // it holds real code and is normalized like any other.
        DTrait(name, implementor, arity, assocTypes, signatures, List.map normalizeDecl defaults, clr, supers, r)
    | DImpl(traitName, target, assocTypes, constraints, methodWheres, methods, r) ->
        DImpl(traitName, target, assocTypes, constraints, methodWheres, List.map normalizeDecl methods, r)
    | DDerived inner -> DDerived(normalizeDecl inner)
    // An inline template's body is untyped source read back out of another
    // module's metadata, and that module was compiled by this same pipeline —
    // so it has been normalized already, at its origin.
    | DInlineImpl _
    // Types, imports, exports, aliases and signatures carry no executable body.
    | DSignature _
    | DImport _
    | DAlias _
    | DExport _
    | DReExport _
    | DType _
    | DTypeRec _
    | DGrammar _
    | DExtern _
    | DImportAlias _
    | DImportExtern _
    | DImportClass _
    | DMacro _
    | DClauseMacro _
    | DAccMacro _
    | DUnitDecl _
    | DPatternMacro _
    | DHashMacro _
    | DSyncOnly _
    | DNoInline _
    | DInline _
    | DNonBlocking _
    | DElsewhere _
    | DDeprecated _
    | DImplExtern _
    | DImplVia _
    | DLinked _ -> decl

and normalizeModule (decls: Decl list) : Decl list = List.map (keptPass normalized normalizeDecl) decls

/// `normalizeModule`, renaming locals named like any of `builtins` as well.
let normalizeModuleWith (builtins: Set<Name>) (decls: Decl list) : Decl list =
    spelledNames.Value <- Set.union emittedBySpelling builtins
    normalizeModule decls
