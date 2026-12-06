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

module Bjolang.TraitInline

open Bjolang.TypedAST
open Bjolang.Unification

/// Splices statically resolved trait method bodies into their call sites.
///
/// This is a pass of its own rather than part of dictionary lowering, and it
/// runs *before* it: the dictionary pass then sees the inlined result and
/// handles any interface-trait dispatch inside it with no changes at all.
///
/// It also runs before `LoopLowering`, and must. A `TRecur` carries an *index*
/// into the innermost enclosing `TLoop`, so splicing a body containing one into
/// a different function afterwards produces a silently wrong jump. Running first
/// also means the tail-recursive groups that inlining *creates* still become
/// loops.

// ---------------------------------------------------------------------------
// Warnings
// ---------------------------------------------------------------------------

let private warn = Diagnostics.warn

// ---------------------------------------------------------------------------
// Substitution and beta reduction
// ---------------------------------------------------------------------------

/// How many times `name` is referenced.
let rec private occurrences (name: Name) (expr: TypedExpr) : int =
    let here =
        match expr.Node with
        | TIdent(n, _) when n = name -> 1
        | TSet(n, _) when n = name -> 1
        | TRecordUpdate(n, _) when n = name -> 1
        | TRecordSet(n, _) when n = name -> 1
        | _ -> 0

    let mutable total = here
    TypeVisitor.iterChildren (fun c -> total <- total + occurrences name c) expr
    total

/// Replaces every reference to `name` with `replacement`.
///
/// Safe without a scope check because the body was freshened at the splice:
/// every binder in it is a name nothing else in the program can mention, so no
/// binder can capture a free variable of `replacement` and no binder can shadow
/// `name`.
///
/// A `record-set!` or `record-set` names its target, not an expression, so
/// there the name becomes the replacement's name. `canSubstitute` makes sure
/// that the replacement is then a variable.
let rec private substitute (name: Name) (replacement: TypedExpr) (expr: TypedExpr) : TypedExpr =
    let rename n =
        match replacement.Node with
        | TIdent(m, _) when n = name -> m
        | _ -> n

    match expr.Node with
    | TIdent(n, _) when n = name -> replacement
    | TRecordSet(n, fields) when n = name ->
        { expr with Node = TRecordSet(rename n, fields |> List.map (fun (k, v) -> k, substitute name replacement v)) }
    | TRecordUpdate(n, fields) when n = name ->
        { expr with Node = TRecordUpdate(rename n, fields |> List.map (fun (k, v) -> k, substitute name replacement v)) }
    | _ -> TypeVisitor.mapChildren (substitute name replacement) expr

/// Can every reference to `name` in `body` be replaced by `arg`? Not when the
/// body assigns to `name`: the assignment would change the caller's variable.
/// The checker refuses a `set!` on a parameter now; this keeps the splice
/// correct if that changes.
/// And a `record-set!` or `record-set` on `name` needs `arg` to be a variable,
/// because its target is a name.
let rec private canSubstitute (name: Name) (arg: TypedExpr) (body: TypedExpr) : bool =
    let here =
        match body.Node with
        | TSet(n, _) when n = name -> false
        | TRecordSet(n, _)
        | TRecordUpdate(n, _) when n = name ->
            match arg.Node with
            | TIdent _ -> true
            | _ -> false
        | _ -> true

    here && TypeVisitor.forallChildren (canSubstitute name arg) body

/// What the program can write after it has read it: the names of variables and
/// of record fields. A substituted argument is read where the body uses the
/// parameter, not at the call, so it must not be one of these.
type private Writable =
    { Variables: Set<Name>
      Fields: Set<Name> }

let private writtenHere (acc: Set<Name>) (expr: TypedExpr) : Set<Name> =
    match expr.Node with
    | TLetMutable(n, _, _)
    | TSet(n, _) -> Set.add n acc
    | _ -> acc

/// The names of the variables that `expr` declares mutable or assigns.
let private writtenIn (expr: TypedExpr) : Set<Name> =
    TypeVisitor.foldExpr writtenHere Set.empty expr

/// An argument that may be duplicated or reordered without changing what the
/// program does or how long it takes. A variable or field that the program
/// can write is not: the body could write it before it reads the parameter.
let rec private isTrivial (writable: Writable) (expr: TypedExpr) : bool =
    match expr.Node with
    | TIdent(n, _) -> not (Set.contains n writable.Variables)
    | TInt _
    | TString _
    | TKeyword _
    | TSymbol _ -> true
    | TGetField(target, field) -> not (Set.contains field writable.Fields) && isTrivial writable target
    | _ -> false

/// Does `expr` have a yield point outside the lambdas in it? The same calls
/// `ColourCheck` reads as one: a call whose callee suspends or is given a
/// suspending callback, an `#:async` import, and a trait method that
/// suspends. A lambda in `expr` has its own colour, so it is not looked in.
let rec private hasYieldPoint (expr: TypedExpr) : bool =
    let here =
        match expr.Node with
        | TApply(target, _, _) -> callSuspends target.Type || wantsSuspendingCopy target.Type
        | TForeignStaticCall(_, _, _, Some meta) -> meta.Await
        | TDotMethodCall(_, _, _, Some meta) -> meta.Await
        | TTraitCall(tref, _, _) -> callSuspends tref.MethodType || wantsSuspendingCopy tref.MethodType
        | TInterfaceCall(_, _, methodType, _, _) -> callSuspends methodType
        | _ -> false

    match expr.Node with
    | TLambda _ -> false
    | _ -> here || TypeVisitor.existsChild hasYieldPoint expr

/// Whether `body` evaluates `name` before anything else that can have an
/// effect. Then the argument can be written in place of `name`, and it is
/// still evaluated once and first, as `(clr-equals (floor x) x)` is from
/// `(= (floor x) x)`, and `(if (< x 0.0) #f #t)` is from `(not (< x 0.0))`.
///
/// - `name` occurs once in `body`.
/// - That occurrence is in the position that `body` evaluates first. The
///   first position of `name` itself is `name`. The first position of these
///   forms is the first position of the operand that they evaluate first:
///   - a call of a named function: the first argument that is not trivial;
///     the arguments before it are trivial, so they have no effect;
///   - an `if` or a `when`: the test;
///   - a `match`: the value matched;
///   - a `let` of a value, mutable or not: the value.
/// - Any other form returns false.
/// - When `arg` has a yield point or is a `match`, no argument is evaluated
///   before the position. C# stores an argument that it has evaluated in a
///   local of its own, or in a field of the state machine, before an `await`
///   and before a `switch` expression. That makes the method larger than the
///   local that the binding gives.
let private evaluatedFirst (writable: Writable) (name: Name) (arg: TypedExpr) (body: TypedExpr) : bool =
    let spills =
        match arg.Node with
        | TMatch _ -> true
        | _ -> hasYieldPoint arg

    let rec first (preceded: bool) (expr: TypedExpr) =
        match expr.Node with
        | TIdent(n, _) -> n = name && not (preceded && spills)
        | TApply({ Node = TIdent(f, _) }, args, []) when f <> name ->
            let rec before (preceded: bool) (args: TypedExpr list) =
                match args with
                | [] -> false
                | ({ Node = TIdent(n, _) } as a) :: _ when n = name -> first preceded a
                | a :: more -> if isTrivial writable a then before true more else first preceded a

            before preceded args
        | TIf(test, _, _)
        | TWhen(test, _, _) -> first preceded test
        | TMatch(scrutinee, _) -> first preceded scrutinee
        | TLet(_, false, fn, value, _) when fn = noParams -> first preceded value
        | TLetMutable(_, value, _) -> first preceded value
        | _ -> false

    occurrences name body = 1 && first false body

/// Binds `parameters` to `args` inside `body`.
///
/// This one decision is what makes monadic code compile to a loop rather than
/// grow the stack, so the two cases are worth spelling out:
///
///   * A **lambda** argument used at most once is *substituted*. Given beta
///     reduction on a direct application, that turns `(k x)` inside `bind`'s
///     body into `((fun (x) ...) x)`, which reduces, which puts the recursive
///     call back in tail position where `LoopLowering` can see it. Let-binding
///     it leaves `(k x)` against a variable, beta never fires, and the monadic
///     loop becomes stack growth.
///   * The occurrence check is not optional. Substituting a lambda used twice
///     duplicates it, and in a `(do ...)` block the continuation is the entire
///     rest of the block — so a `bind` that mentions its continuation twice
///     would give code size exponential in nesting depth.
///
///   * Any other argument that the body uses once, in the position that the
///     body evaluates first, is also substituted, when the arguments after it
///     are trivial (see `evaluatedFirst`).
///
/// Everything else is bound with a `TLet`, in argument order with the body
/// innermost, which preserves left-to-right evaluation and evaluates each
/// argument exactly once.
let rec private bindArguments
    (writable: Writable)
    (describe: string)
    (parameters: (Name * TypedExpr) list)
    (body: TypedExpr)
    : TypedExpr =

    match parameters with
    | [] -> body
    | (name, arg) :: rest ->
        let substitutable =
            if not (canSubstitute name arg body) then
                false
            elif isTrivial writable arg then
                true
            else
                match arg.Node with
                | TLambda _ ->
                    let n = occurrences name body

                    if n <= 1 then
                        true
                    else
                        warn
                            $"%s{describe} mentions its parameter '%s{Gensym.baseName (Name.text name)}' %d{n} times and is given a function there, so it cannot be substituted. It is bound to a local instead — correct, but the call it wraps will not be a tail call, and a loop written through it will grow the stack."

                        false
                | _ ->
                    // A value used once and first, with every later argument
                    // trivial and so substituted too: it is still evaluated
                    // once and in order, and the call needs no local. A local
                    // in an operand of `and` makes `Codegen` write the `and`
                    // as statements, which makes the method larger.
                    evaluatedFirst writable name arg body
                    && rest |> List.forall (fun (n, a) -> isTrivial writable a && canSubstitute n a body)

        if substitutable then
            bindArguments writable describe rest (substitute name arg body)
        else
            let inner = bindArguments writable describe rest body

            { Type = inner.Type
              Range = arg.Range
              Node = TLet(name, false, noParams, arg, inner) }

/// Reduces `((fun (x ...) body) a ...)` in place.
///
/// Substituting a continuation is only half of the trick; without this the
/// result is a genuine closure call, which C# will not turn into a jump and
/// which `LoopLowering` cannot see through.
let rec private betaReduce (writable: Writable) (expr: TypedExpr) : TypedExpr =
    let expr = TypeVisitor.mapChildren (betaReduce writable) expr

    match expr.Node with
    | TApply({ Node = TLambda(parameters, lambdaBody) }, args, [])
        when parameters.Length = args.Length ->
        // The lambda's own binders are freshened first: `args` are expressions
        // from the *caller's* scope and a binder inside the lambda could
        // otherwise capture one of their free variables.
        let freshBody, subst = AlphaRename.freshenTyped parameters lambdaBody
        let renamed = parameters |> List.map (fun p -> Map.tryFind p subst |> Option.defaultValue p)
        betaReduce writable (bindArguments writable "this lambda" (List.zip renamed args) freshBody)
    | _ -> expr

// ---------------------------------------------------------------------------
// Bodies of functions that take a function
// ---------------------------------------------------------------------------

/// The largest body, in untyped nodes, that is published for inlining without
/// being asked. A call is then inlined only where it is given a function, and
/// the copy is what removes the call through it; past this size the copy
/// costs more than the call. It was 100. A function written `#:inline` has no
/// such limit: its author asked for the copy.
[<Literal>]
let private maxInlineBodySize = 50

let private exprSize (expr: Ast.Expr) : int = LoopDesugar.guardFreeSize expr

let rec private solvedType (t: HMType) : HMType =
    match t with
    | TMeta { Value = Some inner } -> solvedType inner
    | _ -> t

let private isFunctionType (t: HMType) =
    match solvedType t with
    | TFun _ -> true
    | _ -> false

/// Does a function value flow out of `expr`: a lambda, or a function named as a
/// value rather than called? Somewhere in it, not only at the top: a union case
/// or a record can carry one.
///
/// An ordinary function given where a bjoroutine is expected is bridged when
/// the code is emitted, at the place it is given (`Colour.Lift`). A bjoroutine
/// copied over a call that is given one would call it as the callee's own
/// parameter, past the bridge, and await what an ordinary function returns.
/// So such a call is not copied.
let rec private passesFunction (expr: TypedExpr) : bool =
    match expr.Node with
    | TLambda _ -> true
    | TIdent _ -> isFunctionType expr.Type
    | TApply(target, args, kwArgs) ->
        (match target.Node with
         | TIdent _ -> false
         | _ -> passesFunction target)
        || args |> List.exists passesFunction
        || kwArgs |> List.exists (snd >> passesFunction)
    | _ -> TypeVisitor.existsChild passesFunction expr

/// Does `expr` call a `defbjouble` whose copy the colour around the call
/// chooses? Such a call in a lambda or in a function's body takes the parking
/// copy; spliced into a bjoroutine, it would take the suspending one. Inlining
/// must not change which copy runs, so a body with one is not spliced.
let rec private callsColourChosenDouble (env: Env) (expr: TypedExpr) : bool =
    match expr.Node with
    | TApply({ Node = TIdent(name, _) }, _, _) when Map.containsKey name env.Registry.DoubleDefs -> true
    | _ -> TypeVisitor.existsChild (callsColourChosenDouble env) expr

/// Whether every constraint of the binding `name` is over a .NET interface,
/// such as `(where (Num %n))`. A function constrained only by these takes no
/// dictionary: C# has the constraint as a `where` clause, and a copy at a
/// type that satisfies it needs nothing either.
let private onlyClrConstraints (env: Env) (name: Name) : bool =
    match NameMap.tryFind name env.Bindings with
    | Some { Scheme = Scheme(_, constraints, _) } ->
        constraints
        |> List.forall (fun c -> isClrTrait env.Registry (TypeEnv.originalTraitName env.Registry c.TraitName))
    | None -> false

/// Whether `t` names no type variable and no type that is not known yet.
let rec private isGround (t: HMType) : bool =
    match t with
    | TVar _ -> false
    | TMeta { Value = Some inner } -> isGround inner
    | TMeta _ -> false
    | TCon(_, ts)
    | TTuple ts -> List.forall isGround ts
    | TFun(ps, r, _) -> List.forall isGround (r :: ps)
    | _ -> false

/// The keyword parameters of an argument list, in the order they were
/// declared, and their defaults.
let private keywordsOf (args: Ast.DefunArg list) : Name list * Ast.Expr list =
    args
    |> List.choose (function
        | Ast.KeywordArg(n, d) -> Some(n, d)
        | _ -> None)
    |> List.unzip

/// Whether the body of `name`, or a default of one of its keyword parameters,
/// names `name` where no parameter hides it.
let private callsItself (name: Name) (args: Ast.DefunArg list) (body: Ast.Expr) : bool =
    let parameters = Ast.mandatoryNames args
    let keywords, defaults = keywordsOf args
    let mentions (bound: Name list) (e: Ast.Expr) = Set.contains name (AlphaRename.freeNames (Set.ofList bound) e)

    mentions (parameters @ keywords) body
    || (defaults |> List.mapi (fun i d -> mentions (parameters @ List.truncate i keywords) d) |> List.exists id)

/// Publishes the body of every function of this module that takes a function,
/// so that a call given a known function can be inlined, here and in each
/// module that imports it. See `inlineFunctionCall`.
///
/// The bodies go in `ConstrainedBodies`, which `Exports` and the metadata
/// already carry. `Monomorphise` copies only the bodies whose function has a
/// constraint that costs a dictionary, so it does not see these.
///
/// A function is published if it has a parameter of function type, has only
/// mandatory parameters, has no `(where ...)`, is not a `defbjouble` whose
/// copy the colour around a call chooses, is not written `#:no-inline`, and
/// its body is at most `maxInlineBodySize` nodes.
///
/// A function written `#:inline`, ordinary or a bjoroutine, is published on
/// the same terms with no limit on its size and no parameter of function type
/// needed, if it does not name itself: a copy of a recursive body still holds
/// the call. It may have keyword parameters, which are published with their
/// defaults, but no rest parameter. It is copied at its plain calls (see
/// `inlineOptedIn`). Where it cannot be published, a warning says why, since
/// its author asked.
let publishBodies
    (env: Env)
    (moduleOf: Map<Name, string * Name>)
    (decls: Ast.Decl list)
    (typed: TDecl list)
    : Env =
    let ownModuleName, ownDecls =
        match List.tryLast decls with
        | Some(Ast.DModule(name, inner, _)) -> Name.text name, inner
        | _ -> "", decls

    let typedOwn =
        match List.tryLast typed with
        | Some(TModule(_, inner, _)) -> inner
        | _ -> typed

    let takesFunction =
        typedOwn
        |> List.choose (function
            | TDefun(name, _, args, [], None, _, _, _, _) when args |> List.exists (snd >> isFunctionType) -> Some name
            | _ -> None)
        |> Set.ofList

    let unconstrained (name: Name) =
        match NameMap.tryFind name env.Bindings with
        | Some { Scheme = Scheme(_, [], _) } -> true
        | _ -> false

    // A `defbjouble` that takes a `-?->` gives its `#:bjo` body: it is the
    // Bjolang loop, where the `#:sync` body calls a .NET method with a
    // delegate, and inlining that gains nothing. Re-inferred with an ordinary
    // callback the `#:bjo` body is ordinary, and does what the `#:sync` body
    // does. Such a function is not in `DoubleDefs`, which holds the ones
    // whose copy the colour around the call chooses.
    //
    // A definition written `#:no-inline` is not published.
    let noInline =
        ownDecls
        |> List.choose (function
            | Ast.DNoInline(name, _) -> Some name
            | _ -> None)
        |> Set.ofList

    let optedIn =
        ownDecls
        |> List.choose (function
            | Ast.DInline(name, r) -> Some(name, r)
            | _ -> None)
        |> Map.ofList

    // An ordinary function or a `defbjouble`'s `#:bjo` body, for a call given
    // a known function; and any function written `#:inline`.
    let candidates =
        ownDecls
        |> List.choose (function
            | Ast.DDefun(name, args, body, _, _) when Map.containsKey name optedIn -> Some(name, args, body, true)
            | Ast.DDefDouble(name, args, _, bjoBody, _) when Map.containsKey name optedIn ->
                Some(name, args, bjoBody, true)
            | Ast.DDefun(name, args, body, Ast.Ordinary, _) when Set.contains name takesFunction ->
                Some(name, args, body, false)
            | Ast.DDefDouble(name, args, _, bjoBody, _) when Set.contains name takesFunction ->
                Some(name, args, bjoBody, false)
            | _ -> None)
        |> List.filter (fun (name, _, _, _) -> not (Set.contains name noInline))

    // Why a function cannot be published, or None.
    let refusal (name: Name) (args: Ast.DefunArg list) (body: Ast.Expr) (isInline: bool) : string option =
        if Name.text name = "main" then Some "it is main"
        // One constrained only over .NET interfaces passes no dictionary, and
        // is copied where it is called at a type that is known.
        elif not (unconstrained name) && not (isInline && onlyClrConstraints env name) then
            Some "it has a (where ...), and its calls pass a dictionary"
        elif Map.containsKey name env.Registry.ConstrainedBodies then Some "its body is published already, for a copy at each type"
        elif Map.containsKey name env.Registry.DoubleDefs then Some "the colour around each call chooses which of its bodies runs"
        elif Set.contains name env.Registry.GeneratedCopies || Set.contains name env.Registry.InferredCopies then
            Some "it is a generated copy"
        elif args |> List.exists (function Ast.RestArg _ -> true | _ -> false) then
            Some "it has a rest parameter"
        // A keyword parameter only where its author asked: a call given a
        // function is copied for the sake of the function, and the copy of a
        // default would be all it gained.
        elif not isInline && not (args |> List.forall (function Ast.MandatoryArg _ -> true | _ -> false)) then
            Some "it has a keyword parameter"
        elif isInline && callsItself name args body then
            Some "it calls itself, and a copy would still hold the call"
        elif not isInline && exprSize body > maxInlineBodySize then Some "it is too large"
        else None

    let bodies =
        candidates
        |> List.choose (fun (name, args, body, isInline) ->
            // A constrained function written `#:inline` is copied into its
            // calls by way of `Monomorphise`'s copies at each type (see
            // `InlineCopies`), so it is not refused there.
            let copiedAtEachType =
                match Map.tryFind name env.Registry.ConstrainedBodies with
                | Some tpl -> tpl.Inline && not (unconstrained name)
                | None -> false

            match refusal name args body isInline with
            | Some _ when copiedAtEachType -> None
            | Some why ->
                if isInline then
                    let r = optedIn[name]
                    Diagnostics.warn $"'%s{(Name.text name)}' is written #:inline, but is not inlined: %s{why}.
  at %s{Lexer.formatPos r}"
                None
            | None ->
                let parameters = Ast.mandatoryNames args
                let keywords, defaults = keywordsOf args

                // The free names of the defaults as well as the body's: a
                // default is spliced where the call is, and names what its
                // own module can see.
                let qualification =
                    (AlphaRename.qualificationOf moduleOf (parameters @ keywords) body
                     :: (defaults
                         |> List.mapi (fun i d ->
                             AlphaRename.qualificationOf moduleOf (parameters @ List.truncate i keywords) d)))
                    |> List.fold (fun acc m -> Map.fold (fun a k v -> Map.add k v a) acc m) Map.empty

                Some(
                    name,
                    ({ Params = parameters
                       Keywords = keywords
                       Defaults = Lazy<_>.CreateFromValue defaults
                       Body = Lazy<_>.CreateFromValue body
                       Qualification = qualification
                       OriginModule = ownModuleName
                       Inline = isInline
                       Imported = false }
                    : InlineTemplate)
                ))

    { env with
        Registry =
            { env.Registry with
                ConstrainedBodies =
                    bodies |> List.fold (fun acc (k, v) -> Map.add k v acc) env.Registry.ConstrainedBodies
                NotInlined = noInline } }

// ---------------------------------------------------------------------------
// The pass
// ---------------------------------------------------------------------------

/// Keyed on the **implementation** (`implKey`), never on the type arguments a
/// call gives it.
///
/// That is deliberate: `Vec<Vec<int>>` and `Vec<int>` share a key, so the inner
/// one falls back to a call. Never incorrect, occasionally less inlining than
/// would be theoretically possible — and a key that followed the call's type
/// arguments is exactly what reintroduces non-termination. A program has
/// finitely many implementations, so a key per implementation does not.
let private inlineKey (traitName: Name) (methodName: Name) (implKey: string) =
    $"%s{Name.text traitName}::%s{Name.text methodName}::%s{implKey}"

/// The key of a function's body in `Active`, in the namespace of the trait keys
/// but never equal to one: those hold two `::`, this one starts with `fn`.
let private functionKey (originModule: string) (originalName: Name) =
    $"fn::%s{originModule}::%s{Name.text originalName}"

/// What a splice is made for, which decides what it costs and when it is
/// given up.
type private SpliceKind =
    /// A trait method's implementation, resolved statically. Free.
    | TraitMethod
    /// A function given a known function, for the sake of that function: given
    /// up when the function would only be bound to a local.
    | GivenFunction
    /// A function written `#:inline`, at a plain call. `suspending` is its
    /// colour: a bjoroutine's copy must keep a yield point, an ordinary one's
    /// must have none.
    | OptedIn of suspending: bool

type private Ctx =
    { Env: Env
      /// Threaded functionally, so it pops on backtracking: a sibling call to
      /// the same method elsewhere in the tree still inlines, and only cycles on
      /// the *current path* fall back to a call.
      Active: Set<string>
      /// Top-level name -> the module and name it was written as. A call names a
      /// function by what this module calls it, and a published body is found
      /// by what its own module called it.
      ModuleOf: Map<Name, string * Name>
      /// The same, by the qualified name a spliced body calls it by.
      Qualified: Map<Name, string * Name>
      /// Every name the declaration being inlined binds anywhere. A name in it
      /// may mean the local and not the top-level function of that name, so
      /// it is not taken for the function.
      Shadowed: Set<Name>
      /// In a `match` guard. A guard is emitted as `case ... when`, which has
      /// no place for the statements a spliced loop needs, so a function call
      /// there is not inlined.
      InGuard: bool
      /// In the body of a loop: a member of a `TLetRec`, which is what a named
      /// `let` and a `(loop ...)` are until `LoopLowering`.
      InLoop: bool
      /// In a body spliced by this traversal.
      InSplice: bool
      /// The second of the two passes over a declaration. See `inlineDecl`.
      SecondPass: bool
      /// The variables and fields an argument is not substituted for.
      Writable: Writable
      /// The typed nodes function splices may still add to the declaration
      /// being inlined. Shared by the two passes and by nested splices.
      Budget: int ref
      /// The code here runs where a yield point is allowed: the body of a
      /// bjoroutine, or of a lambda whose type suspends. A bjoroutine's call
      /// is spliced only here, so that the splice moves no yield point to a
      /// place `ColourCheck` would refuse it, which runs after this pass.
      CanSuspend: bool
      /// Splice only what the language requires: a call to a method of an
      /// `InlineTrait`, such as `Monad`'s `bind`. A loop whose recursive call
      /// is in the continuation passed to `bind` is a loop only once `bind` is
      /// spliced and the continuation reduced. Set when the optimizations are
      /// off (`BJOLANG_NO_OPT`).
      MandatoryOnly: bool }

/// How much a declaration may grow by function splices: `GrowthFactor` times
/// its own size, and at least `GrowthFloor` nodes, so that a small function
/// can take a few calls. One node is about 1.5 to 2 bytes of IL. A copy of an
/// ordinary function written `#:inline` does not count (see `spliceTemplate`).
[<Literal>]
let private GrowthFactor = 2

[<Literal>]
let private GrowthFloor = 300


let private typedSize (expr: TypedExpr) : int = TypeVisitor.guardFreeSize expr

/// The module and name of the top-level function `name` means here, if it
/// means one.
let private topLevelFunction (ctx: Ctx) (name: Name) : (string * Name) option =
    match Map.tryFind name ctx.Qualified with
    | Some origin -> Some origin
    | None when Set.contains name ctx.Shadowed -> None
    | None -> Map.tryFind name ctx.ModuleOf

/// The names `expr` binds anywhere in it: the binders `AlphaRename` renames.
let private localBinders (expr: TypedExpr) : Set<Name> =
    let here (e: TypedExpr) : Name list =
        match e.Node with
        | TLet(n, _, fn, _, _) -> n :: fn.Params
        | TLetRec(bindings, _) -> bindings |> List.collect (fun (n, _, fn, _) -> n :: fn.Params)
        | TLetTuple(names, _, _) -> names
        | TLetMutable(n, _, _) -> [ n ]
        | TLambda(ps, _) -> ps
        | TMatch(_, clauses) -> clauses |> List.collect (fun c -> AlphaRename.patternNames c.Pattern)
        | TDefMatch(binder, _, _, arms) ->
            AlphaRename.patternNames binder
            @ (arms |> List.collect (fun a -> AlphaRename.patternNames a.Pattern))
        | TWithReturn(n, _) -> [ n ]
        | _ -> []

    let mutable acc = Set.empty

    let rec go (e: TypedExpr) =
        for n in here e do acc <- Set.add n acc
        TypeVisitor.iterChildren go e

    go expr
    acc

/// The call that stands in for an inlined body: the impl's own method, named
/// directly. Emitted whenever inlining would recur, whenever the occurrence
/// check refuses, and whenever no template was registered at all.
let private landingPad (env: Env) (tref: TraitRef) (implKey: string) (tyArgs: HMType list) (args: TypedExpr list) (kwArgs: (Name * TypedExpr) list) (expr: TypedExpr) : TypedExpr =
    let kind =
        match Map.tryFind tref.Trait env.Registry.Traits with
        | Some info -> info.Kind
        | None -> InterfaceTrait

    // A conditional impl has no singleton to route through: its dictionary has
    // to be built out of the evidence its `(where ...)` demands, and that is
    // `Lowering`'s job. Handing the call back unchanged is what asks for it —
    // the node still says which implementation was chosen. An impl with only a
    // `(where (Num %a))` is handed back too, because `Lowering` checks that
    // constraint at the type the call is made at. So is a `#:via` impl, which
    // has no class: its dictionary is the via type's.
    let conditional =
        match ChampMap.tryFind (RegistryKey.impl tref.Trait implKey) env.Registry.ImplTargets with
        | Some target -> target.Via.IsSome || not target.Constraints.IsEmpty
        | None -> false

    // A member-level `(where ...)` is the same story as a conditional impl:
    // the call takes a dictionary argument built out of evidence, and that is
    // `Lowering`'s job. (A *splice* of such a member never needs one — the
    // body is re-checked source, and its trait calls resolve at the concrete
    // types — but a landing pad is a call to the compiled method, which
    // declares the parameter.)
    if conditional || not tref.MemberConstraints.IsEmpty then
        { expr with Node = TTraitCall(tref, args, kwArgs) }
    else

    // The method's own arrow, as instantiation left it. The pad names the
    // impl's method, which was emitted at the colour the trait declared, so an
    // `->` here would leave the call unawaited against an `async` member — and
    // the parameters carry the cell a `-?->` was instantiated to, which is what
    // `EffectGraph` reads to choose between this pad and the twin's.
    let calleeType =
        match tref.MethodType with
        | TFun(paramTypes, _, eff) -> TFun(paramTypes, expr.Type, eff)
        | other -> other

    let callee =
        { Type = calleeType
          Range = expr.Range
          Node = TIdent(landingPadName kind tref.Trait implKey tref.Method, tyArgs) }
        : TypedExpr

    { expr with Node = TApply(callee, args, kwArgs) }

/// The type variables of a template's signature, and the types that one call
/// gives them.
type private CallTypes =
    { /// Every type variable of the signature, without its `'`.
      Known: Set<Name>
      /// Each variable that the call gives a type, with the type.
      Given: (Name * HMType) list }

/// The `CallTypes` of a call to a function with this binding. `tArgs` are the
/// type arguments of the call, in the order of the scheme's type variables.
let private functionTypes (binding: Binding option) (tArgs: HMType list) : CallTypes =
    match binding with
    | Some b ->
        let (Scheme(vars, _, _)) = b.Scheme
        let typeVars = schemeTypeVars b.Scheme

        { Known = vars |> List.map AlphaRename.bareVar |> Set.ofList
          Given = if typeVars.Length = tArgs.Length then List.zip typeVars tArgs else [] }
    | None -> { Known = Set.empty; Given = [] }

/// The `CallTypes` of a call to a method of an implementation. `tyArgs` are
/// what `TraitRef.Resolved` holds: the types of the implementation's type
/// variables, in the order of `Traits.instantiateImplPrefix`.
let private implTypes (env: Env) (traitName: Name) (implKey: string) (tyArgs: HMType list) : CallTypes =
    match ChampMap.tryFind (RegistryKey.impl traitName implKey) env.Registry.ImplTargets with
    | Some target ->
        let vars = target.FixedPrefix |> List.collect typeVarsOf |> List.distinct

        { Known = vars |> List.map AlphaRename.bareVar |> Set.ofList
          Given = if vars.Length = tyArgs.Length then List.zip vars tyArgs else [] }
    | None -> { Known = Set.empty; Given = [] }

/// The types that a spliced body writes, at the call: a substitution for
/// `AlphaRename.substBodyTypes`.
///
/// - A type variable of the signature is replaced by the type that the call
///   gives it, as a surface type. Inside a generic caller, that type can be a
///   variable of the caller. A type that cannot be spelled is left as
///   written: the copy then does not check, and the call stays.
/// - Any other type variable is the body's own, as the `%b` of a local
///   function's signature. It gets a fresh name, so that it is not taken for
///   a variable of the caller.
///
/// The types are spelled at a range with no file: they are not names that
/// the source wrote, so `DotNetInterop.checkNameable` does not apply to them.
let private spliceTypes (env: Env) (r: Lexer.Range) (types: CallTypes) (parts: Ast.Expr list) : Map<Name, Ast.FType> =
    let written = parts |> List.map AlphaRename.bodyTypeVars |> Set.unionMany

    if written.IsEmpty then
        Map.empty
    else

    let at = { r with File = "" }

    let given =
        types.Given
        |> List.choose (fun (v, t) ->
            let v = AlphaRename.bareVar v

            if Set.contains v written then
                Annotations.spellType env.Registry true at (eraseUnits (prune env.Registry t))
                |> Option.map (fun ft -> v, ft)
            else
                None)

    // In the order of the variables' text, which is the order the fresh
    // names are drawn in.
    let own =
        written
        |> Name.sortByText
        |> List.filter (fun v -> not (Set.contains v types.Known))
        |> List.map (fun v -> v, Ast.TName(Gensym.fresh ("'" + Name.text v), at))

    Map.ofList (given @ own)

// ---------------------------------------------------------------------------
// The copies a splice checks
// ---------------------------------------------------------------------------

/// A template's body and defaults as they are spliced at one call: freshened,
/// checked at the call's types, and qualified.
type private Copy =
    { /// The mandatory parameters, as the body names them.
      Params: Name list
      /// Each keyword parameter -> the name the body and the defaults give it.
      Keywords: Map<Name, Name>
      Body: TypedExpr
      /// The body as checked, before its names were qualified. `DoubleDefs`
      /// knows a name as written. Read only, so never renamed.
      Checked: TypedExpr
      /// The keyword parameters the call leaves out, by the body's name, each
      /// with its default.
      Defaults: (Name * TypedExpr) list
      /// Every parameter the call binds: the mandatory ones, then the keyword
      /// ones the call gives, then the ones it leaves out.
      Roots: Name list }

/// `t` with every solved metavariable replaced by its solution, or `None`
/// when it holds an open metavariable, an open effect, a unit or an
/// associated type: two calls with such a type cannot share a copy.
let rec private groundOf (t: HMType) : HMType option =
    let all (ts: HMType list) =
        let gs = ts |> List.map groundOf
        if gs |> List.forall Option.isSome then Some(gs |> List.map Option.get) else None

    match t with
    | TMeta { Value = Some inner } -> groundOf inner
    | TCon(n, ts) -> all ts |> Option.map (fun ts -> TCon(n, ts))
    | TTuple ts -> all ts |> Option.map TTuple
    | TFun(ps, r, eff) ->
        match pruneEffect eff, all (r :: ps) with
        | (ESync | EAsync) as eff, Some(r :: ps) -> Some(TFun(ps, r, eff))
        | _ -> None
    // A type variable is rigid: no unification binds it, so copies can share
    // it.
    | TVar _ -> Some t
    | _ -> None

/// Whether every type in a checked copy is ground: the type of each node, the
/// type arguments of each name, and the types of each trait call. A copy that
/// holds an open metavariable is not kept, because a later unification in one
/// splice would then bind it in the other.
let private groundCopy (expr: TypedExpr) : bool =
    TypeVisitor.foldExpr
        (fun ok (e: TypedExpr) ->
            ok
            && (groundOf e.Type).IsSome
            && (match e.Node with
                | TIdent(_, tArgs) -> tArgs |> List.forall (groundOf >> Option.isSome)
                | TTraitCall(tref, _, _) ->
                    (groundOf tref.MethodType).IsSome
                    && tref.Holes |> List.forall (groundOf >> Option.isSome)
                | _ -> true))
        true
        expr

/// What a kept copy is kept by: the template, the colour of the call, and
/// every type the check of the copy starts from, each ground.
[<CustomEquality; NoComparison>]
type private CopyKey =
    { Key: string
      Template: InlineTemplate
      Env: Env
      Suspending: bool
      Types: HMType list
      Keywords: Name list }

    member k.Equals(o: CopyKey) =
        not (obj.ReferenceEquals(o, null))
        && k.Key = o.Key
        && obj.ReferenceEquals(k.Template, o.Template)
        && obj.ReferenceEquals(k.Env, o.Env)
        && k.Suspending = o.Suspending
        && k.Keywords = o.Keywords
        && k.Types = o.Types

    interface System.IEquatable<CopyKey> with
        member k.Equals(o: CopyKey) = k.Equals(o)

    override k.Equals(other: obj) =
        match other with
        | :? CopyKey as o -> k.Equals(o)
        | _ -> false

    override k.GetHashCode() =
        System.HashCode.Combine(k.Key, LanguagePrimitives.PhysicalHash k.Env, k.Suspending, hash k.Types)

/// The copies checked so far in this compilation. A template is spliced at the
/// same types many times, and checking it again is most of what a splice costs.
let private keptCopies = Compilation.PerDictionary<CopyKey, Copy>()

/// The copy of `tpl` that a call splices: freshened, checked at the call's
/// types, and qualified.
///
/// - The body is checked again at each call, at the arguments' types and not
///   at fresh metavariables: what a body becomes depends on what it is
///   applied to, such as which implementation a trait call in it means.
/// - A copy checked at ground types is kept. A later call at the same types,
///   from the same template and environment, takes the kept copy with every
///   binder and parameter renamed, which is the copy the check would make.
let private checkCopy
    (env: Env)
    (tpl: InlineTemplate)
    (args: TypedExpr list)
    (kwArgs: (Name * TypedExpr) list)
    (expr: TypedExpr)
    (types: CallTypes)
    (suspending: bool)
    : Copy =
    // 1. Freshen at the splice. Mandatory, and *not* something the global
    //    uniquifying pass can do afterwards: renaming preserves meaning, it
    //    cannot recover a meaning the splice already destroyed.
    //    A `(by-colour ...)` takes the body of the colour of the call: its
    //    `#:sync` one, unless the call is a bjoroutine's.
    let isBound (n: Name) = NameMap.containsKey n env.Bindings

    let body =
        AlphaRename.reachHidden isBound tpl.Qualification (ColourTwins.resolveIn suspending tpl.Body.Value)

    // The types the body and its defaults write, at this call (see
    // `spliceTypes`). The source names the types it was checked at, and
    // re-inference resolves each name again.
    let defaults = if tpl.Keywords.IsEmpty then [] else tpl.Defaults.Value
    let typeSubst = spliceTypes env expr.Range types (body :: defaults)

    let atCall (e: Ast.Expr) =
        if typeSubst.IsEmpty then e else AlphaRename.substBodyTypes typeSubst e

    // A keyword parameter is a parameter of the body as a mandatory one
    // is, and is freshened with them.
    let freshBody, subst = AlphaRename.freshen (tpl.Params @ tpl.Keywords) (atCall body)
    let freshOf (p: Name) = Map.tryFind p subst |> Option.defaultValue p
    let freshParams = tpl.Params |> List.map freshOf

    // The type of each keyword parameter at this call. The callee's arrow
    // lists the mandatory parameters, then the keyword ones in the order
    // they were declared.
    let keywordType (i: int) : HMType =
        match expr.Node with
        | TApply({ Type = calleeType }, _, _) ->
            match solvedType calleeType with
            | TFun(ps, _, _) when ps.Length > tpl.Params.Length + i ->
                eraseUnits (prune env.Registry ps[tpl.Params.Length + i])
            | _ -> failwith "the callee's type has no keyword parameters"
        | _ -> failwith "the splice is not of a call"

    // The keyword parameters the call leaves out, in the order they were
    // declared, each with its default. The default's own binders are
    // freshened, and the parameters it reads are the body's.
    let supplied (k: Name) = kwArgs |> List.exists (fun (n, _) -> n = k)

    let missing =
        if tpl.Keywords.IsEmpty then
            []
        else
            List.zip tpl.Keywords tpl.Defaults.Value
            |> List.indexed
            |> List.filter (fun (_, (k, _)) -> not (supplied k))
            |> List.map (fun (i, (k, d)) ->
                let d = AlphaRename.reachHidden isBound tpl.Qualification (atCall d)
                let d, _ = AlphaRename.freshen [] d
                i, freshOf k, AlphaRename.renameFree subst d)

    // 2. Each parameter is bound at the argument's *concrete* type. Not a
    //    fresh metavariable: the whole point of re-inference is that the
    //    body gets to see what it is actually being applied to.
    //    Checked under the module the *body* came from, not the one it is
    //    landing in: a template may name something its own module is
    //    allowed to name and this one is not.
    //    A keyword parameter the call gives is bound at its argument's
    //    type too, and one it leaves out at the parameter's type here.
    let parameterTypes =
        (List.zip freshParams args |> List.map (fun (n, (a: TypedExpr)) -> n, a.Type))
        @ (kwArgs |> List.map (fun (k, (a: TypedExpr)) -> freshOf k, a.Type))
        @ (missing |> List.map (fun (i, n, _) -> n, keywordType i))

    let spliceEnv =
        parameterTypes
        |> List.fold
            (fun acc (name, t) ->
                addLocalBinding
                    name
                    // Units are erased by now (`EraseUnits`), and a
                    // record's field types in the registry still have
                    // them.
                    { Scheme = Scheme([], [], eraseUnits (prune env.Registry t))
                      IsMutable = false }
                    acc)
            { env with CurrentModule = tpl.OriginModule }

    // A body of another module may call a method of a trait that this
    // module does not import.
    let spliceEnv =
        if tpl.OriginModule <> env.CurrentModule then
            let parameters = parameterTypes |> List.map fst

            (freshBody :: (missing |> List.map (fun (_, _, d) -> d)))
            |> List.fold
                (fun acc part -> fst (TypeEnv.reachTraitMethods tpl.Qualification parameters part acc))
                spliceEnv
        else
            spliceEnv

    // The caller's type variables, which the arguments and the call's type
    // arguments name, are one type for the whole copy, as a signature's
    // variables are for its body (see `Unification.scopedTypeVars`). A
    // local function of the copy is not generalized over them.
    let callerVars =
        (types.Given |> List.map snd) @ (parameterTypes |> List.map snd)
        |> List.collect (freeTVars env.Registry)
        |> Set.ofList

    let outerScoped = Unification.scopedTypeVars.Value
    Unification.scopedTypeVars.Value <- Set.union outerScoped callerVars

    let typedBody, typedDefaults =
        try
            // 3. Re-infer the body expression directly. Never re-wrapped as a
            //    lambda first: `infer`'s `EFun` case binds each parameter to a fresh
            //    metavariable in a scope of its own, which would throw away the
            //    concrete argument types just supplied.
            let bodyType, typedBody = InferExpr.infer spliceEnv freshBody
            unify env.Registry (eraseUnits (prune env.Registry bodyType)) (eraseUnits (prune env.Registry expr.Type))

            //    Each default the call needs is checked against its parameter's
            //    type, as `CheckDecl` checks it at home: `#:by 1` of a walk in
            //    doubles is a double.
            let typedDefaults =
                missing
                |> List.map (fun (i, name, d) ->
                    let expected = keywordType i
                    let t, typed = InferExpr.inferChecked expected spliceEnv d
                    unify env.Registry (eraseUnits (prune env.Registry t)) expected
                    name, typed)

            // Obligations raised by the body — a `bind` calling `bind` — are
            // discharged here, before anything looks at the result.
            Traits.solvePending spliceEnv
            typedBody, typedDefaults
        finally
            Unification.scopedTypeVars.Value <- outerScoped

    let typedBody = TypeEnv.resolveOpenCaseNames typedBody

    // 4. Free names now say which module they came from.
    let qualified = AlphaRename.applyQualification tpl.Qualification typedBody

    let qualifiedDefaults =
        typedDefaults
        |> List.map (fun (n, d) ->
            n, AlphaRename.applyQualification tpl.Qualification (TypeEnv.resolveOpenCaseNames d))

    let suppliedNames = kwArgs |> List.map (fun (k, _) -> freshOf k)

    { Params = freshParams
      Keywords = tpl.Keywords |> List.map (fun k -> k, freshOf k) |> Map.ofList
      Body = qualified
      Checked = typedBody
      Defaults = qualifiedDefaults
      Roots = freshParams @ suppliedNames @ (missing |> List.map (fun (_, n, _) -> n)) }

/// `copy` with a fresh name for every binder and every parameter.
let private renamed (copy: Copy) : Copy =
    let names =
        copy.Roots @ (copy.Keywords |> Name.entriesByText |> List.map snd)
        |> List.distinct
        |> List.map (fun n -> n, Gensym.freshLike n)
        |> Map.ofList

    let rename (n: Name) = Map.tryFind n names |> Option.defaultValue n

    { Params = copy.Params |> List.map rename
      Keywords = copy.Keywords |> Map.map (fun _ n -> rename n)
      Body = AlphaRename.freshenTypedWith names copy.Body
      Checked = copy.Checked
      Defaults = copy.Defaults |> List.map (fun (n, d) -> rename n, AlphaRename.freshenTypedWith names d)
      Roots = copy.Roots |> List.map rename }

/// The copy of `tpl` for this call: one kept from a call at the same types,
/// renamed, or a new one (see `checkCopy`).
let private copyAt
    (env: Env)
    (key: string)
    (tpl: InlineTemplate)
    (args: TypedExpr list)
    (kwArgs: (Name * TypedExpr) list)
    (expr: TypedExpr)
    (types: CallTypes)
    (suspending: bool)
    : Copy =
    let typeOf (t: HMType) = groundOf (eraseUnits (prune env.Registry t))

    let callee =
        match expr.Node with
        | TApply(callee, _, _) -> Some callee.Type
        | _ -> None

    // The callee's type gives the types of the keyword parameters the call
    // leaves out.
    let given =
        (expr.Type :: (args |> List.map (fun a -> a.Type)))
        @ (kwArgs |> List.map (fun (_, a) -> a.Type))
        @ (types.Given |> List.map snd)
        @ Option.toList callee
        |> List.map typeOf

    if given |> List.forall Option.isSome then
        let copyKey =
            { Key = key
              Template = tpl
              Env = env
              Suspending = suspending
              Types = given |> List.map Option.get
              Keywords = (kwArgs |> List.map fst) @ (types.Given |> List.map fst) }

        match keptCopies.TryGetValue copyKey with
        | true, kept -> renamed kept
        | _ ->
            let copy = checkCopy env tpl args kwArgs expr types suspending

            if groundCopy copy.Body && copy.Defaults |> List.forall (snd >> groundCopy) then
                keptCopies[copyKey] <- copy

            copy
    else
        checkCopy env tpl args kwArgs expr types suspending

let rec private inlineExpr (ctx: Ctx) (expr: TypedExpr) : TypedExpr =
    match expr.Node with
    | TTraitCall(tref, args, kwArgs) ->
        let args = args |> List.map (inlineExpr ctx)
        let kwArgs = kwArgs |> List.map (fun (n, e) -> n, inlineExpr ctx e)

        // The first pass decided this call already. Only a body the second
        // pass spliced has trait calls it has not seen.
        if ctx.SecondPass && not ctx.InSplice then
            { expr with Node = TTraitCall(tref, args, kwArgs) }
        else

        match tref.Resolved with
        // Unresolved: an interface trait at a generic receiver. The dictionary
        // pass owns it from here, exactly as before.
        //
        // **This is also the guard that keeps blanket impls sound.** A blanket
        // may differ in *behaviour* from a specific impl, so splicing its body
        // into a function whose implementor is still a type variable would bake
        // in the wrong answer for every caller that has a specific impl. It
        // cannot happen today because a `TVar` hole never resolves — `infer`
        // leaves `Resolved = None` and the call goes out through a dictionary,
        // which is chosen at the concrete instantiation site. An inlining
        // optimization that ever learned to splice at a `TVar` would have to
        // exclude blankets explicitly.
        | None -> { expr with Node = TTraitCall(tref, args, kwArgs) }

        | Some(implKey, tyArgs) ->
            let key = inlineKey tref.Trait tref.Method implKey
            // Formatting traits (`Written`, `Displayed`) already have direct static
            // landing pads and gain nothing from AST-level splicing; splicing derived
            // `write-into` bodies recursively across nested records and unions explodes
            // AST size and compile time.
            let template =
                if Name.text tref.Trait = "Written" || Name.text tref.Trait = "Displayed" then
                    None
                else
                    ChampMap.tryFind (RegistryKey.inlined tref.Trait tref.Method implKey) ctx.Env.Registry.InlineMethods

            // A suspending method is never spliced, and the reason is not the
            // splice itself — it is that splicing dissolves the *call*, and the
            // call is what `ColourCheck` reads to decide whether a yield point
            // is allowed where it is written.
            //
            // Inlined, `(defun (bad n) (fetch n))` became the impl's body with
            // no call left in it, and was accepted; with a generic receiver the
            // same source kept its call and was refused. A program whose
            // acceptance depends on whether the inliner could see the
            // implementor is what this codebase avoids everywhere else, and the
            // landing pad is always a correct answer.
            //
            // The saving given up is negligible against what is left: an await
            // is a state-machine transition, and no call it replaces is cheaper
            // than that.
            //
            // A `-?->` method is spliced or not by the same rule, one step
            // later: the *callback* it was handed decides. Ordinary, nothing
            // suspends and the body is pasted as it always was. Suspending, the
            // splice would leave a yield point behind in a body written in
            // another file — `(map slow xs)` inside a `(seq ...)` reported
            // `list-map` at `prelude.dll:1`, naming a call the reader never
            // wrote — so it becomes the twin's landing pad instead, and the
            // refusal lands on the line that asked for it.
            let mandatory =
                match Map.tryFind tref.Trait ctx.Env.Registry.Traits with
                | Some info -> info.Kind = InlineTrait
                | None -> false

            match template with
            | Some tpl when
                (mandatory || not ctx.MandatoryOnly)
                && not (Set.contains key ctx.Active)
                && tpl.Params.Length = args.Length
                && kwArgs.IsEmpty
                && not (callSuspends tref.MethodType)
                && not (wantsSuspendingCopy tref.MethodType)
                ->
                spliceTemplate
                    ctx
                    key
                    $"the '%s{Name.text tref.Method}' implementation of '%s{Name.text tref.Trait}' for '%s{implKey}'"
                    tpl
                    args
                    []
                    expr
                    TraitMethod
                    (implTypes ctx.Env tref.Trait implKey tyArgs)
                    (fun () -> landingPad ctx.Env tref implKey tyArgs args [] expr)
            | _ -> landingPad ctx.Env tref implKey tyArgs args kwArgs expr

    | TApply({ Node = TIdent(name, _) } as callee, args, kwArgs) ->
        let args = args |> List.map (inlineExpr ctx)
        let kwArgs = kwArgs |> List.map (fun (n, e) -> n, inlineExpr ctx e)
        let call = { expr with Node = TApply(callee, args, kwArgs) }
        // Calls in loops in the first pass, the others in the second: what the
        // budget allows goes to the calls that run most. A body the second
        // pass splices is new, so all its calls are its own to decide.
        let thisPass =
            if ctx.SecondPass then not ctx.InLoop || ctx.InSplice else ctx.InLoop

        if ctx.InGuard || not thisPass || ctx.MandatoryOnly then call
        else
            match inlineOptedIn ctx name callee args kwArgs call with
            | Some inlined -> inlined
            | None when kwArgs.IsEmpty -> inlineFunctionCall ctx name callee args call
            | None -> call

    // A lambda has the colour of its own type, whatever the code around it
    // has: an ordinary lambda in a bjoroutine runs where nothing may suspend.
    // One whose colour is not decided yet is taken as ordinary.
    | TLambda(parameters, body) ->
        { expr with Node = TLambda(parameters, inlineExpr { ctx with CanSuspend = callSuspends expr.Type } body) }

    // A body-local function.
    | TLet(name, true, fn, ({ Node = TLambda _ } as value), body) ->
        let fn = { fn with KeywordArgs = fn.KeywordArgs |> List.map (fun (k, t, d) -> k, t, inlineExpr ctx d) }
        { expr with Node = TLet(name, true, fn, inlineBoundFunction ctx value, inlineExpr ctx body) }

    // A `seq` body is never suspending, and a hoisted form runs in a method of
    // its own.
    | TSeq body -> { expr with Node = TSeq(inlineExpr { ctx with CanSuspend = false } body) }
    | THoist body -> { expr with Node = THoist(inlineExpr { ctx with CanSuspend = false } body) }

    // A spawned call: its operands are bound in the parent by `SpawnSplit`,
    // which runs before this pass. A body spliced here was checked after it,
    // so it is split now, and the result inlined.
    //
    // The call itself stays a call, and its operands are names. A copy of the
    // callee's body would run all of it in the child, which is what
    // `SpawnSplit` decided against.
    | TBjo(body, kind) ->
        let split = SpawnSplit.split expr

        if not (obj.ReferenceEquals(split, expr)) then
            inlineExpr ctx split
        else
            match body.Node with
            | TTraitCall _ -> expr
            | TApply(callee, args, kwArgs) ->
                let callee =
                    match callee.Node with
                    | TIdent _ -> callee
                    | _ -> inlineExpr ctx callee

                let args = args |> List.map (inlineExpr ctx)
                let kwArgs = kwArgs |> List.map (fun (n, e) -> n, inlineExpr ctx e)
                { expr with Node = TBjo({ body with Node = TApply(callee, args, kwArgs) }, kind) }
            // A spawned block runs on a fiber of its own. Left without
            // bjoroutine splices, which are for a call made where it is
            // written.
            | _ -> { expr with Node = TBjo(inlineExpr { ctx with CanSuspend = false } body, kind) }

    // The members of a group are loops: a named `let` or a `(loop ...)`.
    | TLetRec(bindings, body) ->
        let loopCtx = { ctx with InLoop = true }

        let bindings =
            bindings
            |> List.map (fun (n, isFun, fn, value) ->
                let fn =
                    { fn with KeywordArgs = fn.KeywordArgs |> List.map (fun (k, t, d) -> k, t, inlineExpr ctx d) }

                n, isFun, fn, (if isFun then inlineBoundFunction loopCtx value else inlineExpr loopCtx value))

        { expr with Node = TLetRec(bindings, inlineExpr ctx body) }

    // A pattern's view step is emitted in the same place as a guard.
    | TMatch(target, clauses) ->
        let guardCtx = { ctx with InGuard = true }

        let rec mapPattern (p: TypedPattern) =
            TypeVisitor.mapPatternChildrenWith (inlineExpr guardCtx) mapPattern p

        let clauses =
            clauses
            |> List.map (fun c ->
                { Pattern = mapPattern c.Pattern
                  Guard = c.Guard |> Option.map (inlineExpr guardCtx)
                  Body = inlineExpr ctx c.Body })

        { expr with Node = TMatch(inlineExpr ctx target, clauses) }

    | _ -> TypeVisitor.mapChildren (inlineExpr ctx) expr

/// The lambda of a function-shaped binding: a body-local function, a named
/// `let`, or a `(loop ...)`.
///
/// Its colour may not be decided yet. `EffectGraph` decides it later, and
/// `LoopLowering` decides whether a loop becomes a `while` in the enclosing
/// member. One that is decided is used as it is. One that is not takes the
/// colour of the code around it: as a `while` it is that code, and as a
/// function it may suspend if it is given the suspending colour, which is
/// what a call to a bjoroutine in it asks for.
///
/// If it is given the ordinary colour after all, the call was an error there,
/// and so is its copy: a copy is made only of a body with a yield point of its
/// own (see `spliceTemplate`). The copy cannot turn an error into a program
/// that compiles, and it leaves the code around it reaching a yield point
/// where the call did.
and private inlineBoundFunction (ctx: Ctx) (value: TypedExpr) : TypedExpr =
    match value.Node with
    | TLambda(parameters, body) ->
        let canSuspend =
            match solvedType value.Type with
            | TFun(_, _, eff) ->
                match pruneEffect eff with
                | EAsync -> true
                | EMeta _ -> ctx.CanSuspend
                | _ -> false
            | _ -> false

        { value with Node = TLambda(parameters, inlineExpr { ctx with CanSuspend = canSuspend } body) }
    | _ -> inlineExpr ctx value

/// Is `arg` a function whose body is known here: a lambda, or a top-level
/// function? Only such an argument makes inlining the call worth it, because
/// only then does the call through it become a direct call or the lambda's
/// body.
///
/// A lambda with a yield point in its body is not. Its colour is the colour of
/// the member it is written in, which `EffectGraph` decides after this pass,
/// and its body put into a bjoroutine would decide it here instead.
and private isKnownFunction (ctx: Ctx) (arg: TypedExpr) : bool =
    match arg.Node with
    | TLambda(_, body) ->
        not (callSuspends arg.Type)
        && not (hasYieldPoint body)
        && not (callsColourChosenDouble ctx.Env body)
    // Not a `defbjouble`: the colour around a call chooses its copy, so the
    // call the substitution makes would choose by a colour the reference did
    // not have.
    | TIdent(name, _) ->
        match topLevelFunction ctx name with
        | Some(_, original) ->
            isFunctionType arg.Type
            && not (Map.containsKey name ctx.Env.Registry.DoubleDefs)
            && not (Map.containsKey original ctx.Env.Registry.DoubleDefs)
        | None -> false
    | _ -> false

/// Inlines a call to a top-level function that is given a known function, if
/// the function's body is published (see `publishBodies`).
///
/// The splice is the one a trait method gets. A lambda argument is then
/// substituted where the body calls its parameter, and `betaReduce` makes the
/// call the lambda's body. So `(list-map (fun (x) (* x 2)) xs)` becomes the loop
/// of `list-map` with `(* elem 2)` in it, and no delegate is made or called.
///
/// Conservative, unlike a trait method's splice: the argument has to be a
/// lambda or a top-level function written at the call, the body has to call a
/// lambda parameter at most once, and the body has to be small. Otherwise the
/// call stays a call. A lambda called twice would only be bound to a local,
/// and the call through it would remain.
and private inlineFunctionCall
    (ctx: Ctx)
    (name: Name)
    (callee: TypedExpr)
    (args: TypedExpr list)
    (call: TypedExpr)
    : TypedExpr =
    let origin =
        if args |> List.exists (isKnownFunction ctx) then
            topLevelFunction ctx name
        else
            None

    let template =
        match origin with
        | Some(originModule, original) ->
            match Map.tryFind original ctx.Env.Registry.ConstrainedBodies with
            | Some tpl when tpl.OriginModule = originModule -> Some(functionKey originModule original, tpl)
            | _ -> None
        | None -> None

    // A spliced body calls a function by its qualified name, which is not a
    // key in `Bindings`; the name the function was written as is.
    let binding =
        match NameMap.tryFind name ctx.Env.Bindings, origin with
        | Some b, _ -> Some b
        | None, Some(_, original) -> NameMap.tryFind original ctx.Env.Bindings
        | None, None -> None

    let unconstrained =
        match binding with
        | Some { Scheme = Scheme(_, [], _) } -> true
        | _ -> false

    let tArgs =
        match callee.Node with
        | TIdent(_, tArgs) -> tArgs
        | _ -> []

    match template with
    | Some(key, tpl) when
        not (Set.contains key ctx.Active)
        && tpl.Params.Length = args.Length
        && tpl.Keywords.IsEmpty
        && unconstrained
        // The same rules as for a trait method: a suspending function, or one
        // given a suspending callback, keeps its call, which is what
        // `ColourCheck` and `EffectGraph` read.
        && not (callSuspends callee.Type)
        && not (wantsSuspendingCopy callee.Type)
        ->
        spliceTemplate ctx key $"'%s{Name.text name}'" tpl args [] call GivenFunction (functionTypes binding tArgs) (fun () -> call)
    | _ -> call

/// Inlines a plain call to a function written `#:inline`, here or in a
/// module it was imported from. None when the function was not, and the call
/// then goes the way of any other.
///
/// A bjoroutine is copied only where a yield point is allowed
/// (`Ctx.CanSuspend`): the call was a yield point there, so the copy may have
/// its own, and `ColourCheck`, which runs later, finds them where it would
/// have found the call. Nor when a function value is given to it: an ordinary
/// function given where a bjoroutine is expected is bridged where it is given
/// (see `passesFunction`).
///
/// Opting in is the author's call to make, because a copy changes more than
/// the code's size. A bjoroutine's call that suspends keeps a box for the
/// callee's state machine, and the copy has none; but it also changes where
/// the caller goes on. A called bjoroutine that finishes wakes its caller
/// through the scheduler's queue, and a copy wakes inline on whatever thread
/// resumed it: after a channel receive, the sender's. Measured on
/// bench/service, copying the call that waits for a shard's reply ran the
/// client's next request on the shard's thread, and cost 7 to 9% of the
/// throughput on all cores.
and private inlineOptedIn
    (ctx: Ctx)
    (name: Name)
    (callee: TypedExpr)
    (args: TypedExpr list)
    (kwArgs: (Name * TypedExpr) list)
    (call: TypedExpr)
    : TypedExpr option =
    let template =
        match topLevelFunction ctx name with
        // A copy `Monomorphise` made of a constrained function written
        // `#:inline`. It is this module's own, and its body is filed under its
        // name; the module it records is the one the body was written in.
        | _ when Set.contains name ctx.Env.Registry.InlineCopies ->
            match Map.tryFind name ctx.Env.Registry.ConstrainedBodies with
            | Some tpl -> Some(functionKey tpl.OriginModule name, name, tpl)
            | None -> None
        | Some(originModule, original) ->
            match Map.tryFind original ctx.Env.Registry.ConstrainedBodies with
            | Some tpl when tpl.Inline && tpl.OriginModule = originModule ->
                Some(functionKey originModule original, original, tpl)
            | _ -> None
        | None -> None

    match template with
    | None -> None
    | Some(key, original, tpl) ->
        let suspending = callSuspends callee.Type

        // A function constrained only over .NET interfaces is copied where
        // it is called at known types: the copy is checked again at them, and
        // what the constraints promise holds there.
        let unconstrained =
            match NameMap.tryFind name ctx.Env.Bindings with
            | Some { Scheme = Scheme(_, [], _) } -> true
            | Some _ -> onlyClrConstraints ctx.Env name && isGround (prune ctx.Env.Registry callee.Type)
            | None -> false

        if
            not (Set.contains key ctx.Active)
            && tpl.Params.Length = args.Length
            && kwArgs |> List.forall (fun (k, _) -> List.contains k tpl.Keywords)
            // A default of a bjoroutine's keyword parameter would have to be
            // bridged to its colour, as `CheckDecl` bridges it at home.
            && (tpl.Keywords.IsEmpty || not suspending)
            && unconstrained
            && not (wantsSuspendingCopy callee.Type)
            && not (Map.containsKey name ctx.Env.Registry.DoubleDefs)
            && not (Map.containsKey original ctx.Env.Registry.DoubleDefs)
            && (not suspending || (ctx.CanSuspend && not (args |> List.exists passesFunction)))
        then
            let tArgs =
                match callee.Node with
                | TIdent(_, tArgs) -> tArgs
                | _ -> []

            let types = functionTypes (NameMap.tryFind name ctx.Env.Bindings) tArgs
            Some(spliceTemplate ctx key $"'%s{Name.text name}'" tpl args kwArgs call (OptedIn suspending) types (fun () -> call))
        else
            Some call

and private spliceTemplate
    (ctx: Ctx)
    (key: string)
    (describe: string)
    (tpl: InlineTemplate)
    (args: TypedExpr list)
    (kwArgs: (Name * TypedExpr) list)
    (expr: TypedExpr)
    (kind: SpliceKind)
    (types: CallTypes)
    (fallback: unit -> TypedExpr)
    : TypedExpr =

    let budgetAtStart = ctx.Budget.Value

    let suspending =
        match kind with
        | OptedIn s -> s
        | _ -> false

    try
        // 1.-4. The body and the defaults the call leaves out, freshened,
        // checked again at the call's types, and qualified (see `copyAt`).
        let copy = copyAt ctx.Env key tpl args kwArgs expr types suspending
        let freshParams = copy.Params
        let freshOf (k: Name) = Map.find k copy.Keywords
        let qualified = copy.Body
        let qualifiedDefaults = copy.Defaults
        let typedBody = copy.Checked

        // The body's own mutable locals are new names. A call in it can give
        // one of them as an argument.
        let innerCtx =
            { ctx with
                Active = Set.add key ctx.Active
                InSplice = true
                Writable =
                    { ctx.Writable with
                        Variables = Set.union ctx.Writable.Variables (writtenIn qualified) } }

        let bindings =
            List.zip freshParams args @ (kwArgs |> List.map (fun (k, a) -> freshOf k, a))

        // A function splice costs the declaration's budget its body's size,
        // and its own nested splices take theirs from the same budget. If the
        // splice is given up, what it took is given back.
        //
        // An ordinary function written `#:inline` costs nothing: its author
        // asked for the copy at every call, as `AggressiveInlining` asks .NET.
        // The budget had left the later steps of a `scan` pattern as calls,
        // and `bench/scan` 50% slower than steps that .NET inlined. Its body
        // cannot name itself (see `publishBodies`), so the copies end. A
        // bjoroutine's copy changes where its caller goes on, and keeps its
        // cost.
        let budgetBefore = ctx.Budget.Value

        let cost =
            match kind with
            | TraitMethod
            | OptedIn false -> 0
            | GivenFunction
            | OptedIn true -> typedSize typedBody + (qualifiedDefaults |> List.sumBy (snd >> typedSize))

        let parts = qualified :: (qualifiedDefaults |> List.map snd)

        // Read before step 4: `DoubleDefs` knows a name as written, and the
        // qualification rewrites it. A yield point left in the body would be
        // moved into the caller, where `ColourCheck` would judge it at a
        // place it was not written. A bjoroutine's call was a yield point at
        // that place already, so its copy may keep its own.
        //
        // A bjoroutine whose body never suspends is only a warning. Its copy
        // would take a yield point away from the code around the call, whose
        // colour may be decided by that yield point: a body-local function
        // that reached a yield point only through the call would become
        // ordinary, and its callers would still await it. So a bjoroutine's
        // copy must have a yield point, and an ordinary function's none.
        let refused =
            match kind with
            | TraitMethod -> false
            | GivenFunction ->
                callsColourChosenDouble ctx.Env typedBody
                || hasYieldPoint typedBody
                || cost > budgetBefore
            | OptedIn s ->
                parts |> List.exists (callsColourChosenDouble ctx.Env)
                || hasYieldPoint typedBody <> s
                || qualifiedDefaults |> List.exists (snd >> hasYieldPoint)
                || cost > budgetBefore

        if refused then
            fallback ()
        else
            ctx.Budget.Value <- budgetBefore - cost

            // 5. Recurse, with this key held down for the current path only.
            let inlined = inlineExpr innerCtx qualified
            let inlinedDefaults = qualifiedDefaults |> List.map (fun (n, d) -> n, inlineExpr innerCtx d)

            // A function call is inlined only for the sake of its lambdas, so
            // if one of them would only be bound to a local, the call is kept.
            let lambdaKept =
                bindings
                |> List.exists (fun (name, arg) ->
                    match arg.Node with
                    | TLambda _ -> occurrences name inlined > 1
                    | _ -> false)

            if kind = GivenFunction && lambdaKept then
                ctx.Budget.Value <- budgetBefore
                fallback ()
            else
                // 6. Bind the arguments, then reduce whatever the substitution
                //    exposed.
                //    Nested splices in `inlined` added mutable locals that
                //    `innerCtx` does not know of.
                let writable =
                    { ctx.Writable with
                        Variables = Set.union innerCtx.Writable.Variables (writtenIn inlined) }

                // A default is evaluated after the arguments, in the order the
                // parameters were declared, as the callee evaluates it. One
                // that is trivial and reads no parameter is substituted with
                // the arguments; any other is bound around the body.
                let roots = copy.Roots

                let substituted (d: TypedExpr) =
                    isTrivial writable d && roots |> List.forall (fun r -> occurrences r d = 0)

                let trivialDefaults, boundDefaults =
                    inlinedDefaults |> List.partition (snd >> substituted)

                let withDefaults =
                    List.foldBack
                        (fun (n, (d: TypedExpr)) (acc: TypedExpr) ->
                            { Type = acc.Type
                              Range = d.Range
                              Node = TLet(n, false, noParams, d, acc) })
                        boundDefaults
                        inlined

                betaReduce writable (bindArguments writable describe (bindings @ trivialDefaults) withDefaults)
    with ex ->
        // A template that will not re-infer here is a compile error waiting to
        // happen in generated C#, and the fallback is always a correct answer.
        // Say so rather than failing the build over an optimization.
        warn
            $"could not inline %s{describe} at %s{Lexer.formatPos expr.Range}: %s{ex.Message}. Falling back to a call."

        ctx.Budget.Value <- budgetAtStart
        fallback ()

// ---------------------------------------------------------------------------
// Declarations
// ---------------------------------------------------------------------------

let rec private inlineDecl (ctx: Ctx) (decl: TDecl) : TDecl =
    match decl with
    | TModule(name, decls, r) -> TModule(name, decls |> List.map (inlineDecl ctx), r)

    | TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods, r) ->
        // A blanket impl's methods key off the sentinel exactly as a specific
        // impl's key off its `implKey`, and a tuple's off its arity.
        // Getting this wrong would not be a miscompile — the key would simply
        // never match, and every self-call in such a body would inline one
        // gratuitous copy of itself before falling back.
        let key = implKey targetType |> Option.defaultValue ""

        // A splice is checked again in a body, so under the pins the body was
        // checked under: those of the where clause.
        let ctx =
            match ChampMap.tryFind (RegistryKey.impl traitName key) ctx.Env.Registry.ImplTargets with
            | Some target -> { ctx with Env = withPinsOf target.Constraints ctx.Env }
            | None -> ctx

        // A method of an impl is its own recursive edge. Holding its key down
        // over its own body means a self-call becomes the landing pad, which
        // `LoopLowering` then recognizes and turns into a loop — rather than one
        // gratuitous copy of the body inside itself.
        let methodCtx (methodName: Name) =
            { ctx with Active = Set.add (inlineKey traitName methodName key) ctx.Active }

        let methods =
            methods
            |> List.map (function
                | TDefun(n, _, _, _, _, _, _, _, _) as m -> inlineDecl (methodCtx n) m
                | m -> inlineDecl ctx m)

        TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods, r)

    // A function holds its own key over its body, for the reason a method
    // does: a call to itself stays a call.
    | TDefun(name, _, args, kwArgs, rest, _, effect, body, _) ->
        let active =
            match Map.tryFind name ctx.ModuleOf with
            | Some(m, original) -> Set.add (functionKey m original) ctx.Active
            | None -> ctx.Active

        let shadowed =
            (args |> List.map fst)
            @ (kwArgs |> List.map (fun (n, _, _) -> n))
            @ (rest |> Option.map fst |> Option.toList)
            |> List.fold (fun acc n -> Set.add n acc) (localBinders body)

        // A splice is checked again in the body, so under the pins the body
        // was checked under.
        let env =
            match NameMap.tryFind name ctx.Env.Bindings with
            | Some { Scheme = Scheme(_, constraints, _) } -> withPinsOf constraints ctx.Env
            | None -> ctx.Env

        inlineInTwoPasses
            { ctx with
                Env = env
                Active = active
                Shadowed = shadowed
                CanSuspend = pruneEffect effect = EAsync }
            decl

    | _ ->
        let shadowed = TypeVisitor.foldDecl (fun acc e -> Set.union acc (localBinders e)) Set.empty decl
        inlineInTwoPasses { ctx with Shadowed = shadowed; CanSuspend = false } decl

/// Inlines in one declaration, in two passes over it with one budget.
///
/// Function splices grow the declaration, and there is a limit to how much a
/// method should grow: past some size the JIT optimizes it less, and a copy at
/// a call that runs once gains nothing. So the declaration may grow by
/// `GrowthFactor` times its size, at least `GrowthFloor` nodes. The calls in
/// loops are inlined first, as they run the most, and the other calls take
/// what is left in the second pass. Trait splices are made in the first pass
/// and do not count, nor do copies of an ordinary function written `#:inline`.
and private inlineInTwoPasses (ctx: Ctx) (decl: TDecl) : TDecl =
    let size = TypeVisitor.foldDecl (fun n e -> n + 1 - TypeVisitor.guardNodesAt e) 0 decl
    let budget = ref (max GrowthFloor (GrowthFactor * size))
    let ctx = { ctx with Budget = budget }
    let first = TypeVisitor.mapDecl (inlineExpr { ctx with SecondPass = false }) decl
    TypeVisitor.mapDecl (inlineExpr { ctx with SecondPass = true }) first

/// The copies of `#:inline` functions (see `InlineCopies`) that nothing names
/// any longer, taken out. Each of their calls was given the copy's body, so
/// the copy would be emitted and never called. A copy that a kept copy names
/// is kept.
let private dropUnusedInlineCopies (copies: Set<Name>) (decls: TDecl list) : TDecl list =
    if copies.IsEmpty then
        decls
    else

    let rec flatten (ds: TDecl list) =
        ds
        |> List.collect (function
            | TModule(_, inner, _) -> flatten inner
            | d -> [ d ])

    let namesIn (d: TDecl) =
        TypeVisitor.foldDecl
            (fun acc (e: TypedExpr) ->
                match e.Node with
                | TIdent(n, _) -> Set.add n acc
                | _ -> acc)
            Set.empty
            d

    let copyOf (d: TDecl) =
        match d with
        | TDefun(name, _, _, _, _, _, _, _, _) when Set.contains name copies -> Some name
        | _ -> None

    let all = flatten decls

    let copyRefs =
        all |> List.choose (fun d -> copyOf d |> Option.map (fun n -> n, namesIn d)) |> Map.ofList

    let others =
        all |> List.filter (copyOf >> Option.isNone) |> List.fold (fun acc d -> Set.union acc (namesIn d)) Set.empty

    let rec grow (used: Set<Name>) =
        let next =
            copyRefs
            |> Map.fold (fun acc n refs -> if Set.contains n used then Set.union acc refs else acc) used

        if next = used then used else grow next

    let used = grow others

    let rec drop (ds: TDecl list) =
        ds
        |> List.choose (fun d ->
            match d with
            | TModule(n, inner, r) -> Some(TModule(n, drop inner, r))
            | _ ->
                match copyOf d with
                | Some n when not (Set.contains n used) -> None
                | _ -> Some d)

    drop decls

/// Inlines every statically resolvable trait call in the program, every call
/// of a published function that is given a known function, and every plain
/// call of a function written `#:inline` that may take a copy.
/// Inlines the trait calls and function calls of `decls`. With `optimize`
/// false, splices only what the language requires (see `Ctx.MandatoryOnly`).
let run (optimize: bool) (env: Env) (moduleOf: Map<Name, string * Name>) (decls: TDecl list) : TDecl list =
    let qualified =
        moduleOf
        |> Map.toSeq
        |> Seq.map (fun (_, (m, original)) -> Name.ofString(Naming.qualifiedBinding m (Name.text original)), (m, original))
        |> Map.ofSeq

    // A module's `def/mutable` is named in three ways: as its module wrote it,
    // as an import made it visible, and qualified in a spliced body. An
    // imported one from a compiled library has no declaration here, but its
    // binding says that it is mutable.
    let mutableOrigins =
        let declared =
            decls
            |> collectDecls (function
                | TModule(m, inner, _) ->
                    inner
                    |> List.choose (function
                        | TDefMutable(n, _, _, _) -> Some(Name.text m, n)
                        | _ -> None)
                | _ -> [])

        let imported =
            moduleOf
            |> Map.toList
            |> List.choose (fun (visible, origin) ->
                match NameMap.tryFind visible env.Bindings with
                | Some { IsMutable = true } -> Some origin
                | _ -> None)

        Set.ofList (declared @ imported)

    let mutableNames (names: Map<Name, string * Name>) =
        names
        |> Map.toSeq
        |> Seq.choose (fun (n, origin) -> if Set.contains origin mutableOrigins then Some n else None)
        |> Set.ofSeq

    let writable =
        { Variables =
            Set.unionMany
                [ decls |> List.fold (TypeVisitor.foldDecl writtenHere) Set.empty
                  mutableNames moduleOf
                  mutableNames qualified
                  mutableOrigins |> Set.map (fun (m, n) -> Name.ofString(Naming.qualifiedBinding m (Name.text n))) ]
          Fields = env.Registry.MutableRecordFields |> Map.values |> Seq.concat |> Set.ofSeq }

    let ctx =
        { Env = env
          Active = Set.empty
          ModuleOf = moduleOf
          Qualified = qualified
          Shadowed = Set.empty
          InGuard = false
          InLoop = false
          InSplice = false
          SecondPass = false
          Writable = writable
          Budget = ref 0
          CanSuspend = false
          MandatoryOnly = not optimize }

    decls |> List.map (inlineDecl ctx) |> dropUnusedInlineCopies env.Registry.InlineCopies
