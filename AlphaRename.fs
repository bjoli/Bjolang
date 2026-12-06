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

module Bjolang.AlphaRename

open Bjolang.Ast
open Bjolang.TypedAST

/// Capture-avoiding renaming, over both the untyped and the typed AST.
///
/// This pass isn't just a hack to work around C#'s shadowing rules. We rename all
/// variables to be unique because the parser, inliner, and macro expansion systems
/// fundamentally rely on variables having globally unique names:
///
///   * `freshen`, over untyped `Expr` — implemented in `Parser`'s "Scope"
///     section and re-exported here, see below — is the inliner's splice
///     hygiene. A
///     template body is renamed apart from its call site *before* the arguments
///     are bound into it, because binding first destroys meaning that no later
///     pass can recover: `TLet(a, argA, TLet(b, argB, body))` captures a caller
///     variable named `a` that `argB` mentions, and a faithful renamer will then
///     faithfully preserve the wrong binding.
///   * `renameExpr`, over `TypedExpr`, is `LoopLowering`'s per-iteration
///     parameter copying, promoted out of that pass.
///   * `uniquifyProgram` is the global cleanup pass that keeps C# from seeing
///     two locals of one name in nested scopes.
///
/// Everything is parameterized over *which* binders to freshen rather than
/// hardcoded to "all of them", so that hygienic macro expansion can reuse it.

// ---------------------------------------------------------------------------
// Untyped: re-exported from `Parser`
// ---------------------------------------------------------------------------
//
// The untyped half of this module lives in `Parser.fs`, in its "Scope" section,
// because the parser is one of its callers: a simultaneous `(let ...)` is built
// out of nested single-binding nodes, and that means freshening a shadowed
// binder while desugaring. This file is compiled after `TypedAST.fs`, which is
// compiled after `Parser.fs`, so the call cannot go the other way.
//
// Re-exported rather than left there to be qualified, so that every caller —
// `Macro`, `TraitInline`, `Exports`, `Pipeline`, `Normalize` — goes on naming
// one module for renaming, whichever AST it is renaming.

/// A name whose spelling is part of an interface someone else relies on.
let isRenamable = Hygiene.isRenamable

/// Freshens every binder in an untyped expression, and every free occurrence of
/// a name in `roots`.
let freshen = Hygiene.freshen

/// Rewrites the *free* occurrences of the names in a substitution, leaving
/// binders as they are.
let renameFree = Hygiene.renameFree

/// The same, except that a chosen set of names becomes an `EResolved`, called
/// or as a value: the names a macro template wrote and did not bind.
let renameFreeResolving = Hygiene.renameFreeResolving

/// Every name an untyped expression references without binding, given `bound`
/// already in scope.
///
/// Used to decide which of an inline template's references have to be qualified
/// to the module they came from: a name the body binds itself is not free, and a
/// formal parameter is bound by the splice.
let freeNames = Ast.freeNames

/// The qualified references (`Naming.qualifiedBinding`) that `body` names,
/// free or resolved. A macro expansion writes one for a binding of the
/// macro's module, also as an `EResolved`, which `freeNames` does not return.
let rec private qualifiedReferences (body: Expr) : Set<Name> =
    let own =
        match body with
        | EIdent(n, _)
        | EResolved(n, _) when Naming.isQualifiedBinding (Name.text n) -> Set.singleton n
        | _ -> Set.empty

    Ast.exprChildren body |> List.fold (fun acc e -> Set.union acc (qualifiedReferences e)) own

/// The qualification of a body that a module publishes: each name of a
/// module that the body names, and the reference that the body's copies are
/// emitted with (see `applyQualification`).
///
/// - A free name that `moduleOf` knows goes to its module's qualified
///   reference.
/// - A qualified reference goes to itself. It is in the qualification so that
///   the module publishes its binding with the body (`Exports.autoExportKeys`).
/// - A name with no module class of its own (a data constructor, a `Prelude`
///   binding, a trait method) is not in the qualification.
let qualificationOf (moduleOf: Map<Name, string * Name>) (parameters: Name list) (body: Expr) : Map<Name, Name> =
    let free =
        freeNames (Set.ofList parameters) body
        |> Seq.choose (fun n ->
            match Map.tryFind n moduleOf with
            | Some(m, original) -> Some(n, Name.ofString(Naming.qualifiedBinding m (Name.text original)))
            | None -> None)

    let written = qualifiedReferences body |> Seq.map (fun n -> n, n)

    Seq.append free written |> Map.ofSeq

// ---------------------------------------------------------------------------
// Typed: the parameterized core
// ---------------------------------------------------------------------------

let rec private typedPatternBinders (pat: TypedPattern) : Name list =
    match pat.Node with
    | TPWildcard
    | TPInt _
    | TPString _
    | TPChar _
    | TPBool _
    | TPKeyword _
    | TPSymbol _
    | TPCompare _ -> []
    | TPIdent n -> [ n ]
    | TPTypeTest(_, binder) -> Option.toList binder
    | TPList(items, tailOpt)
    | TPVec(items, tailOpt)
    | TPArray(items, tailOpt) ->
        (items |> List.collect typedPatternBinders)
        @ (tailOpt |> Option.map typedPatternBinders |> Option.defaultValue [])
    | TPTuple items -> items |> List.collect typedPatternBinders
    | TPConstruct(_, args) -> args |> List.collect typedPatternBinders
    | TPRecord(_, fields) -> fields |> List.collect (snd >> typedPatternBinders)
    // `TPApp` holds an expression, not a binder; the pattern it wraps binds.
    | TPApp(_, inner) -> typedPatternBinders inner
    | TPAs(inner, n) -> n :: typedPatternBinders inner
    // Checked to bind nothing where it is built, so this is always empty. It
    // recurses anyway rather than answering `[]`, so that the day an
    // alternative may bind, every binder still arrives here.
    | TPOr alts -> alts |> List.collect typedPatternBinders
    // Every conjunct matches, so every conjunct's binders are the clause's.
    | TPAnd alts -> alts |> List.collect typedPatternBinders

/// Kept for callers that only need the names.
let patternNames = typedPatternBinders

/// Points a body written in another module at the bindings this module has
/// only under their qualified reference, so that checking it here finds them.
///
/// An importer that hid a name — `(only (std hashset) list->hashset)` — still
/// binds it, under the spelling `qualification` maps it to (see
/// `Pipeline.applyDefRenaming`), and a body naming it is checked against that.
/// A name the importer kept is left as written; `applyQualification` deals
/// with it after the check.
///
/// An implicit export (a name the body uses that its module did not export)
/// is also bound only under its qualified reference. The importer can bind the
/// bare name to something different, or another library can. Thus the body
/// goes to the qualified reference when that reference is bound, also when the
/// bare name is bound.
let reachHidden (isBound: Name -> bool) (qualification: Map<Name, Name>) (body: Expr) : Expr =
    // Only a name bound here under its qualified reference. A name with no
    // such binding — a builtin most of all, which binds no import edge
    // keeps — is left to mean what it means here, as it always did.
    let hidden =
        qualification
        |> Map.filter (fun _ qualified -> isBound qualified)

    renameFree hidden body

/// A body to be published, with each type and constructor it names written as
/// its key: `BjoMod.inc.kitchen__MkCrate` for `MkCrate`.
///
/// The body is checked again where it is spliced, and the names there are the
/// importer's. A type's bare name may not be one: `(prefix-types m "T/")` spells
/// it `T/Crate` and nothing else, and an importer's own `Crate`, or a later
/// import's, is a different type. A key resolves to itself everywhere, so the
/// body means where it lands what it meant where it was written.
///
/// `valueKeyOf`, `typeKeyOf` and `traitKeyOf` answer a spelling's key in each
/// namespace, or `None` for a name that is no spelling of a declared
/// constructor, type or trait. A name `isBound` answers for is a binding of
/// this module, which wins over a spelling, and is left. Constructors are
/// rewritten where they are named, as a free name and as the head of a
/// pattern; types and traits in the type annotations the body writes.
let keyTypeSpellings
    (valueKeyOf: Name -> Name option)
    (typeKeyOf: Name -> Name option)
    (traitKeyOf: Name -> Name option)
    (isBound: Name -> bool)
    (parameters: Name list)
    (body: Expr)
    : Expr =
    let valueKey (n: Name) = valueKeyOf n |> Option.defaultValue n
    let typeKey (n: Name) = typeKeyOf n |> Option.defaultValue n
    let traitKey (n: Name) = traitKeyOf n |> Option.defaultValue n

    let subst =
        freeNames (Set.ofList parameters) body
        |> Seq.filter (isBound >> not)
        |> Seq.choose (fun n -> valueKeyOf n |> Option.map (fun k -> n, k))
        |> Map.ofSeq

    let rec ftype (t: FType) : FType =
        match t with
        | TName(n, r) when not ((Name.text n).StartsWith "'") -> TName(typeKey n, r)
        | TName _ -> t
        // The item an `assoc` names is the trait's, not a type.
        | TApp((Name.Is "assoc"), [ TName(tr, trRange); item; implType ], r) ->
            TApp(Name.ofString "assoc", [ TName(traitKey tr, trRange); item; ftype implType ], r)
        | TApp((Name.Is "dyn"), TName(tr, trRange) :: items, r) -> TApp(Name.ofString "dyn", TName(traitKey tr, trRange) :: List.map ftype items, r)
        | TApp(n, args, r) -> TApp(typeKey n, List.map ftype args, r)
        | TArrow(mandatory, keywords, rest, ret, colour, r) ->
            TArrow(
                List.map ftype mandatory,
                keywords |> List.map (fun (k, kt) -> k, ftype kt),
                Option.map ftype rest,
                ftype ret,
                colour,
                r
            )

    let rec pattern (p: Pattern) : Pattern =
        match p with
        | PConstruct(n, args, r) -> PConstruct(valueKey n, List.map pattern args, r)
        | PList(items, tailOpt, r) -> PList(List.map pattern items, Option.map pattern tailOpt, r)
        | PVec(items, tailOpt, r) -> PVec(List.map pattern items, Option.map pattern tailOpt, r)
        | PArray(items, tailOpt, r) -> PArray(List.map pattern items, Option.map pattern tailOpt, r)
        | PTuple(items, r) -> PTuple(List.map pattern items, r)
        | POr(alts, r) -> POr(List.map pattern alts, r)
        | PAnd(alts, r) -> PAnd(List.map pattern alts, r)
        | PView(step, inner, r) -> PView(step, pattern inner, r)
        | PFieldOr(label, field, other, r) -> PFieldOr(label, pattern field, Result.map pattern other, r)
        | leaf -> leaf

    let arg (a: DefunArg) =
        match a with
        | MandatoryArg(n, Some t) -> MandatoryArg(n, Some(ftype t))
        | other -> other

    // Children first, then the node's own patterns and annotations.
    let rec go (e: Expr) : Expr =
        match mapExprChildren go e with
        | ECast(t, x, r) -> ECast(ftype t, x, r)
        | ELet(n, isFun, args, ann, v, b, r) -> ELet(n, isFun, List.map arg args, Option.map ftype ann, v, b, r)
        | ELetRec(bindings, b, r) ->
            ELetRec(
                bindings
                |> List.map (fun (n, isFun, args, ann, v) -> n, isFun, List.map arg args, Option.map ftype ann, v),
                b,
                r
            )
        | ELetMutable(n, ann, v, b, r) -> ELetMutable(n, Option.map ftype ann, v, b, r)
        | EMatch(target, clauses, r) ->
            EMatch(target, clauses |> List.map (fun (p, g, b) -> pattern p, g, b), r)
        | EDefMatch(binder, scrutinee, failure, sequel, r) ->
            EDefMatch(pattern binder, scrutinee, mapDefFailure id pattern failure, sequel, r)
        | other -> other

    go (renameFree subst body)

/// A body with each case name that `chosen` answers for, where it is written,
/// written as the case's key instead.
///
/// For a body about to be published: a name that cases of several unions
/// have is no spelling of one key, and `keyTypeSpellings` cannot key it.
/// Inference has chosen the case of each use, by type, and recorded where.
let keyChosenCases (chosen: Lexer.Range -> Name -> Name option) (body: Expr) : Expr =
    let key (r: Lexer.Range) (n: Name) = chosen r n |> Option.defaultValue n

    let rec pattern (p: Pattern) : Pattern =
        match p with
        | PConstruct(n, args, r) -> PConstruct(key r n, List.map pattern args, r)
        | PList(items, tailOpt, r) -> PList(List.map pattern items, Option.map pattern tailOpt, r)
        | PVec(items, tailOpt, r) -> PVec(List.map pattern items, Option.map pattern tailOpt, r)
        | PArray(items, tailOpt, r) -> PArray(List.map pattern items, Option.map pattern tailOpt, r)
        | PTuple(items, r) -> PTuple(List.map pattern items, r)
        | POr(alts, r) -> POr(List.map pattern alts, r)
        | PAnd(alts, r) -> PAnd(List.map pattern alts, r)
        | PView(step, inner, r) -> PView(step, pattern inner, r)
        | PFieldOr(label, field, other, r) -> PFieldOr(label, pattern field, Result.map pattern other, r)
        | leaf -> leaf

    let rec go (e: Expr) : Expr =
        match mapExprChildren go e with
        | EIdent(n, r) -> EIdent(key r n, r)
        | EMatch(target, clauses, r) -> EMatch(target, clauses |> List.map (fun (p, g, b) -> pattern p, g, b), r)
        | EDefMatch(binder, scrutinee, failure, sequel, r) ->
            EDefMatch(pattern binder, scrutinee, mapDefFailure id pattern failure, sequel, r)
        | other -> other

    go body

// ---------------------------------------------------------------------------
// The types a body writes
// ---------------------------------------------------------------------------

/// A type variable's name without its `'`, as a scheme and a written type
/// may spell it with or without one.
let bareVar (v: Name) : Name = Name.ofString((Name.text v).TrimStart '\'')

/// A written type with its type variables replaced by surface types.
let rec substFType (subst: Map<Name, FType>) (ft: FType) : FType =
    match ft with
    | TName(n, _) when (Name.text n).StartsWith "'" -> Map.tryFind (bareVar n) subst |> Option.defaultValue ft
    | TName _ -> ft
    | TApp(n, args, r) -> TApp(n, List.map (substFType subst) args, r)
    | TArrow(mandatory, keywords, rest, ret, colour, r) ->
        TArrow(
            List.map (substFType subst) mandatory,
            keywords |> List.map (fun (k, t) -> k, substFType subst t),
            Option.map (substFType subst) rest,
            substFType subst ret,
            colour,
            r
        )

/// A body with `ty` applied to every type it writes: the annotations of its
/// bindings and parameters, and the targets of its casts.
let rec mapBodyTypes (ty: FType -> FType) (expr: Expr) : Expr =
    let go = mapBodyTypes ty
    let pattern = Ast.mapPatternSteps go

    match expr with
    | EInt _
    | EString _
    | EChar _
    | EBool _
    | EResolved _
    | EQuotedSymbol _
    | EKeyword _
    | EIdent _ -> expr
    | ETuple(items, r) -> ETuple(List.map go items, r)
    | EList(items, r) -> EList(List.map go items, r)
    | EVec(items, r) -> EVec(List.map go items, r)
    | EArray(items, r) -> EArray(List.map go items, r)
    | ESplice(e, r) -> ESplice(go e, r)
    | EApp(target, args, r) -> EApp(go target, List.map go args, r)
    | ECast(t, e, r) -> ECast(ty t, go e, r)
    | EDynPack(traitName, e, r) -> EDynPack(traitName, go e, r)
    | ELet(name, isFun, args, ann, value, body, r) ->
        ELet(name, isFun, mapArgTypes ty args, Option.map ty ann, go value, go body, r)
    | ELetMono(name, value, body, r) -> ELetMono(name, go value, go body, r)
    | ELetRec(bindings, body, r) ->
        ELetRec(
            bindings
            |> List.map (fun (n, isFun, args, ann, value) -> n, isFun, mapArgTypes ty args, Option.map ty ann, go value),
            go body,
            r
        )
    | ELetTuple(names, value, body, r) -> ELetTuple(names, go value, go body, r)
    | ELetMutable(name, ann, value, body, r) -> ELetMutable(name, Option.map ty ann, go value, go body, r)
    | ESet(name, value, r) -> ESet(name, go value, r)
    | EIf(c, t, f, r) -> EIf(go c, go t, go f, r)
    | EWhen(c, body, negated, r) -> EWhen(go c, go body, negated, r)
    | EFun(args, body, colour, r) -> EFun(args, go body, colour, r)
    | ERecordUpdate(target, fields, r) -> ERecordUpdate(target, fields |> List.map (fun (k, v) -> k, go v), r)
    | ERecordSet(target, fields, r) -> ERecordSet(target, fields |> List.map (fun (k, v) -> k, go v), r)
    | EGetField(target, field, r) -> EGetField(go target, field, r)
    | EMatch(target, clauses, r) ->
        EMatch(go target, clauses |> List.map (fun (p, g, b) -> pattern p, Option.map go g, go b), r)
    | ETryFinally(body, cleanup, r) -> ETryFinally(go body, go cleanup, r)
    | ETryCatch(body, exceptions, r) -> ETryCatch(go body, exceptions, r)
    | EHoist(body, r) -> EHoist(go body, r)
    | ESeq(body, r) -> ESeq(go body, r)
    | EBjo(body, kind, r) -> EBjo(go body, kind, r)
    | ETaskEvent(body, r) -> ETaskEvent(go body, r)
    | EYield(value, r) -> EYield(go value, r)
    | EYieldFrom(value, r) -> EYieldFrom(go value, r)
    | EWithReturn(name, body, r) -> EWithReturn(name, go body, r)
    | EDefMatch(binder, scrutinee, failure, sequel, r) ->
        EDefMatch(pattern binder, go scrutinee, Ast.mapDefFailure go pattern failure, go sequel, r)

/// The parameters' types, and the defaults of keyword parameters, with `ty`
/// applied.
and mapArgTypes (ty: FType -> FType) (args: DefunArg list) : DefunArg list =
    args
    |> List.map (function
        | MandatoryArg(n, Some t) -> MandatoryArg(n, Some(ty t))
        | KeywordArg(n, value) -> KeywordArg(n, mapBodyTypes ty value)
        | other -> other)

/// A body with every type it writes at the types `subst` gives its type
/// variables.
///
/// A local parameter written `(: src (Array %a))` names the signature's type
/// variable, and that is what keeps the local function from being generalized
/// on its own. A copy at other types has to name those types, or the variable
/// belongs to no signature, and the local is generalized over it.
let substBodyTypes (subst: Map<Name, FType>) (expr: Expr) : Expr = mapBodyTypes (substFType subst) expr

/// `substBodyTypes` for an argument list.
let substArgs (subst: Map<Name, FType>) (args: DefunArg list) : DefunArg list = mapArgTypes (substFType subst) args

/// The type variables the types of `expr` name, without their `'`.
let bodyTypeVars (expr: Expr) : Set<Name> =
    let found = System.Collections.Generic.HashSet<Name>()

    let rec visit (ft: FType) =
        match ft with
        | TName(n, _) when (Name.text n).StartsWith "'" -> found.Add(bareVar n) |> ignore
        | TName _ -> ()
        | TApp(_, args, _) -> List.iter visit args
        | TArrow(mandatory, keywords, rest, ret, _, _) ->
            List.iter visit mandatory
            keywords |> List.iter (snd >> visit)
            Option.iter visit rest
            visit ret

    mapBodyTypes (fun t -> visit t; t) expr |> ignore
    Set.ofSeq found

/// Rewrites the free names of a body that was written somewhere else to name
/// the module they actually came from — `Origin_Module::helper`.
///
/// Applied *after* inference, never before: `infer` fails hard on unbound names
/// and `Origin_Module::helper` is not, in general, a key in `env.Bindings`.
///
/// Two callers, both splicing a body from another module into this one:
/// `TraitInline` at an inlined trait method, and `Monomorphise` at a
/// specialised copy of an imported constrained function.
let applyQualification (qualification: Map<Name, Name>) (expr: TypedExpr) : TypedExpr =
    if Map.isEmpty qualification then
        expr
    else

    let rec go (e: TypedExpr) =
        let node =
            match e.Node with
            | TIdent(n, tArgs) ->
                match Map.tryFind n qualification with
                | Some q -> TIdent(q, tArgs)
                | None -> TIdent(n, tArgs)
            | TSet(n, v) ->
                let n' = Map.tryFind n qualification |> Option.defaultValue n
                TSet(n', go v)
            // A write reaching a splice is a write to whatever the target
            // resolved to there, exactly as `set!` is.
            | TRecordSet(n, fields) ->
                let n' = Map.tryFind n qualification |> Option.defaultValue n
                TRecordSet(n', fields |> List.map (fun (k, v) -> k, go v))
            | _ -> (TypeVisitor.mapChildren go e).Node

        { e with Node = node }

    go expr

/// The one traversal every typed renaming goes through.
///
/// `freshenBinder` decides, per binder name, whether that binder is renamed and
/// to what. Returning `None` leaves it alone — which is what plain substitution
/// wants — and any `Some` both rewrites the binder and extends the substitution
/// over its scope.
let rec private renameCore
    (freshenBinder: Set<Name> -> Name -> Name option)
    (scope: Set<Name>)
    (subst: Map<Name, Name>)
    (expr: TypedExpr)
    : TypedExpr =

    /// Binds `names`, returning their emitted spellings, the extended scope and
    /// the extended substitution.
    let bind (names: Name list) (scope: Set<Name>) (subst: Map<Name, Name>) =
        let mutable sc = scope
        let mutable sb = subst

        let renamed =
            names
            |> List.map (fun n ->
                let n' =
                    if isRenamable n then
                        freshenBinder sc n |> Option.defaultValue n
                    else
                        n

                sb <- if n = n' then Map.remove n sb else Map.add n n' sb
                sc <- Set.add n' (Set.add n sc)
                n')

        renamed, sc, sb

    /// Binds a local function's parameters, returning the rewritten `LocalFun`.
    ///
    /// A keyword parameter's name is left alone, for the reason `isRenamable`
    /// gives: it is emitted as a C# named argument at every call site, so
    /// renaming the parameter would rename only one end of it.
    let bindParams (fn: LocalFun) (scope: Set<Name>) (subst: Map<Name, Name>) =
        let keywordNames = fn.KeywordArgs |> List.map (fun (n, _, _) -> n) |> Set.ofList
        let renamable = fn.Params |> List.filter (fun n -> not (Set.contains n keywordNames))
        let renamed, scope', subst' = bind renamable scope subst
        let subst' = keywordNames |> Set.fold (fun acc n -> Map.remove n acc) subst'
        let newNames = List.zip renamable renamed |> Map.ofList
        let renameParam n = Map.tryFind n newNames |> Option.defaultValue n

        { Params = fn.Params |> List.map renameParam
          KeywordArgs =
            fn.KeywordArgs
            |> List.map (fun (n, t, d) -> n, t, renameCore freshenBinder scope' subst' d)
          RestArg = fn.RestArg |> Option.map (fun (n, t) -> renameParam n, t) },
        scope',
        subst'

    /// Renames a function-shaped binding's value as one unit with its `LocalFun`.
    ///
    /// The parameters are bound *here* and the lambda is rebuilt with the names
    /// that produced, rather than letting the `TLambda` case bind them again:
    /// two binds mean two sets of fresh names, and the parameter list would then
    /// be emitted under one of them and read under the other. Doing it here is
    /// also the only way to reach the keyword defaults, which are scoped inside
    /// the function but stored outside the lambda.
    let renameFunValue
        (isFun: bool)
        (fn: LocalFun)
        (scope: Set<Name>)
        (subst: Map<Name, Name>)
        (value: TypedExpr)
        =
        if not isFun then
            fn, renameCore freshenBinder scope subst value
        else
            let fn', vScope, vSubst = bindParams fn scope subst

            let value' =
                match value.Node with
                | TLambda(_, lambdaBody) ->
                    { value with Node = TLambda(fn'.Params, renameCore freshenBinder vScope vSubst lambdaBody) }
                | _ -> renameCore freshenBinder vScope vSubst value

            fn', value'

    let sub e = renameCore freshenBinder scope subst e
    let reference n = Map.tryFind n subst |> Option.defaultValue n

    // A pattern with its binders spelled as `innerSubst` says.
    //
    // The three nodes that are not merely structural: `TPIdent`, `TPAs` and
    // `TPTypeTest` bind a name, and a view's step — reached through
    // `mapPatternChildrenWith`'s expression argument — is evaluated in the
    // scope the pattern sits in rather than under the names it binds.
    //
    // Everything else recurses through the one traversal, so a pattern node
    // added later cannot be silently dropped here.
    //
    // `TPTypeTest` was missing, and missing in the way that does most damage:
    // `typedPatternBinders` already listed its designation, so `bind` renamed
    // it and every *use* in the body followed — while the pattern went on
    // binding the old spelling. `(match x ((:is System.String str) str) ...)`
    // in a module that imports `str` therefore compiled to C# that binds `str`
    // and reads `str__1`, and the first anyone heard of it was CS0103 in a
    // generated file.
    let rec renamePattern (innerSubst: Map<Name, Name>) (p: TypedPattern) : TypedPattern =
        let spelled n =
            Map.tryFind n innerSubst |> Option.defaultValue n

        match p.Node with
        | TPIdent n -> { p with Node = TPIdent(spelled n) }
        | TPTypeTest(clrType, binder) -> { p with Node = TPTypeTest(clrType, Option.map spelled binder) }
        | TPAs(inner', n) -> { p with Node = TPAs(renamePattern innerSubst inner', spelled n) }
        | _ -> TypeVisitor.mapPatternChildrenWith sub (renamePattern innerSubst) p

    let node =
        match expr.Node with
        | TIdent(n, tArgs) -> TIdent(reference n, tArgs)
        | TSet(n, v) -> TSet(reference n, sub v)
        | TRecordUpdate(n, fields) -> TRecordUpdate(reference n, fields |> List.map (fun (k, v) -> k, sub v))
        | TRecordSet(n, fields) -> TRecordSet(reference n, fields |> List.map (fun (k, v) -> k, sub v))

        | TLet(n, isFun, fn, v, b) ->
            let fn', v' = renameFunValue isFun fn scope subst v
            let names', bScope, bSubst = bind [ n ] scope subst
            TLet(List.head names', isFun, fn', v', renameCore freshenBinder bScope bSubst b)

        | TLetRec(bindings, b) ->
            // Every name in the group is in scope in every value.
            let names = bindings |> List.map (fun (n, _, _, _) -> n)
            let names', gScope, gSubst = bind names scope subst

            TLetRec(
                List.zip names' bindings
                |> List.map (fun (n', (_, isFun, fn, v)) ->
                    let fn', v' = renameFunValue isFun fn gScope gSubst v
                    n', isFun, fn', v'),
                renameCore freshenBinder gScope gSubst b
            )

        | TLetTuple(names, v, b) ->
            let v' = sub v
            let names', bScope, bSubst = bind names scope subst
            TLetTuple(names', v', renameCore freshenBinder bScope bSubst b)

        | TLetMutable(n, v, b) ->
            let v' = sub v
            let names', bScope, bSubst = bind [ n ] scope subst
            TLetMutable(List.head names', v', renameCore freshenBinder bScope bSubst b)

        | TLambda(args, b) ->
            let args', bScope, bSubst = bind args scope subst
            TLambda(args', renameCore freshenBinder bScope bSubst b)

        | TMatch(target, clauses) ->
            TMatch(
                sub target,
                clauses
                |> List.map (fun c ->
                    let _, inner, innerSubst = bind (typedPatternBinders c.Pattern) scope subst

                    { Pattern = renamePattern innerSubst c.Pattern
                      Guard = Option.map (renameCore freshenBinder inner innerSubst) c.Guard
                      Body = renameCore freshenBinder inner innerSubst c.Body })
            )

        // A match whose first clause's body is the sequel, and renamed as one:
        // the binder's names over the sequel, each arm's over its body.
        | TDefMatch(binder, scrutinee, sequel, arms) ->
            let _, sequelScope, sequelSubst = bind (typedPatternBinders binder) scope subst

            TDefMatch(
                renamePattern sequelSubst binder,
                sub scrutinee,
                renameCore freshenBinder sequelScope sequelSubst sequel,
                arms
                |> List.map (fun arm ->
                    let _, inner, innerSubst = bind (typedPatternBinders arm.Pattern) scope subst

                    { Pattern = renamePattern innerSubst arm.Pattern
                      Body = renameCore freshenBinder inner innerSubst arm.Body })
            )

        | TLoop(members, bodyOpt) ->
            /// Follows an existing renaming without inventing a new one. The
            /// substitution is left in place, because these names are not a new
            /// binding — they are the same one, spelled wherever it was already
            /// decided.
            let keep (names: Name list) (scope: Set<Name>) (subst: Map<Name, Name>) =
                let renamed = names |> List.map (fun n -> Map.tryFind n subst |> Option.defaultValue n)
                renamed, (renamed |> List.fold (fun acc n -> Set.add n acc) scope), subst

            // `TLoop (_, None)` *is* an enclosing function's body. Its name is
            // that function's own and its slots name that function's own
            // parameters — all of them are already declared, by the C# method
            // signature, and renaming one here would leave the signature
            // spelling the old name.
            //
            // The *name* matters for a reason the slots do not have: it collides
            // with itself. The function is a global, so binding its name again
            // reads as a shadow and freshens it — and then every reference to
            // the function left in its own body is rewritten to a name nothing
            // declares. `Codegen` never emits `LoopName` for this shape, so
            // there is no declaration for the new spelling to land on.
            //
            // Only a *tail* self-call becomes `TRecur`; one inside a lambda, or
            // the name passed as a value, stays a reference. Those are the ones
            // that went missing.
            let bindMembers = if bodyOpt.IsSome then bind else keep
            let bindSlots = if bodyOpt.IsSome then bind else keep

            // Member names are in scope throughout the group; a member's slots
            // and per-iteration locals are in scope in its own body only.
            let memberNames = members |> List.map (fun m -> m.LoopName)
            let memberNames', gScope, gSubst = bindMembers memberNames scope subst

            TLoop(
                List.zip memberNames' members
                |> List.map (fun (name', m) ->
                    // `Slots` and `Locals` are parallel by index and a `TRecur`
                    // argument vector is positionally aligned with `Slots`, so
                    // both lists are rebuilt in place — never reordered, never
                    // filtered.
                    let slotNames', s1, sb1 = bindSlots (m.Slots |> List.map fst) gScope gSubst

                    // A body that reads its slots directly has `Locals` equal
                    // to the slot names. They stay equal, so that `Codegen`
                    // still emits no copies.
                    let locals', s2, sb2 =
                        if m.Locals = (m.Slots |> List.map fst) then
                            slotNames', s1, sb1
                        else
                            bind m.Locals s1 sb1

                    { m with
                        LoopName = name'
                        Slots = List.zip slotNames' (m.Slots |> List.map snd)
                        Locals = locals'
                        Body = renameCore freshenBinder s2 sb2 m.Body }),
                Option.map (renameCore freshenBinder gScope gSubst) bodyOpt
            )

        | _ -> (TypeVisitor.mapChildren sub expr).Node

    { expr with Node = node }

/// Renames *free* occurrences of the keys of `subst`, respecting every binder.
let renameExpr (subst: Map<Name, Name>) (expr: TypedExpr) : TypedExpr =
    if Map.isEmpty subst then
        expr
    else
        renameCore (fun _ _ -> None) Set.empty subst expr

/// Gives a fresh name to every local binder called one of `names`, and to the
/// references to it.
///
/// For the passes that decide what a call means from the callee's name alone,
/// by looking it up among the module's bindings: `Monomorphise` and dictionary
/// lowering. A local function that shadows a constrained top-level one has the
/// same name and type arguments of its own, so to them it *was* the top-level
/// one. Renamed apart, it is a name neither finds.
///
/// Returns the expression untouched unless a `let` in it binds one of the
/// names, which is the only binder that can be called with type arguments.
let renameLocalBinders (names: Set<Name>) (expr: TypedExpr) : TypedExpr =
    let shadows =
        TypeVisitor.foldExpr
            (fun found (e: TypedExpr) ->
                found
                || (match e.Node with
                    | TLet(n, _, _, _, _) -> Set.contains n names
                    | TLetRec(bindings, _) -> bindings |> List.exists (fun (n, _, _, _) -> Set.contains n names)
                    | _ -> false))
            false
            expr

    if not shadows then
        expr
    else
        renameCore
            (fun _ n -> if Set.contains n names then Some(Gensym.freshLike n) else None)
            Set.empty
            Map.empty
            expr

/// Freshens every binder in a typed expression, plus free occurrences of
/// `roots`. The typed counterpart of `freshen`, used to keep beta reduction
/// hygienic.
let freshenTyped (roots: Name list) (expr: TypedExpr) : TypedExpr * Map<Name, Name> =
    let rootSubst =
        roots
        |> List.filter isRenamable
        |> List.map (fun r -> r, Gensym.fresh (Name.text r))
        |> Map.ofList

    renameCore (fun _ n -> Some(Gensym.freshLike n)) Set.empty rootSubst expr, rootSubst

/// Freshens every binder in a typed expression, and renames its free names by
/// `rootSubst`. For parts that share their free names, such as a body and the
/// defaults of its keyword parameters: each part gets its own fresh binders,
/// and all of them get the same new names for the roots.
let freshenTypedWith (rootSubst: Map<Name, Name>) (expr: TypedExpr) : TypedExpr =
    renameCore (fun _ n -> Some(Gensym.freshLike n)) Set.empty rootSubst expr

// ---------------------------------------------------------------------------
// The global CS0136 pass
// ---------------------------------------------------------------------------

/// Freshens a binder whose name something in this function has already taken.
///
/// C# rejects a local that shadows an enclosing local or parameter (CS0136), and
/// rejects two locals of one name in the same block (CS0128) — and a Bjolang
/// `let` chain compiles to exactly that. Renaming only on collision keeps the
/// generated code readable, and keeps this pass from being able to change
/// anything that was already correct.
///
/// What counts as a collision is the *whole function*, not the path from its
/// root to the binder. Two sibling `let`s are separate scopes in Bjolang and
/// neither can see the other, but a `let` body is emitted as statements in the
/// block around it — so to C# they are one declaration space, and
///
///     (println (let () (def tmp 1) tmp))
///     (let ((tmp 9)) (println tmp))
///
/// is two locals called `tmp` in one method. A macro makes this the common case
/// rather than a curiosity: a template binds names the caller cannot see, and
/// the caller binds names the template's author could not.
///
/// Collisions are counted in the *emitted* spelling, because that is where they
/// happen: `Naming.sanitizeIdent` is not injective, so `a-b` and `asubb` are one
/// C# name — `(let ((a-b 1) (asubb 2)) ...)` declared `asubb` twice — and two
/// names C# cannot tell apart have to be told apart here.
///
/// The names are in two layers: the program's globals, emitted once for the
/// whole program, and the ones this member has used. Seeding each member's set
/// with every global meant emitting every global's spelling again for each
/// member, which in a module of thousands of functions was most of the pass.
let private shadowing
    (globals: System.Collections.Generic.HashSet<string>)
    (used: System.Collections.Generic.HashSet<string>)
    (_scope: Set<Name>)
    (name: Name)
    : Name option =
    let emitted = Naming.sanitizeIdent (Name.text name)

    if not (globals.Contains emitted) && used.Add emitted then
        None
    else
        // Fresh, so it needs no checking against `used` itself.
        Some(Gensym.freshLike name)

/// Every top-level name in the program.
///
/// A local that shares one of these names is renamed too. `Codegen` qualifies a
/// module-level binding to the class that holds it, and it decides that from the
/// name alone — so a local called `helper` used to be emitted as
/// `Origin_Module.helper`, silently reading the module's value instead of its
/// own. Making the local's name unique is what makes that decision safe, and it
/// is what lets an inlined body reach a module-level helper past a caller's
/// local of the same name.
let rec private topLevelNames (decls: TDecl list) : Set<Name> =
    decls
    |> List.collect (function
        | TModule(_, inner, _) -> Set.toList (topLevelNames inner)
        | TDef(n, _, _, _)
        | TDefMutable(n, _, _, _)
        | TAlias(n, _, _)
        | TExtern(n, _, _, _) -> [ n ]
        | TDefun(n, _, _, _, _, _, _, _, _) -> [ n ]
        | TDefTuple(names, _, _, _) -> names
        | TDefPattern(_, _, binders, _) -> binders |> List.map fst
        | _ -> [])
    |> Set.ofList

/// Runs after `LoopLowering` and immediately before code generation.
///
/// A cleanup pass, and only that: it is *not* the inliner's hygiene mechanism.
/// The inliner freshens at the splice, because by the time this runs the wrong
/// binding would already have been made and would merely be preserved
/// faithfully.
let rec private uniquifyDeclWith
    (globals: Set<Name>)
    (emittedGlobals: System.Collections.Generic.HashSet<string>)
    (decl: TDecl)
    : TDecl =
    /// One emitted method, and one set of names it has already used. Everything
    /// that goes into the same C# member shares it — a keyword parameter's
    /// default is evaluated in the method that declares it, not somewhere else.
    /// `scope` is the globals and `own`, the names the member itself already
    /// binds, which are all its set starts with.
    let inFunction (scope: Set<Name>) (own: Name seq) (subst: Map<Name, Name>) =
        let used = System.Collections.Generic.HashSet<string>(own |> Seq.map (Name.text >> Naming.sanitizeIdent))
        fun (body: TypedExpr) -> renameCore (shadowing emittedGlobals used) scope subst body

    match decl with
    | TModule(name, decls, r) -> TModule(name, decls |> List.map (uniquifyDeclWith globals emittedGlobals), r)
    | TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods, r) ->
        TImpl(
            traitName,
            kind,
            holeArity,
            targetType,
            assoc,
            dicts,
            methods |> List.map (uniquifyDeclWith globals emittedGlobals),
            r
        )

    | TDefun(name, tyArgs, args, kwArgs, restArg, retType, effect, body, r) ->
        // A positional parameter may be renamed; a keyword parameter may not,
        // because `Codegen` emits its name as a C# named argument at every call
        // site, which makes the spelling part of the calling convention.
        //
        // In the emitted spelling, and seeded with the globals, so that one
        // `HashSet` answers both questions a parameter raises: whether it takes
        // a module-level name, and whether it takes a name an earlier parameter
        // in the same signature already mangles to.
        let taken =
            System.Collections.Generic.HashSet<string>(globals |> Seq.map (Name.text >> Naming.sanitizeIdent))

        let renameParam (n: Name) =
            if isRenamable n && not ((Name.text n).StartsWith "_dict_") && not (taken.Add(Naming.sanitizeIdent (Name.text n))) then
                Some(n, Gensym.freshLike n)
            else
                None

        let positional = (args |> List.map fst) @ (restArg |> Option.map fst |> Option.toList)
        let paramSubst = positional |> List.choose renameParam |> Map.ofList
        let spell n = Map.tryFind n paramSubst |> Option.defaultValue n

        let args' = args |> List.map (fun (n, t) -> spell n, t)
        let restArg' = restArg |> Option.map (fun (n, t) -> spell n, t)

        let own =
            (args' |> List.map fst)
            @ (kwArgs |> List.map (fun (n, _, _) -> n))
            @ (restArg' |> Option.map fst |> Option.toList)

        let scope = List.fold (fun acc n -> Set.add n acc) globals own

        // One set of used names for the whole method: a keyword parameter's
        // default is evaluated inside the member that declares it, so a local it
        // introduces shares a declaration space with the body's.
        let inMethod = inFunction scope own paramSubst

        TDefun(
            name,
            tyArgs,
            args',
            kwArgs |> List.map (fun (n, t, e) -> n, t, inMethod e),
            restArg',
            retType,
            effect,
            inMethod body,
            r
        )

    | TDef(name, value, t, r) -> TDef(name, inFunction globals [] Map.empty value, t, r)
    | TDefTuple(names, value, t, r) -> TDefTuple(names, inFunction globals [] Map.empty value, t, r)
    // The pattern is left alone: what it binds is a module-level name, already
    // in `globals`, and the scrutinee is the only expression here.
    | TDefPattern(pattern, value, binders, r) ->
        TDefPattern(pattern, inFunction globals [] Map.empty value, binders, r)
    | TDefMutable(name, value, t, r) -> TDefMutable(name, inFunction globals [] Map.empty value, t, r)
    | _ -> decl

/// `builtins` are renamed around too: `Codegen` passes a builtin by name as a
/// lambda calling it, which would capture a local of the same name instead.
let uniquifyProgram (builtins: Set<Name>) (decls: TDecl list) : TDecl list =
    let globals = Set.union (topLevelNames decls) builtins
    let emittedGlobals = System.Collections.Generic.HashSet<string>(globals |> Seq.map (Name.text >> Naming.sanitizeIdent))
    decls |> List.map (uniquifyDeclWith globals emittedGlobals)
