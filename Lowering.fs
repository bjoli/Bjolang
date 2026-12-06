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

module Bjolang.Lowering

open Bjolang.TypedAST
open Bjolang.Unification

/// Resolves trait dispatch after type inference has run.
///
/// Concrete receivers are devirtualized into direct static calls; generic
/// receivers are dispatched through explicit dictionary parameters that are
/// injected into the enclosing function's signature.
///
/// `TMatch` nodes are passed through untouched - pattern matching is emitted
/// directly as C# patterns by the code generator.
/// A name an inlined body was qualified with — `core_Module::helper` — pointing
/// at the module that actually defines it.
///
/// `Lowering` looks a callee up in `env.Bindings` to decide whether it has to
/// forward dictionaries to it, and a qualified name is not a key there. Left
/// alone, an inlined body that calls a constrained generic function would
/// silently lose its dictionary arguments.
let unqualify (name: Name) : Name =
    let text = Name.text name

    match text.LastIndexOf "::" with
    | -1 -> name
    | i when text.Substring(0, i).EndsWith "_Module" -> Name.ofString(text.Substring(i + 2))
    | _ -> name

/// The binding a callee's name stands for: the name itself first, which is
/// where an import this module hid is bound (see `Pipeline.applyDefRenaming`),
/// and then the name with its qualifier taken off.
let private bindingOf (env: Env) (name: Name) : Binding option =
    match NameMap.tryFind name env.Bindings with
    | Some b -> Some b
    | None -> NameMap.tryFind (unqualify name) env.Bindings

/// The type of a dictionary for `traitName` at `implType`.
///
/// A trait is emitted as an interface parameterized by its implementor *and*
/// every associated type — `Foldable<T_col, T_item>` — so a dictionary has to
/// name them all. For a concrete implementor `prune` resolves each projection
/// through the registry; for a type variable it leaves a `TAssoc` standing,
/// which the code generator spells as a synthesized type parameter.
let dictionaryType (env: Env) (traitName: Name) (implType: HMType) : HMType =
    let assocArgs =
        match Map.tryFind traitName env.Registry.Traits with
        | Some info ->
            info.AssociatedTypes
            |> List.map (fun assocName -> prune env.Registry (TAssoc(traitName, assocName, implType)))
        | None -> []

    TCon(traitName, implType :: assocArgs)

/// The type of the dictionary a function's constraint `c` takes, where the
/// constraint may pin associated types: a pinned one is the pinned type, as
/// `(where (Iterable %s #:elem (Tuple %k %v)))` makes the dictionary an
/// `Iterable<T_s, (T_k, T_v), T_s_cursor>`.
let pinnedDictionaryType (env: Env) (c: TraitConstraint) : HMType =
    match dictionaryType env c.TraitName c.TargetType with
    | TCon(traitName, implType :: assocArgs) when not c.Pins.IsEmpty ->
        let assocNames =
            match Map.tryFind traitName env.Registry.Traits with
            | Some info -> info.AssociatedTypes
            | None -> []

        let pinnedArgs =
            List.zip assocNames assocArgs
            |> List.map (fun (a, t) ->
                match List.tryFind (fun (p, _) -> p = a) c.Pins with
                | Some(_, pinT) -> pinT
                | None -> t)

        TCon(traitName, implType :: pinnedArgs)
    | t -> t

/// The .NET interface `traitName` stands for, if it stands for one.
let clrConstraintOf (env: Env) (traitName: Name) : ClrConstraintInfo option =
    match Map.tryFind traitName env.Registry.Traits with
    | Some info -> info.ClrConstraint
    | None -> None

/// Checks the constraints over .NET interfaces of the implementation of
/// `traitName` that `implType` selects, at the types it is used at.
///
/// Such a constraint has no dictionary, so nothing else looks at it before the
/// class's C# `where` clause would refuse the type in generated code. A type
/// variable passes here; the enclosing function carries the constraint, which
/// `leafConstraints` gave it.
let checkImplClrConstraints
    (env: Env)
    (traitName: Name)
    (implType: HMType)
    (range: Lexer.Range)
    (describe: string)
    : unit =
    match implFor env.Registry traitName (prune env.Registry implType) with
    | Some(target, subst) ->
        for c in clrConstraints env.Registry target do
            match clrConstraintOf env c.TraitName with
            | Some clr ->
                Traits.checkClrConstraint
                    env
                    clr
                    c.TraitName
                    (substTypeVars subst c.TargetType)
                    range
                    $"by the implementation of '%s{Name.text traitName}' for '%s{DotNetInterop.showType (prune env.Registry implType)}', %s{describe}"
            | None -> ()
    | None -> ()

/// Does this implementation stand on a `(where ...)`, or on another type's?
///
/// The one question every dispatch site has to ask before naming a class: a
/// conditional impl is emitted without an `Instance`, so the landing pad that
/// routes through one does not exist for it. A `#:via` one has no class at
/// all; its dictionary is the via type's, which `buildEvidence` builds.
let isConditional (env: Env) (traitName: Name) (implKey: string) =
    match ChampMap.tryFind (RegistryKey.impl traitName implKey) env.Registry.ImplTargets with
    | Some target -> target.Via.IsSome || not (dictionaryConstraints env.Registry target).IsEmpty
    | None -> false

/// What the code being lowered has to prove things with.
///
/// `Dicts` is what arrived by name: a constrained function's parameters, or a
/// conditional impl's fields. `Self` is the enclosing implementation, if there
/// is one — the dictionary for its own trait at its own target is the object
/// the method is already running on, so a self-call must not build a second
/// one per step.
/// `Within` is diagnostic only: which implementation a body belongs to, for the
/// failures that surface here rather than during inference. It is separate from
/// `Self`, which is only set when there is a dictionary to reuse.
/// `SelfCall` is the function being lowered together with the dictionary
/// parameters it was given, in order — for a *direct* recursive call.
///
/// Such a call passes no dictionary by the ordinary route: inside its own body a
/// function is bound monomorphically, for recursion, so `instantiate` records no
/// type arguments and the substitution below has nothing to choose evidence by.
/// The emitted call was then missing its first argument, which C# reported as
/// `CS7036` about generated code.
///
/// That same monomorphic binding is what makes forwarding correct. The call is
/// at exactly the enclosing function's own type variables, so the dictionaries
/// it was handed are precisely the right evidence, already in the right order.
///
/// Direct recursion only. Two constrained functions calling each other are each
/// other's callee rather than their own, and still take the ordinary route.
type Scope =
    { Dicts: Map<Name, Name>
      Self: (Name * HMType) option
      SelfCall: (Name * (Name * HMType) list) option
      Within: string option }

    static member Empty =
        { Dicts = Map.empty
          Self = None
          SelfCall = None
          Within = None }

/// The name a conditional impl reads its own dictionary under. Emitted by
/// `Codegen` as a property returning `this`, so it costs no storage and the
/// call through it is a call on a sealed type of exactly known identity.
let selfDictName (traitName: Name) = dictParamName traitName (Name.ofString "self")

/// The dictionary that proves `traitName` at `implType`, as an expression.
///
/// Four shapes, and the recursion is what conditional impls buy:
///
///     Written int           Written_System_Int32::Instance
///     Written (List int)    Written_List<int>::Make(Written_System_Int32::Instance)
///     Written 'a            _dict_Written_a, from the enclosing scope
///     the enclosing impl    _dict_Written_self, which is `this`
///
/// `scope` is what the enclosing function or impl class has to offer, so a
/// variable bottoms out there. It terminates on everything else because a
/// conditional impl constrains only its own target variables, and those stand
/// for proper subterms of the type being proved.
let rec buildEvidence
    (env: Env)
    (scope: Scope)
    (traitName: Name)
    (implType: HMType)
    (range: Lexer.Range)
    (describe: string)
    : TypedExpr =

    let resolved = prune env.Registry implType
    let dictType = dictionaryType env traitName resolved

    let within =
        match scope.Within with
        | Some w -> $"\n  in %s{w}"
        | None -> ""

    let isSelf =
        match scope.Self with
        | Some(selfTrait, selfTarget) -> selfTrait = traitName && prune env.Registry selfTarget = resolved
        | None -> false

    match resolved with
    | _ when isSelf ->
        { Type = dictType
          Range = range
          Node = TIdent(selfDictName traitName, []) }

    | TVar varName ->
        let name = dictParamName traitName varName

        if not (Map.containsKey name scope.Dicts) then
            failwithf $"Missing dictionary '%s{Name.text name}' %s{describe} at %s{Lexer.formatPos range}"

        { Type = dictType
          Range = range
          Node = TIdent(name, []) }

    // A number type with a unit has its carrier's implementations, and is
    // its carrier at run time.
    | TNum(carrier, _) -> buildEvidence env scope traitName carrier range describe

    // A tuple dispatches under its synthetic arity key, and a function type
    // under `Procedure`; each is otherwise an ordinary head applied to its
    // arguments.
    | TCon _
    | TTuple _
    | TFun _ ->
        let typeName, tconArgs = (implHeadOf resolved).Value

        // The same two levels resolution uses — exact head, then the trait's
        // blanket. This is the site that makes the §0.2 guarantee concrete: a
        // value routed through a constrained generic function gets the impl
        // chosen *here*, at the concrete instantiation, so it is the specific
        // one whenever there is one.
        let hasSpecific = hasImplAtHead env.Registry traitName typeName

        let classTyArgs =
            if hasSpecific then
                tconArgs
            else
                // The blanket's one class type parameter is the implementor
                // itself, not the head's arguments.
                [ resolved ]

        let selected =
            match implFor env.Registry traitName resolved with
            | Some found -> found
            | None when hasSpecific ->
                let written =
                    implsAtHead env.Registry traitName typeName
                    |> List.map (fun target -> "'" + DotNetInterop.showType (implTargetType typeName target.FixedPrefix) + "'")
                    |> String.concat " and "

                failwithf
                    $"Type Error at %s{Lexer.formatPos range}: no implementation of trait '%s{Name.text traitName}' for '%s{DotNetInterop.showType resolved}', needed %s{describe}. The implementations for '%s{Naming.showTypeName (Name.text typeName)}' are written for %s{written} only."
            | None when Name.text typeName = ProcedureCtor ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos range}: no implementation of trait '%s{Naming.showTraitName (Name.text traitName)}' for '%s{DotNetInterop.showType resolved}', needed %s{describe}. A function type has the implementations written for Procedure and no others: a blanket implementation does not reach it.%s{within}"
            | None ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos range}: no implementation of trait '%s{Name.text traitName}' for '%s{DotNetInterop.showType resolved}', needed %s{describe}."

        match selected with
        // `#:via`: the via type's dictionary, which is the same value at run
        // time as this type's would be.
        | { Via = Some via }, subst -> buildEvidence env scope traitName (substTypeVars subst via) range describe
        | _ ->

        let constraints =
            let target, subst = selected
            checkImplClrConstraints env traitName resolved range describe
            dictionaryConstraints env.Registry target
            |> List.map (fun c -> c.TraitName, substTypeVars subst c.TargetType)

        // An impl whose target is not all distinct variables — `(Array byte)`,
        // `(Pair %a %a)` — is a class over the variables it does have, as
        // `Codegen` declares it: `ToSql_Array_System_Byte_…`, with none.
        let classTyArgs =
            let target, subst = selected
            // In the order `Codegen.collectTypeVars` gives the class's.
            let rec varsOf (t: HMType) =
                match t with
                | TVar v -> [ v ]
                | TCon(_, args) | TTuple args -> args |> List.collect varsOf
                | TFun(args, ret, _) -> (args |> List.collect varsOf) @ varsOf ret
                | TNum(carrier, _) -> varsOf carrier
                | _ -> []

            let vars = target.FixedPrefix |> List.collect varsOf |> List.distinct

            let allDistinctVars =
                target.FixedPrefix |> List.forall (function TVar _ -> true | _ -> false)
                && vars.Length = target.FixedPrefix.Length

            if not hasSpecific || allDistinctVars then
                classTyArgs
            else
                vars |> List.map (fun v -> Map.tryFind v subst |> Option.defaultValue (TVar v))

        let implKey = (fst selected).Key

        if constraints.IsEmpty then
            { Type = dictType
              Range = range
              Node = TIdent(implSingletonName traitName implKey, classTyArgs) }
        else
            // A conditional impl has no singleton — it does not exist until the
            // dictionaries it stands on do — so the evidence is built by its
            // factory out of the evidence for its where clause.
            let subEvidence =
                constraints
                |> List.map (fun (cTrait, cType) -> buildEvidence env scope cTrait cType range describe)

            let calleeType =
                tfun (subEvidence |> List.map (fun e -> e.Type)) dictType

            // The class also takes the associated types of the dictionaries it
            // holds (see `implAssocTypeArgs`): each the projection at the type
            // this use gives the impl's variable. At a concrete type `prune`
            // reduces it; at a variable of a constrained function it stays a
            // projection, which is that function's own type parameter.
            let assocTyArgs =
                let target, subst = selected

                implAssocTypeArgs env.Registry target
                |> List.map (fun (cTrait, v, a) -> prune env.Registry (TAssoc(cTrait, a, substTypeVars subst (TVar v))))

            let callee =
                { Type = calleeType
                  Range = range
                  Node = TIdent(implFactoryName traitName implKey, classTyArgs @ assocTyArgs) }
                : TypedExpr

            { Type = dictType
              Range = range
              Node = TApply(callee, subEvidence, []) }

    // A type nothing ever pinned, such as the error type of an `(Ok x)` or the
    // element type of `(list)`. It is emitted as `object`, and no value of it
    // can exist: it could only come from an empty container, a case that
    // carries none, or a call that never returns. So which implementation
    // answers is never observed, and the blanket, where the trait has one,
    // is the one that can be named at `object`.
    | TMeta _ when Map.containsKey traitName env.Registry.BlanketImpls ->
        let blanket = env.Registry.BlanketImpls[traitName]

        if blanket.Constraints.IsEmpty then
            { Type = dictType
              Range = range
              Node = TIdent(implSingletonName traitName blanket.Key, [ resolved ]) }
        else
            // A blanket that stands on its trait's superclasses is built from
            // their evidence at the same type, which are blankets too or
            // nothing could be named at `object`.
            let subEvidence =
                blanket.Constraints
                |> List.map (fun c -> buildEvidence env scope c.TraitName resolved range describe)

            let callee =
                { Type = tfun (subEvidence |> List.map (fun e -> e.Type)) dictType
                  Range = range
                  Node = TIdent(implFactoryName traitName blanket.Key, [ resolved ]) }
                : TypedExpr

            { Type = dictType
              Range = range
              Node = TApply(callee, subEvidence, []) }

    // A type with no head, such as a projection nothing reduced. There is
    // nothing to key an implementation by, so not even a blanket is reachable.
    | other ->
        match Unification.loopWithoutExitFor other with
        | Some(loopName, loopRange) ->
            failwithf
                $"Type Error at %s{Lexer.formatPos range}: the loop '%s{Name.text loopName}' at %s{Lexer.formatPos loopRange} never returns, because each of its branches calls it again. Nothing gives its result a type, so there is no implementation of trait '%s{Name.text traitName}' to find for it, needed %s{describe}. Give the loop a branch that returns a value.%s{within}"
        | None ->
            failwithf
                $"Type Error at %s{Lexer.formatPos range}: no implementation of trait '%s{Name.text traitName}' for '%s{DotNetInterop.showType other}', needed %s{describe}. That type has no head constructor, so it cannot have one — and a blanket implementation is only reached through a head.%s{within}"

/// Whether naming `name` here means naming a C# method that takes dictionary
/// parameters — which is what makes such a method not the delegate its Bjolang
/// type says it is.
///
/// A CLR constraint contributes none: it is a `where` clause on the method
/// rather than a parameter, so a function constrained only by one already has
/// the arity it appears to have.
let private takesDictionaries (env: Env) (scope: Scope) (name: Name) (tArgs: HMType list) : bool =
    match scope.SelfCall with
    // Inside its own body a function is bound monomorphically, so there are no
    // type arguments to go by and the dictionaries it was handed are the answer.
    | Some(selfName, dicts) when selfName = name -> not dicts.IsEmpty
    | _ ->
        not tArgs.IsEmpty
        && (match bindingOf env name with
            | Some binding ->
                let (Scheme(_, constraints, _)) = binding.Scheme
                constraints |> List.exists (fun c -> (clrConstraintOf env c.TraitName).IsNone)
            | None -> false)

module DictionaryLowering =

    let rec lowerExpr (env: Env) (scope: Scope) (expr: TypedExpr) : TypedExpr =
        let recurse e = lowerExpr env scope e

        match expr.Node with
        // A trait call the inliner did not splice. The node says which trait it
        // belongs to and, if the solver got there, which implementation — so
        // nothing here is derived from the method name.
        | TTraitCall(tref, args, kwArgs) ->
            let loweredArgs = args |> List.map recurse
            let loweredKwArgs = kwArgs |> List.map (fun (n, e) -> n, recurse e)

            match clrConstraintOf env tref.Trait with
            // A method of a trait that stands for a .NET interface. There is no
            // implementation to dispatch to and no dictionary to dispatch
            // through: the member is named on the implementor, whether that is
            // a type or a type parameter.
            | Some clr ->
                let hole =
                    match tref.Holes with
                    | h :: _ -> prune env.Registry h
                    | [] ->
                        failwithf
                            $"Trait method '%s{Name.text tref.Method}' has no implementor to dispatch on at %s{Lexer.formatPos expr.Range}"

                Traits.checkClrConstraint env clr tref.Trait hole expr.Range $"to call '%s{Name.text tref.Method}'"

                if not (Map.containsKey tref.Method clr.Members) then
                    failwithf
                        $"Internal error: '%s{Name.text tref.Method}' is a method of '%s{Name.text tref.Trait}' with no #:clr-member at %s{Lexer.formatPos expr.Range}"

                // Static or instance is not decided here. Both go through the
                // trait's generated helper, which is what makes every member
                // reachable at every implementor — see `TClrMemberCall`.
                { expr with Node = TClrMemberCall(Name.text tref.Trait, Name.text tref.Method, hole, loweredArgs) }

            | None ->

            // A member-level `(where ...)`: one dictionary argument per
            // constraint, ahead of the ordinary arguments on every route —
            // the interface slot, the landing pad and the generic dispatch
            // all declare the same leading parameter.
            let memberDictArgs =
                tref.MemberConstraints
                |> List.map (fun c ->
                    buildEvidence
                        env
                        scope
                        c.TraitName
                        (prune env.Registry c.TargetType)
                        expr.Range
                        $"for the where clause of '%s{Name.text tref.Method}'")

            let loweredArgs = memberDictArgs @ loweredArgs

            let node =
                match tref.Resolved with
                | Some(implKey, tyArgs) when isConditional env tref.Trait implKey ->
                    // A conditional impl, whose class has no `Instance` for a
                    // landing pad to route through. The dictionary is built for
                    // this one concrete type and dispatched on directly: still
                    // static, since the type is exact and the class is sealed.
                    let hole =
                        match tref.Holes with
                        | h :: _ -> prune env.Registry h
                        | [] ->
                            failwithf
                                $"Trait method '%s{Name.text tref.Method}' has no implementor to dispatch on at %s{Lexer.formatPos expr.Range}"

                    let dict =
                        buildEvidence
                            env
                            scope
                            tref.Trait
                            hole
                            expr.Range
                            $"to call '%s{Name.text tref.Method}'"

                    TInterfaceCall(dict.Type, tref.Method, tref.MethodType, dict, loweredArgs)

                | Some(implKey, tyArgs) ->
                    match tref.Holes with
                    | h :: _ -> checkImplClrConstraints env tref.Trait h expr.Range $"to call '%s{Name.text tref.Method}'"
                    | [] -> ()

                    // Static dispatch: the landing pad, named directly.
                    let kind =
                        match Map.tryFind tref.Trait env.Registry.Traits with
                        | Some info -> info.Kind
                        | None -> InterfaceTrait

                    // The method's own arrow, as instantiation left it. The pad
                    // names the impl's method, which was emitted at the trait's
                    // colour, so an `->` here would leave the call unawaited
                    // against an `async` member — and the parameters carry the
                    // cell a `-?->` was instantiated to, which is what
                    // `EffectGraph` reads to choose between this pad and the
                    // twin's.
                    let calleeType =
                        match tref.MethodType with
                        | TFun(paramTypes, _, eff) -> TFun(paramTypes, expr.Type, eff)
                        | other -> other

                    let callee =
                        { Type = calleeType
                          Range = expr.Range
                          Node = TIdent(landingPadName kind tref.Trait implKey tref.Method, tyArgs) }
                        : TypedExpr

                    TApply(callee, loweredArgs, loweredKwArgs)

                | None ->
                    // Generic dispatch, through the dictionary the enclosing
                    // function was given. Only an interface trait ever gets
                    // here: an unresolved inline-trait call was rejected during
                    // inference, because there is no dictionary to pass.
                    let hole =
                        match tref.Holes with
                        | h :: _ -> prune env.Registry h
                        | [] ->
                            failwithf
                                $"Trait method '%s{Name.text tref.Method}' has no implementor to dispatch on at %s{Lexer.formatPos expr.Range}"

                    let dictIdent =
                        buildEvidence env scope tref.Trait hole expr.Range "for trait dispatch"

                    TInterfaceCall(dictIdent.Type, tref.Method, tref.MethodType, dictIdent, loweredArgs)

            { expr with Node = node }

        // `(dyn ->str 42)`: lower to the box factory call, passing dictionary
        // evidence first and value second.
        //
        // Uses the same call shape as a conditional impl's `Make`, so `Codegen`
        // needs no special expression node (`::` handles injecting class type
        // arguments). `buildEvidence` provides the correct dictionary in every
        // context (singleton `Instance`, nested `Make` calls, `_dict_` parameter,
        // or `this` inside an impl).
        | TDynPack(traitName, hole, value) ->
            let implType = prune env.Registry hole

            let assocTypes =
                match prune env.Registry expr.Type with
                | TCon(_, args) -> args
                | _ -> []

            // The trait's dictionary, then one for each superclass the box
            // implements as well (`dynSuperclasses`), in that order.
            let dicts =
                let superclasses =
                    match Map.tryFind traitName env.Registry.Traits with
                    | Some info -> dynSuperclasses env.Registry info
                    | None -> []

                (traitName :: superclasses)
                |> List.map (fun t -> buildEvidence env scope t implType expr.Range "to pack it as a dyn")

            let lowered = recurse value

            let callee =
                { Type = tfun ((dicts |> List.map (fun d -> d.Type)) @ [ lowered.Type ]) expr.Type
                  Range = expr.Range
                  Node = TIdent(Name.ofString(Naming.dynBoxFactoryName (Name.text traitName)), implType :: assocTypes) }
                : TypedExpr

            { expr with Node = TApply(callee, dicts @ [ lowered ], []) }

        | TApply(target, args, kwArgs) ->
            // The callee may carry trait constraints that require us to pass
            // dictionaries explicitly.
            let node =
                    // A callee that is a name is lowered as itself. The
                    // eta-expansion below is for a mention that is *not* a
                    // call, and recursing into the target would fire it here
                    // and apply every constrained call to a fresh lambda.
                    let lowerTarget (t: TypedExpr) =
                        match t.Node with
                        | TIdent _ -> t
                        | _ -> recurse t

                    let standardCall () =
                        TApply(
                            lowerTarget target,
                            args |> List.map recurse,
                            kwArgs |> List.map (fun (n, e) -> n, recurse e)
                        )

                    match target.Node with
                    // A direct recursive call, forwarding what this function was
                    // given. See `Scope.SelfCall` for why that is the right
                    // evidence and not merely a convenient one.
                    //
                    // The name is compared as written rather than unqualified: a
                    // self-call is emitted bare, and an inlined body from another
                    // module carries a `Mod_Module::` prefix that unqualifies to
                    // the same bare name while meaning someone else's function.
                    | TIdent(calleeName, _) when
                        (match scope.SelfCall with
                         | Some(selfName, _) -> calleeName = selfName
                         | None -> false)
                        ->
                        let _, selfDicts = scope.SelfCall.Value

                        let dictArgs =
                            selfDicts
                            |> List.map (fun (dictName, dictType) ->
                                { Type = dictType
                                  Range = expr.Range
                                  Node = TIdent(dictName, []) }
                                : TypedExpr)

                        TApply(
                            lowerTarget target,
                            dictArgs @ (args |> List.map recurse),
                            kwArgs |> List.map (fun (n, e) -> n, recurse e)
                        )

                    | TIdent(calleeName, tArgs) ->
                        match bindingOf env calleeName with
                        | Some binding ->
                            let (Scheme(_, constraints, _)) = binding.Scheme
                            let schemeVars = schemeTypeVars binding.Scheme

                            if not constraints.IsEmpty && not tArgs.IsEmpty then
                                // Build a substitution from scheme vars to instantiated types
                                let varSubst =
                                    List.zip schemeVars (tArgs |> List.map (prune env.Registry))
                                    |> Map.ofList

                                // Build dictionary arguments for each constraint
                                //
                                // A CLR constraint contributes none: it is a
                                // `where` clause on the callee rather than a
                                // parameter, so there is nothing to pass. It is
                                // still *checked* here, because this is where
                                // the implementor is finally concrete.
                                let dictArgs =
                                    constraints
                                    |> List.choose (fun c ->
                                        let resolvedType =
                                            match c.TargetType with
                                            | TVar varName ->
                                                match Map.tryFind varName varSubst with
                                                | Some t -> prune env.Registry t
                                                | None -> c.TargetType
                                            | _ -> prune env.Registry c.TargetType

                                        match clrConstraintOf env c.TraitName with
                                        | Some clr ->
                                            Traits.checkClrConstraint
                                                env
                                                clr
                                                c.TraitName
                                                resolvedType
                                                expr.Range
                                                $"to call '%s{Name.text calleeName}'"

                                            None
                                        | None ->
                                            Some(
                                                buildEvidence
                                                    env
                                                    scope
                                                    c.TraitName
                                                    resolvedType
                                                    expr.Range
                                                    $"to call '%s{Name.text calleeName}'"
                                            ))

                                TApply(
                                    lowerTarget target,
                                    dictArgs @ (args |> List.map recurse),
                                    kwArgs |> List.map (fun (n, e) -> n, recurse e)
                                )
                            else
                                standardCall ()
                        | None -> standardCall ()
                    | _ -> standardCall ()

            { expr with Node = node }

        // A constrained function named without being called.
        //
        // Its dictionaries are leading parameters, so the C# method has an arity
        // its Bjolang type does not mention: `(-> %a %a %a)` reaches C# taking
        // three arguments where a fold wants a two-argument delegate. Left
        // alone that is a CS0123 about a method the programmer did write and a
        // parameter they never saw.
        //
        // Eta-expanding puts the mention back into call position, which the case
        // above already knows how to supply evidence for — so the lambda is
        // built and then lowered, rather than lowered and then patched.
        | TIdent(name, tArgs) when takesDictionaries env scope name tArgs ->
            match prune env.Registry expr.Type with
            | TFun(paramTypes, retType, _) ->
                let argNames = paramTypes |> List.map (fun _ -> Gensym.fresh "__eta")

                let argExprs: TypedExpr list =
                    List.map2
                        (fun n t ->
                            { Type = t
                              Range = expr.Range
                              Node = TIdent(n, []) })
                        argNames
                        paramTypes

                let call: TypedExpr =
                    { Type = retType
                      Range = expr.Range
                      Node = TApply(expr, argExprs, []) }

                { expr with Node = TLambda(argNames, lowerExpr env scope call) }

            // A constrained binding that is not a function has no parameter list
            // to hang a dictionary on, so there is nothing to expand into.
            | _ -> expr

        // Everything else recurses structurally.
        | _ -> TypeVisitor.mapChildren recurse expr

    let rec lowerDecl (env: Env) (decl: TDecl) : TDecl =
        match decl with
        | TDef(name, value, t, r) -> TDef(name, lowerExpr env Scope.Empty value, t, r)

        | TDefTuple(names, value, t, r) -> TDefTuple(names, lowerExpr env Scope.Empty value, t, r)

        | TDefPattern(pattern, value, binders, r) ->
            TDefPattern(pattern, lowerExpr env Scope.Empty value, binders, r)

        | TDefMutable(name, value, t, r) -> TDefMutable(name, lowerExpr env Scope.Empty value, t, r)

        | TDefun(name, tyArgs, args, kwArgs, restArg, retType, effect, body, r) ->
            // An inline trait's methods are never bound as values — there is no
            // scheme they could be bound under — so an impl of one has nothing
            // to look up here. It also has nothing to look up *for*: an inline
            // trait carries no dictionaries.
            let constraints =
                match NameMap.tryFind name env.Bindings with
                | Some binding ->
                    let (Scheme(_, cs, _)) = binding.Scheme
                    cs
                | None -> []

            // The body was checked with the pins of its where clause in force,
            // and the evidence built here for it is read with them too.
            let env = withPinsOf constraints env

            match Scheme([], constraints, retType) with
            | Scheme(_, constraints, _) ->
                // Inject dictionary parameters into generic functions at the
                // declaration level. A CLR constraint gets none: `Codegen`
                // emits it as a `where` clause on the type parameter, which
                // costs no argument at any call site.
                let dictParams =
                    constraints
                    |> List.choose (fun c ->
                        if (clrConstraintOf env c.TraitName).IsSome then
                            None
                        else

                        let typeVarName =
                            match prune env.Registry c.TargetType with
                            | TVar n -> n
                            | _ -> Name.ofString "unknown"

                        let paramName = Name.ofString $"_dict_%s{Name.text c.TraitName}_%s{Name.text typeVarName}"
                        Some(paramName, pinnedDictionaryType env c))

                // Each associated type of a constrained trait becomes a type
                // parameter of the function itself. The caller never writes it:
                // C# infers it from the dictionary argument, whose impl class
                // fixes the association (`Foldable_Vec<int>` is a
                // `Foldable<Vec<int>, int>`).
                let assocTyArgs =
                    constraints
                    |> List.collect (fun c ->
                        match prune env.Registry c.TargetType, Map.tryFind c.TraitName env.Registry.Traits with
                        | TVar typeVarName, Some info ->
                            info.AssociatedTypes
                            |> List.filter (fun a -> not (List.exists (fun (p, _) -> p = a) c.Pins))
                            |> List.map (fun a -> assocTypeVar typeVarName a)
                        | _ -> [])

                // A function's dictionaries all arrive as parameters: there is
                // no enclosing implementation for a call to be a self-call of.
                // `SelfCall` is the other thing they are for — a recursive call
                // forwards them rather than choosing evidence it cannot see.
                let scope =
                    { Scope.Empty with
                        Dicts =
                            dictParams
                            |> List.fold (fun acc (dName, _) -> Map.add dName dName acc) Map.empty
                        SelfCall = if dictParams.IsEmpty then None else Some(name, dictParams) }

                let loweredBody = lowerExpr env scope body

                let loweredKwArgs =
                    kwArgs |> List.map (fun (n, t, e) -> n, t, lowerExpr env scope e)

                TDefun(
                    name,
                    (tyArgs @ assocTyArgs) |> List.distinct,
                    dictParams @ args,
                    loweredKwArgs,
                    restArg,
                    retType,
                    effect,
                    loweredBody,
                    r
                )

        | TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods, r) ->
            // The bodies were checked with the pins of the where clause in
            // force, and the evidence built in them is read with them too.
            let env =
                match implKey targetType |> Option.bind (fun k -> ChampMap.tryFind (RegistryKey.impl traitName k) env.Registry.ImplTargets) with
                | Some target -> withPinsOf target.Constraints env
                | None -> env

            // A conditional impl's methods dispatch through the class's fields
            // rather than through parameters of their own. The names are the
            // same either way, so a body reads identically whether it ended up
            // in a constrained function or in an impl that carries the same
            // evidence — and `lowerDecl`'s ordinary `TDefun` path, which would
            // look the constraints up under the *trait method's* name and find
            // none, is bypassed for exactly that reason.
            let scope =
                { Dicts = dicts |> List.fold (fun acc (name, _) -> Map.add name name acc) Map.empty
                  // What this class is a dictionary *of*. A method dispatching
                  // its own trait at its own target — the recursive step of
                  // `size` over a list — is already holding the answer, and
                  // rebuilding it would allocate one dictionary per element.
                  Self = if dicts.IsEmpty then None else Some(traitName, targetType)
                  // An impl method's recursion is already served by `Self`: it
                  // dispatches through the class it is running on rather than
                  // through parameters, so there is nothing to forward.
                  SelfCall = None
                  Within =
                    Some
                        $"the implementation of '%s{Name.text traitName}' for '%s{DotNetInterop.showType targetType}'" }

            let lowerMethod (m: TDecl) =
                match m with
                | TDefun(name, tyArgs, args, kwArgs, restArg, retType, effect, body, mr) ->
                    // A member-level `(where ...)`'s dictionaries arrived as
                    // leading parameters, injected at inference. The body
                    // finds them the way a constrained function's body finds
                    // its own: by name, in scope.
                    let methodScope =
                        args
                        |> List.fold
                            (fun (s: Scope) (argName, _) ->
                                if (Name.text argName).StartsWith "_dict_" then
                                    { s with Dicts = Map.add argName argName s.Dicts }
                                else
                                    s)
                            scope

                    TDefun(
                        name,
                        tyArgs,
                        args,
                        kwArgs |> List.map (fun (n, t, e) -> n, t, lowerExpr env methodScope e),
                        restArg,
                        retType,
                        effect,
                        lowerExpr env methodScope body,
                        mr
                    )
                | other -> lowerDecl env other

            TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods |> List.map lowerMethod, r)

        | TModule(name, decls, r) -> TModule(name, decls |> List.map (lowerDecl env), r)

        | _ -> decl // TTrait, TImport, TExport, TType, TTypeRec, TExtern

/// Runs every post-inference lowering stage over a checked program.
let lowerProgram (env: Env) (decls: TDecl list) : TDecl list =
    decls |> List.map (DictionaryLowering.lowerDecl env)
