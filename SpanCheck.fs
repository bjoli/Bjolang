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

/// Where a span may be.
///
/// A `Span<T>`, a `ReadOnlySpan<T>` and every other .NET `ref struct` is a
/// view of memory that is valid only while the call that made it runs. C#
/// lets one be a local, a parameter or a result, and refuses it everywhere it
/// could outlive the call. Bjolang gives the same rules, and this pass states
/// them in Bjolang terms. Without it, C# reports each one about generated code.
///
/// A span is refused when it would be:
///
///   * part of another value: in a vec, a list, a tuple, a record, an `Option`
///     or a `Result`, or a type argument of a generic function. .NET stores a
///     value of a type argument in the heap.
///   * a parameter or result of a function *value*. A function value is a
///     delegate, and a delegate cannot take a span. A function called by name
///     can.
///   * captured: used inside a `(fun ...)`, a local function, a loop that
///     stays a local function, a `(seq ...)` or a hoisted form, when it was
///     bound outside it. Each of those is emitted as a member of its own.
///   * in scope across a yield point of a bjoroutine, or across a `yield` of a
///     `(seq ...)`. Their locals are kept in a heap object while they wait.
///   * a parameter or result of a bjoroutine, a value handed to `(bjo ...)`,
///     or a module-level definition, which is a static field. The one
///     exception is `(def x (include-bytes ...))`, which is a property.
///
/// The pass runs after `LoopLowering`, beside `ColourCheck`, for the reason
/// that one does: only then is it known which loops stay local functions.
module Bjolang.SpanCheck

open System.Collections.Concurrent
open Bjolang.Lexer
open Bjolang.TypedAST

let private refStructs = ConcurrentDictionary<struct (string * int), bool>()

/// Is this type a .NET `ref struct`, as `System.Span<T>` is? Asked of the
/// metadata, so a ref struct of any library counts.
let private isRefStructCon (name: string) (arity: int) : bool =
    Cache.getOrAdd refStructs (struct (name, arity)) (
        fun _ ->
            // A Bjolang type's key is dotted too, and is not looked for in
            // the loaded assemblies, because a miss searches all of them.
            name.Contains '.'
            && not (Naming.isModuleKey name)
            && (let clrName = if arity = 0 then name else $"%s{name}`%d{arity}"

                match DotNetInterop.tryResolveType clrName with
                | Some t -> t.IsByRefLike
                | None -> false)
    )

/// `t` with its solved metavariables followed, at its top only. The questions
/// below follow them at each level, because `Unification.prune` rebuilds the
/// whole type, and this pass asks of every node.
let rec private settle (t: HMType) : HMType =
    match t with
    | TMeta m ->
        match m.Value with
        | Some solved -> settle solved
        | None -> t
    | _ -> t

let private isRefStruct (t: HMType) : bool =
    match settle t with
    | TCon(name, args) -> isRefStructCon (Name.text name) args.Length
    | _ -> false

let rec private containsRef (t: HMType) : bool =
    match settle t with
    | TCon(name, args) -> isRefStructCon (Name.text name) args.Length || List.exists containsRef args
    | TFun(ps, r, _) -> containsRef r || List.exists containsRef ps
    | TTuple ts -> List.exists containsRef ts
    | _ -> false

/// The first ref struct in `t`, for a message.
let rec private firstRef (t: HMType) : HMType option =
    match settle t with
    | s when isRefStruct s -> Some s
    | TCon(_, args)
    | TTuple args -> List.tryPick firstRef args
    | TFun(ps, r, _) -> List.tryPick firstRef (ps @ [ r ])
    | _ -> None

/// Does `t` hold a ref struct anywhere but at its top? A span is a value of
/// its own; a vec of spans or a function over spans is not.
let private holdsRef (t: HMType) : bool =
    match settle t with
    | TCon(_, args)
    | TTuple args -> List.exists containsRef args
    | TFun(ps, r, _) -> containsRef r || List.exists containsRef ps
    | _ -> false

let private show (t: HMType) = DotNetInterop.showType t

let private shownRef (t: HMType) =
    firstRef t |> Option.map show |> Option.defaultValue (show t)

/// What every message ends with.
let private why =
    "A span is a view of memory that is valid only while the call that made it runs. It can be a local, an argument or a result, and nothing that can outlive the call."

let private refuse (r: Range) (lead: string) (advice: string) : 'a =
    failwithf $"Type Error at %s{formatPos r}: %s{lead}\n  %s{why}\n  %s{advice}"

/// Does evaluating `e` in the member it is written in reach a `yield` of a
/// `(seq ...)`? As `TypeVisitor.reachesAwait`, a lambda, a sequence and a
/// hoisted form are members of their own.
let rec private reachesYield (e: TypedExpr) : bool =
    match e.Node with
    | TYield _
    | TYieldFrom _ -> true
    | TLambda _
    | TSeq _
    | THoist _ -> false
    | _ -> TypeVisitor.existsChild reachesYield e

/// Where an expression is emitted.
type private Ctx =
    { /// Names bound inside the innermost member: the closure, or the function
      /// body. A span with one of these names is the member's own.
      Own: Set<Name>
      /// Names bound by the members around this one. A name in neither set is
      /// module-level: a span by that name is an `(include-bytes ...)`
      /// property, which a closure can read.
      Outer: Set<Name>
      /// The member, when it is a closure inside another one, for the message.
      Closure: string option
      /// The member is a bjoroutine, so its locals wait in a heap object across
      /// each yield point.
      Async: bool
      /// The member is a `(seq ...)`, whose locals wait across each `yield`.
      Iterator: bool }

let private bodyOf (owned: Name list) (isAsync: bool) : Ctx =
    { Own = Set.ofList owned
      Outer = Set.empty
      Closure = None
      Async = isAsync
      Iterator = false }

let private bind (names: Name list) (ctx: Ctx) : Ctx =
    { ctx with Own = Set.union ctx.Own (Set.ofList names) }

/// The names a pattern binds, with their types, and the expressions its views
/// run.
let private patternParts (pat: TypedPattern) : (Name * HMType) list * TypedExpr list =
    let binders = ResizeArray<Name * HMType>()
    let views = ResizeArray<TypedExpr>()

    let rec go (p: TypedPattern) : TypedPattern =
        match p.Node with
        | TPIdent n -> binders.Add(n, p.Type)
        | TPAs(_, n) -> binders.Add(n, p.Type)
        | TPTypeTest(clr, Some n) -> binders.Add(n, TCon(Name.ofString clr, []))
        | _ -> ()

        TypeVisitor.mapPatternChildrenWith
            (fun e ->
                views.Add e
                e)
            go
            p

    go pat |> ignore
    List.ofSeq binders, List.ofSeq views

let rec private check (registry: TraitRegistry) (ctx: Ctx) (exempt: bool) (expr: TypedExpr) : unit =
    let prune = Unification.prune registry
    let walk = check registry ctx false
    let walkIn c = check registry c false
    let t = expr.Type

    // A span inside another value, or a function value over spans.
    if not exempt && holdsRef t then
        let t = prune t

        match expr.Node, t with
        | TLambda _, _ ->
            refuse
                expr.Range
                $"this (fun ...) takes or answers a %s{shownRef t}, and a (fun ...) is a function value: a .NET delegate, which cannot take or answer a span."
                "Write it as a local (defun ...) and call it by name."
        | _, TFun _ ->
            refuse
                expr.Range
                $"this function takes or answers a %s{shownRef t}, and here it is used as a value: a .NET delegate, which cannot take or answer a span."
                "Call it by name instead of passing it."
        | _ ->
            refuse
                expr.Range
                $"this is a %s{show t}, which holds a %s{shownRef t}. A span cannot be part of another value: a vec, a list, a tuple, a record, an Option or a Result."
                "Copy the span with span->array (or ro-span->array) to keep its elements."

    // A span in scope of `body` across a yield point.
    let checkLive (name: Name) (bindingType: HMType) (body: TypedExpr) (r: Range) =
        if containsRef bindingType then
            let bindingType = prune bindingType

            if ctx.Async && TypeVisitor.reachesAwait body then
                refuse
                    r
                    $"'%s{Name.text name}' is a %s{shownRef bindingType}, and it is in scope across a yield point of this bjoroutine. A bjoroutine keeps its locals in a heap object while it waits, and a span cannot be there."
                    "Do the span work in a (defun ...) that the bjoroutine calls, so the span ends before the yield point."
            elif ctx.Iterator && reachesYield body then
                refuse
                    r
                    $"'%s{Name.text name}' is a %s{shownRef bindingType}, and it is in scope across a (yield ...) of this (seq ...). A sequence keeps its locals in a heap object between elements, and a span cannot be there."
                    "Do the span work in a (defun ...) that the sequence calls, so the span ends before the yield."

    // Operands evaluated in order, before the call: a span among them must not
    // wait for a later one to suspend.
    let checkOperands (operands: TypedExpr list) =
        if ctx.Async then
            operands
            |> List.iteri (fun i op ->
                if containsRef op.Type && operands |> List.skip (i + 1) |> List.exists TypeVisitor.reachesAwait then
                    refuse
                        op.Range
                        $"this argument is a %s{shownRef (prune op.Type)}, and a later argument of the same call suspends. The span would be held across the yield point."
                        "Bind the later argument to a name before the call.")

    // A closure: a member of its own, which can run after the span is gone.
    let closure (label: string) (owned: Name list) (isAsync: bool) (iterator: bool) (body: TypedExpr) =
        walkIn
            { Own = Set.ofList owned
              Outer = Set.union ctx.Outer ctx.Own
              Closure = Some label
              Async = isAsync
              Iterator = iterator }
            body

    let lambda (label: string) (lam: TypedExpr) (ps: Name list) (body: TypedExpr) =
        let isAsync = callSuspends lam.Type

        match prune lam.Type with
        | TFun(paramTypes, ret, _) when isAsync ->
            List.zip ps (List.truncate ps.Length paramTypes)
            |> List.tryFind (fun (_, pt) -> containsRef pt)
            |> Option.iter (fun (p, pt) ->
                refuse
                    lam.Range
                    $"%s{label} suspends, and its parameter '%s{Name.text p}' is a %s{shownRef pt}. A bjoroutine keeps its arguments in a heap object while it waits, and a span cannot be there."
                    "Take an array instead, or do the span work in a (defun ...).")

            if containsRef ret then
                refuse
                    lam.Range
                    $"%s{label} suspends and answers a %s{shownRef ret}. What a bjoroutine answers is kept in a heap object, and a span cannot be there."
                    "Answer an array instead: copy the span with span->array (or ro-span->array)."
        | _ -> ()

        closure label ps isAsync false body

    match expr.Node with
    | TIdent(name, tArgs) ->
        match tArgs |> List.tryFind containsRef with
        | Some arg ->
            refuse
                expr.Range
                $"'%s{Name.text name}' is generic, and here one of its type variables would be a %s{shownRef (prune arg)}. A span cannot be a type argument: .NET can keep a value of a type argument in the heap."
                "Use a function that takes the span type itself, or copy the span with span->array (or ro-span->array)."
        | None -> ()

        match ctx.Closure with
        | Some label when isRefStruct t && not (ctx.Own.Contains name) && ctx.Outer.Contains name ->
            refuse
                expr.Range
                $"'%s{Name.text name}' is a %s{show (prune t)} bound outside %s{label}, and a span cannot be captured. That is emitted as a member of its own, which can run after the span is gone."
                "Pass the span to it as an argument, or copy it with span->array (or ro-span->array)."
        | _ -> ()

    | TApply(target, args, kwArgs) ->
        // A function called by name may take and answer spans; only its use as
        // a value cannot.
        check registry ctx (match target.Node with TIdent _ -> true | _ -> false) target
        checkOperands (target :: args @ List.map snd kwArgs)
        args |> List.iter walk
        kwArgs |> List.iter (snd >> walk)

    | TLambda(ps, body) -> lambda "this (fun ...)" expr ps body

    | TLet(name, isFun, _, value, body) ->
        match value.Node with
        | TLambda(ps, lamBody) when isFun ->
            lambda $"the local function '%s{Name.text name}'" value ps lamBody
        | _ -> walk value

        checkLive name value.Type body value.Range
        walkIn (bind [ name ] ctx) body

    | TLetMutable(name, value, body) ->
        walk value
        checkLive name value.Type body value.Range
        walkIn (bind [ name ] ctx) body

    | TLetRec(bindings, body) ->
        let inner = bind (bindings |> List.map (fun (n, _, _, _) -> n)) ctx

        for (name, isFun, _, value) in bindings do
            match value.Node with
            | TLambda(ps, lamBody) when isFun -> lambda $"the local function '%s{Name.text name}'" value ps lamBody
            | _ -> walkIn inner value

        walkIn inner body

    | TLetTuple(names, value, body) ->
        walk value
        walkIn (bind names ctx) body

    | TMatch(target, clauses) ->
        walk target

        for c in clauses do
            let binders, views = patternParts c.Pattern
            views |> List.iter walk
            let inner = bind (List.map fst binders) ctx

            for (n, bt) in binders do
                checkLive n bt c.Body c.Pattern.Range

            c.Guard |> Option.iter (walkIn inner)
            walkIn inner c.Body

    | TDefMatch(binder, scrutinee, sequel, arms) ->
        walk scrutinee
        let binders, views = patternParts binder
        views |> List.iter walk

        for (n, bt) in binders do
            checkLive n bt sequel binder.Range

        walkIn (bind (List.map fst binders) ctx) sequel

        for a in arms do
            let armBinders, armViews = patternParts a.Pattern
            armViews |> List.iter walk
            walkIn (bind (List.map fst armBinders) ctx) a.Body

    | TLoop(members, bodyOpt) ->
        let names = members |> List.map (fun m -> m.LoopName)
        let inlined =
            match bodyOpt with
            | None -> true
            | Some body -> LoopLowering.isInlinedLoop members body

        for m in members do
            let owned = names @ List.map fst m.Slots @ m.Locals
            let isAsync = if inlined then ctx.Async else groundEffect m.Effect = EAsync

            let suspendsWithin =
                if inlined then
                    ctx.Async && members |> List.exists (fun other -> TypeVisitor.reachesAwait other.Body)
                else
                    isAsync && TypeVisitor.reachesAwait m.Body

            match m.Slots |> List.tryFind (fun (_, st) -> containsRef (prune st)) with
            | Some(slot, st) when suspendsWithin ->
                refuse
                    m.Body.Range
                    $"the loop variable '%s{Name.text slot}' of '%s{Name.text m.LoopName}' is a %s{shownRef (prune st)}, and the loop suspends. A bjoroutine keeps its locals in a heap object while it waits, and a span cannot be there."
                    "Do the span work in a (defun ...) that the loop calls."
            | _ -> ()

            if inlined then
                walkIn (bind owned ctx) m.Body
            else
                closure $"the loop '%s{Name.text m.LoopName}' (it is not only tail-recursive, so it stays a local function)" owned isAsync false m.Body

        bodyOpt |> Option.iter (walkIn (bind names ctx))

    | TSeq body -> closure "this (seq ...)" [] false true body

    | THoist body -> closure "this hoisted form" [] false false body

    | TBjo(body, _) ->
        match body.Node with
        | TApply(target, args, kwArgs) ->
            for a in args @ List.map snd kwArgs do
                if containsRef (prune a.Type) then
                    refuse
                        a.Range
                        $"(bjo ...) hands its arguments to a new fiber, and this one is a %s{shownRef (prune a.Type)}. The fiber can run after the span is gone."
                        "Hand it an array: copy the span with span->array (or ro-span->array)."

            check registry ctx (match target.Node with TIdent _ -> true | _ -> false) target
            args |> List.iter walk
            kwArgs |> List.iter (snd >> walk)
        | _ -> closure "this (bjo ...)" [] true false body

    | TDotMethodCall(receiver, _, args, _) ->
        checkOperands (receiver :: args)
        TypeVisitor.iterChildren walk expr

    | TForeignStaticCall(_, _, args, _)
    | TNewObject(_, args, _) ->
        checkOperands args
        TypeVisitor.iterChildren walk expr

    | _ -> TypeVisitor.iterChildren walk expr

/// The fields and cases of the types `defs` declares.
let private checkTypes (registry: TraitRegistry) (defs: Ast.TypeDef list) (r: Range) =
    for def in defs do
        let typeName = Naming.showTypeName (Name.text def.Name)

        let fields =
            match Map.tryFind def.Name registry.Records, Map.tryFind def.Name registry.Unions with
            | Some(_, fs), _ -> fs |> List.map (fun (f, t) -> $"the field '%s{Name.text f}' of %s{typeName}", t)
            | None, Some(_, cases) ->
                cases
                |> List.collect (fun (c, ts) -> ts |> List.map (fun t -> $"the case %s{Naming.showTypeName (Name.text c)}", t))
            | None, None -> []

        for (what, ft) in fields do
            let ft = Unification.prune registry ft

            if containsRef ft then
                refuse
                    r
                    $"%s{what} holds a %s{show ft}, and a record or a union cannot hold a span: its value is kept in the heap."
                    "Hold an array instead, and make the span where it is used."

let rec private checkDecl (registry: TraitRegistry) (decl: TDecl) : unit =
    let prune = Unification.prune registry

    let moduleValue (written: string) (t: HMType) (r: Range) =
        if containsRef (prune t) then
            refuse
                r
                $"'%s{written}' is a module-level definition of type %s{show (prune t)}. A module-level value is a static field, and a span cannot be one."
                "Make the span in the function that uses it. Only (def x (include-bytes ...)) can be a module-level span."

    // A module-level initializer runs in the static constructor, an ordinary
    // member.
    let initializer (value: TypedExpr) = check registry (bodyOf [] false) false value

    match decl with
    | TModule(_, inner, _) -> inner |> List.iter (checkDecl registry)
    | TImpl(_, _, _, _, _, _, methods, _) -> methods |> List.iter (checkDecl registry)
    // `(def x (include-bytes ...))` is a property of a view of the assembly's
    // data (see `Ast.includeBytesNames`), not a field.
    | TDef(_, { Node = TApply({ Node = TIdent(builtin, _) }, [ { Node = TString _ } ], []) }, _, _) when
        Ast.isIncludeBytesName builtin
        ->
        ()
    | TDef(name, value, t, r)
    | TDefMutable(name, value, t, r) ->
        moduleValue (Name.text name) t r
        initializer value
    | TDefTuple(names, value, t, r) ->
        moduleValue (names |> List.map Name.text |> String.concat " ") t r
        initializer value
    | TDefPattern(_, value, binders, r) ->
        for (n, bt) in binders do
            moduleValue (Name.text n) bt r

        initializer value
    | TDefun(name, _, args, kwArgs, restArg, retType, effect, body, r) ->
        let isAsync = groundEffect effect = EAsync

        if isAsync then
            match args |> List.tryFind (fun (_, at) -> containsRef (prune at)) with
            | Some(p, pt) ->
                refuse
                    r
                    $"'%s{Name.text name}' is a bjoroutine, and its parameter '%s{Name.text p}' is a %s{shownRef (prune pt)}. A bjoroutine keeps its arguments in a heap object while it waits, and a span cannot be there."
                    "Take an array instead, or do the span work in a (defun ...)."
            | None -> ()

            if containsRef (prune retType) then
                refuse
                    r
                    $"'%s{Name.text name}' is a bjoroutine, and it answers a %s{shownRef (prune retType)}. What a bjoroutine answers is kept in a heap object, and a span cannot be there."
                    "Answer an array instead: copy the span with span->array (or ro-span->array)."

        let owned =
            List.map fst args
            @ (kwArgs |> List.map (fun (n, _, _) -> n))
            @ (restArg |> Option.map fst |> Option.toList)

        let ctx = bodyOf owned isAsync
        kwArgs |> List.iter (fun (_, _, d) -> check registry ctx false d)
        check registry ctx false body
    | TType(defs, r)
    | TTypeRec(defs, r) -> checkTypes registry defs r
    | _ -> ()

/// Reports the first misplaced span of each declaration.
let run (registry: TraitRegistry) (decls: TDecl list) : unit =
    decls
    |> List.iter (fun d -> Diagnostics.recover "span" (Some(tdeclRange d)) () (fun () -> checkDecl registry d))

// ---------------------------------------------------------------------------
// The owners of spans
// ---------------------------------------------------------------------------
//
// A span over memory that a .NET object owns, as the native buffers of Arrow,
// is valid only while the object is alive. A span holds no reference to the
// object, the JIT can treat a variable as dead after its last use, and a
// finalizer can then free the memory while a span still points into it. A
// span over a managed array has no such problem: the GC follows the span to
// the array.
//
// So the objects that a span is made from are kept alive while the span can
// be used, with GC.KeepAlive, which emits no code:
// - A span bound by a local: until the end of the local's scope, in a
//   `finally`, so that also a return, a loop jump and an exception keep them.
//   SpanCheck has refused a span in scope across a yield point, so the
//   `finally` holds none.
// - A span given to a call: until the call returns.
//
// The objects are the receiver and the arguments of .NET reference types of
// the call that makes the span, and of each call that makes a span it is made
// from. An object given by a variable is kept by that variable. An object
// that is made by an expression is kept through a temporary when it is the
// first thing the binding or the call evaluates, so that the order of
// evaluation is the same. Otherwise the variables of .NET reference types
// that the expression takes its object from are kept. A span that a function
// returns is kept by its caller, which has the function's arguments.

/// Whether a value of the type is a .NET object, which a span can be made
/// from. Not an array: a span over an array keeps it alive.
let private isOwnerType (registry: TraitRegistry) (t: HMType) : bool =
    match DotNetInterop.tryClrTypeOf (Unification.prune registry t) with
    | Some clr -> not clr.IsValueType && not clr.IsByRefLike && not clr.IsArray
    | None -> false

/// The operands of a call, in the order they are evaluated.
let private operands (e: TypedExpr) : TypedExpr list =
    match e.Node with
    | TDotPropertyGet(receiver, _, _, _) -> [ receiver ]
    | TDotMethodCall(receiver, _, args, _) -> receiver :: args
    | TForeignStaticCall(_, _, args, _) -> args
    | TApply({ Node = TIdent _ }, args, kwArgs) -> args @ List.map snd kwArgs
    | TCast(inner, _) -> [ inner ]
    | _ -> []

/// The objects that the span `e` is made from, as the expressions that give
/// them.
let rec private ownerExprs (registry: TraitRegistry) (e: TypedExpr) : TypedExpr list =
    operands e
    |> List.collect (fun o ->
        if isRefStruct o.Type then ownerExprs registry o
        elif isOwnerType registry o.Type then [ o ]
        else [])

/// The variables of .NET reference types that `e` takes its value from,
/// through calls and casts.
let rec private ownerVariables (registry: TraitRegistry) (e: TypedExpr) : TypedExpr list =
    match e.Node with
    | TIdent _ when isOwnerType registry e.Type -> [ e ]
    | _ -> operands e |> List.collect (ownerVariables registry)

/// The object that `e` evaluates first, when an expression that is not a
/// variable makes it and `e` is made from it.
let rec private firstOwner (registry: TraitRegistry) (e: TypedExpr) : TypedExpr option =
    match operands e with
    | first :: _ when isRefStruct first.Type -> firstOwner registry first
    | first :: _ when isOwnerType registry first.Type ->
        match first.Node with
        | TIdent _ -> None
        | _ -> Some first
    | _ -> None

/// `e` with `target`, found by reference, replaced by `by`.
let rec private replace (target: TypedExpr) (by: TypedExpr) (e: TypedExpr) : TypedExpr =
    if LanguagePrimitives.PhysicalEquality e target then by
    else TypeVisitor.mapChildren (replace target by) e

let private keepAliveMeta: DotNetMethodMetadata =
    { DeclaringType = "System.GC"
      MethodName = "KeepAlive"
      ParameterTypes = [ TypeConstants.objType ]
      ReturnType = TypeConstants.voidType
      IsStatic = true
      Exceptions = []
      Await = false
      AmbientToken = false
      Blocking = false
      UsesType = false
      Raises = Ast.NoRaise
      TypeArguments = []
      DeclaringTypeArguments = []
      Outs = None
      Syntax = ByName
      Member = Some(typeof<System.GC>.GetMethod("KeepAlive"))}

/// `GC.KeepAlive` of each variable, one after the other, as a statement.
let private keepAlive (r: Range) (variables: TypedExpr list) : TypedExpr =
    let call (v: TypedExpr) : TypedExpr =
        { Type = TypeConstants.voidType
          Range = r
          Node = TForeignStaticCall("System.GC", "KeepAlive", [ v ], Some keepAliveMeta) }

    variables
    |> List.map call
    |> List.reduceBack (fun first rest ->
        { Type = TypeConstants.voidType
          Range = r
          Node = TLet(Name.ofString "_", false, noParams, first, rest) })

/// The variables that keep the objects of `spans` alive, after `hoist` binds
/// the first object that an expression makes. `spans` are expressions of
/// span type in `e`.
let private ownersOf (registry: TraitRegistry) (spans: TypedExpr list) : TypedExpr list =
    spans
    |> List.collect (ownerExprs registry)
    |> List.collect (fun o ->
        match o.Node with
        | TIdent _ -> [ o ]
        | _ -> ownerVariables registry o)
    |> List.distinctBy (fun v ->
        match v.Node with
        | TIdent(name, _) -> name
        | _ -> Name.ofString "")

/// `e` with the first object that an expression makes bound to a temporary
/// before it: the binding to wrap around `e`, and `e` with the temporary in
/// its place.
let private hoistFirstOwner (registry: TraitRegistry) (e: TypedExpr) : (Name * TypedExpr) option * TypedExpr =
    match firstOwner registry e with
    | Some owner ->
        let name = Gensym.fresh "__owner"
        let variable = { owner with Node = TIdent(name, []) }
        Some(name, owner), replace owner variable e
    | None -> None, e

let private wrapBinding (binding: (Name * TypedExpr) option) (e: TypedExpr) : TypedExpr =
    match binding with
    | Some(name, value) ->
        { e with Node = TLet(name, false, noParams, value, e) }
    | None -> e

let rec private keepOwners (registry: TraitRegistry) (expr: TypedExpr) : TypedExpr =
    let isVoid (t: HMType) = Unification.prune registry t = TypeConstants.voidType

    match expr.Node with
    // A span bound by a local: its objects are kept to the end of its scope.
    | TLet(name, false, lf, value, body) when isRefStruct value.Type ->
        let value = keepOwners registry value
        let body = keepOwners registry body
        let binding, value = hoistFirstOwner registry value

        match ownersOf registry [ value ] with
        | [] -> wrapBinding binding { expr with Node = TLet(name, false, lf, value, body) }
        | owners ->
            let kept =
                { body with Node = TTryFinally(body, keepAlive value.Range owners) }

            wrapBinding binding { expr with Node = TLet(name, false, lf, value, kept) }
    | _ ->
        let expr = TypeVisitor.mapChildren (keepOwners registry) expr

        // A span given to a call: its objects are kept until the call returns.
        // A call that makes a span keeps nothing itself; the span's use does.
        match operands expr with
        | ops when not (isRefStruct expr.Type) && ops |> List.exists (fun o -> isRefStruct o.Type) ->
            let binding, call =
                match ops with
                | first :: _ when isRefStruct first.Type -> hoistFirstOwner registry expr
                | _ -> None, expr

            match ownersOf registry (operands call |> List.filter (fun o -> isRefStruct o.Type)) with
            | [] -> wrapBinding binding call
            | owners ->
                let keep = keepAlive call.Range owners

                let kept =
                    if isVoid call.Type then
                        { call with Node = TLet(Name.ofString "_", false, noParams, call, keep) }
                    else
                        let result = Gensym.fresh "__kept"

                        let read =
                            { call with Node = TIdent(result, []) }

                        { call with
                            Node =
                                TLet(
                                    result,
                                    false,
                                    noParams,
                                    call,
                                    { read with Node = TLet(Name.ofString "_", false, noParams, keep, read) }
                                ) }

                wrapBinding binding kept
        | _ -> expr

/// The program with the objects that spans are made from kept alive while
/// the spans are used. See "The owners of spans" above. Run after `run`,
/// before code generation.
let keepSpanOwners (registry: TraitRegistry) (decls: TDecl list) : TDecl list =
    decls |> List.map (TypeVisitor.mapDecl (keepOwners registry))
