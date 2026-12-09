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

module Bjolang.ForeignTyping

open Bjolang.Lexer
open Bjolang.Ast
open Bjolang.TypedAST
open Bjolang.Unification
open Bjolang.TypeEnv
open Bjolang.Annotations
open Bjolang.Traits

/// The type of a foreign call once its declared exceptions are accounted for.
///
/// Without `#:exceptions` the call has the type the .NET member has, and
/// anything it throws propagates. With it, the call cannot fail *in the ways
/// that were listed* — those become `Err` — and everything else still
/// propagates. That asymmetry is the whole design: an exception nobody named is
/// a bug, not a value.
///
/// `void` is replaced by the unit tuple on the way in. C# has no `Result<E,
/// void>` and never will, and `()` is exactly what Bjolang means by a call
/// performed for its effect.
let wrapForeignExceptions (exceptions: string list) (retType: HMType) : HMType =
    if List.isEmpty exceptions then
        retType
    else
        let okType =
            if retType = TypeConstants.voidType then TTuple [] else retType

        TCon(Name.ofString "Result", [ TCon(Name.ofString "System.Exception", []); okType ])

/// Checks that everything named by `#:exceptions` is in fact an exception type.
///
/// The list drives a C# `catch ... when (ex is E1 || ...)` filter, and a name
/// that is not an exception type produces C# that does not compile — reported
/// against generated code rather than against the import that caused it.
let internal checkExceptionTypes (where: string) (exceptions: string list) : unit =
    for name in exceptions do
        let t = DotNetInterop.resolveType $" at %s{where}" name

        if not (typeof<System.Exception>.IsAssignableFrom t) then
            failwithf
                $"Type Error at %s{where}: '%s{name}' is named in #:exceptions but does not derive from System.Exception."

/// Checks that everything named by `#:raises` is an exception type.
let internal checkRaisesTypes (where: string) (names: string list) : unit =
    for name in names do
        let t = DotNetInterop.resolveType $" at %s{where}" name

        if not (typeof<System.Exception>.IsAssignableFrom t) then
            failwithf
                $"Type Error at %s{where}: '%s{name}' is named in #:raises but does not derive from System.Exception."

/// What an `import/class` spec declares, validated: the alias, its parameters,
/// and the .NET type it stands for.
///
/// Split out because the *signature* pre-pass needs the alias too. Signatures
/// are read before any declaration is checked, so `(: open-input-file (-> string
/// (Result Exception InputPort)))` was resolved with no idea that
/// `Exception` had been imported, and took it for a constructor of that name.
/// The definition's own body was checked against the annotation resolved again
/// in place, where the import had landed — so only a reference *above* the
/// definition saw the other reading, and the two met as `System.Exception`
/// against `Exception`: one type failing to match itself.
///
/// `CtorType` is left `None`. A constructor signature is written in terms of
/// the alias it is declaring, so it can only be resolved once the alias is a
/// type — which is the second pass in `DImportClass`, and is nothing a
/// signature elsewhere can name.
let internal classInfoOfSpec (spec: ClassImportSpec) : ClrClassInfo =
    let where = Lexer.formatPos spec.Range
    // A generic type is spelled with its arity — `Stack`1` — but written in
    // source without one, because the alias says how many arguments it takes.
    // Both spellings are tried so that a clause reads the way C# does.
    /// The generic definition of this name at *some* arity.
    ///
    /// Asked when the bare name does not resolve, so that a generic type
    /// written without its parameters is reported as the type constructor it is
    /// rather than as a name that does not exist. Eight is past every arity in
    /// the BCL that anyone imports.
    let genericAtAnyArity () =
        [ 1..8 ]
        |> List.tryPick (fun n -> DotNetInterop.tryResolveType $"%s{spec.ClrClass}`%d{n}")

    let clrType =
        if spec.TypeParams.IsEmpty then
            match DotNetInterop.tryResolveType spec.ClrClass with
            | Some t -> t
            | None ->
                match genericAtAnyArity () with
                | Some t -> t
                | None -> DotNetInterop.resolveType $" at %s{where}" spec.ClrClass
        else
            let arityName = $"%s{spec.ClrClass}`%d{spec.TypeParams.Length}"

            match DotNetInterop.tryResolveType arityName with
            | Some t -> t
            | None ->
                match genericAtAnyArity () with
                | Some t -> t
                | None -> DotNetInterop.resolveType $" at %s{where}" spec.ClrClass

    // Named in source, so the package doing the naming has to have declared
    // the framework it came out of.
    DotNetInterop.checkNameable spec.Range spec.ClrClass clrType

    // The two halves of the same claim: a generic type has to be imported
    // applied, and an ordinary one cannot be.
    if clrType.IsGenericTypeDefinition && spec.TypeParams.IsEmpty then
        let arity = clrType.GetGenericArguments().Length
        let written = List.init arity (fun i -> "%" + string (char (int 'a' + i))) |> String.concat " "

        failwithf
            $"Type Error at %s{where}: '%s{spec.ClrClass}' is a generic type taking %d{arity} argument(s), so it is a type constructor rather than a type. Import it applied to its parameters: ((%s{Name.text spec.Alias} %s{written}) (: %s{spec.ClrClass}))."

    if not clrType.IsGenericTypeDefinition && not spec.TypeParams.IsEmpty then
        failwithf
            $"Type Error at %s{where}: '%s{spec.ClrClass}' is not a generic type, so '%s{Name.text spec.Alias}' takes no type parameters. Write the alias bare."

    if clrType.IsGenericTypeDefinition
       && clrType.GetGenericArguments().Length <> spec.TypeParams.Length then
        let arity = clrType.GetGenericArguments().Length

        failwithf
            $"Type Error at %s{where}: '%s{spec.ClrClass}' takes %d{arity} type argument(s), but '%s{Name.text spec.Alias}' was declared with %d{spec.TypeParams.Length}."

    if clrType.IsGenericTypeDefinition && not spec.Exceptions.IsEmpty then
        failwithf
            $"Type Error at %s{where}: #:exceptions is not supported on the constructor of a generic class yet. Catch the exception with try, or import a static factory with import/extern and #:exceptions."

    checkExceptionTypes where spec.Exceptions

    match spec.Raises with
    | Raises names -> checkRaisesTypes where names
    | Undeclared
    | NoRaise -> ()

    if spec.IsDefect && not (typeof<System.Exception>.IsAssignableFrom clrType) then
        failwithf
            $"Type Error at %s{where}: #:defect says an exception type is a mistake in the program, and '%s{spec.ClrClass}' does not derive from System.Exception."

    { Alias = spec.Alias
      TypeParams = spec.TypeParams
      // Without the arity mark, which is what a Bjolang type constructor
      // carries in the number of arguments it is applied to — and what the code
      // generator emits before its angle brackets.
      ClrName = DotNetInterop.clrTypeName clrType
      CtorType = None
      CtorExceptions = spec.Exceptions
      IsDefect = spec.IsDefect
      Raises = spec.Raises }

/// The alias an imported class contributes to a registry: the name, and the
/// .NET type it expands to.
///
/// A generic import becomes a type *alias with parameters*, which the
/// annotation resolver already knows how to expand: `(Stack int)` substitutes
/// into `Stack<int>` the same way a hand-written `(type (: (Pair %a) ...))`
/// does. The bare alias of an ordinary class is the arity-zero case of it.
let internal classAliasTarget (info: ClrClassInfo) : HMType =
    TCon(Name.ofString info.ClrName, info.TypeParams |> List.map (fun p -> TVar(Name.ofString("'" + Name.text p))))

/// The same signature, with every `-?->` parameter fixed at the suspending
/// colour — what the suspending half of a pair is checked and emitted against.
///
/// Only a parameter that is *itself* `-?->` is repainted. That is the whole of
/// what the parser lets through: an arrow nested inside a container is refused,
/// so there is no deeper case to reach.
///
/// Two callers, and they are the two ways a pair comes about.
/// `expandPolymorphicDefuns` generates the second body from the first, and
/// `defbjouble` has it written by hand — but both need the *same* repainting,
/// or the hand-written one is emitted taking a `Func<A,B>` while its body
/// awaits it.
let suspendingSignature (ftype: FType) : FType =
    let repaint (t: FType) =
        match t with
        | TApp((Name.Is "-?->"), args, r) -> TApp(Name.ofString "-bjo->", args, r)
        | other -> other

    match ftype with
    | TArrow(mandatory, keywords, restOpt, ret, colour, r) ->
        TArrow(
            mandatory |> List.map repaint,
            keywords |> List.map (fun (n, t) -> n, repaint t),
            restOpt |> Option.map repaint,
            ret,
            colour,
            r
        )
    | other -> other

/// The .NET type a receiver expression has, or a diagnostic saying why not.
let internal receiverClrType (where: string) (form: string) (targetType: HMType) : System.Type =
    // `(.ToString 5)` — a receiver is a place a type has to be concrete now.
    settleLiterals [ targetType ]

    if DotNetInterop.isUnresolved targetType then
        failwithf
            $"Type Error at %s{where}: the type of the receiver of '%s{form}' is not known here. A .NET member is resolved at compile time, so the receiver's type has to be pinned down first — annotate it, or bind it with a signature."

    match DotNetInterop.tryClrTypeOf targetType with
    | Some t -> t
    | None ->
        let shown = DotNetInterop.showType targetType

        failwithf
            $"Type Error at %s{where}: '%s{form}' needs a .NET receiver, but its target has the Bjolang type %s{shown}, which is not a .NET class."

/// The Bjolang type a .NET string type is seen as at a call: `string` for
/// `System.String`, and an array of strings for `string[]`. `None` for every
/// other type, including a .NET string nested in another type, which stays a
/// `System.String`.
///
/// A call converts between the two. An argument is converted in the tree
/// (`toClrString`); a method's answer is converted by `Codegen`, which reads
/// the method's own return type off its metadata, so that the call node stays
/// the one the guarded, awaited and out-parameter paths recognize.
let internal bjolangViewOf (t: HMType) : HMType option = DotNetInterop.clrStringViewOf t

let internal seenType (t: HMType) : HMType = bjolangViewOf t |> Option.defaultValue t

/// A parameter type as a caller sees it: `seenType`, and an array for a span.
/// See `DotNetInterop.spanArrayViewOf`. Results are not seen this way.
let internal seenParamType (t: HMType) : HMType =
    match DotNetInterop.spanArrayViewOf t with
    | Some array -> array
    | None -> seenType t

/// An array passed for a span parameter, cast to that span. C# would make the
/// span without it, but the cast pins the call to the overload chosen here,
/// as `reconcileForeignArgs`'s casts do: an array fits a `Span<T>` and a
/// `ReadOnlySpan<T>` overload alike.
let internal toSpan (arg: TypedExpr) (spanType: HMType) : TypedExpr =
    { arg with
        Type = spanType
        Node = TCast(arg, spanType) }

/// Whether an import's declared signature names `System.String` (or an array
/// of it) as its result, which keeps the .NET string unconverted — for a
/// member whose null means something a Bjolang "" would not.
let internal declaresClrResult (info: ClrExternInfo) : bool =
    match info.DeclaredType with
    | Some(TFun(_, result, _)) -> (bjolangViewOf result).IsSome
    | _ -> false

/// What a call to an import answers: the Bjolang view of the member's type,
/// or the .NET type itself when the declaration asks for it.
/// Under `#:copy`, a span answer is the array that the call copies it into;
/// see `Codegen.clrResultConversion`.
let internal externResultType (info: ClrExternInfo) (memberType: HMType) : HMType =
    match DotNetInterop.spanArrayViewOf memberType with
    | Some array when info.IsCopy -> array
    | _ -> if declaresClrResult info then memberType else seenType memberType

/// A call to a runtime conversion, typed as its result.
let private conversion (helper: string) (arg: TypedExpr) (result: HMType) : TypedExpr =
    { Type = result
      Range = arg.Range
      Node = TForeignStaticCall("BjolangRuntime", helper, [ arg ], None) }

/// A Bjolang string, or array of them, as the .NET type `clrType`.
let internal toClrString (arg: TypedExpr) (clrType: HMType) : TypedExpr =
    match clrType with
    | TCon((Name.Is "Array"), _) -> conversion "StringsToClr" arg clrType
    | _ -> conversion "StringToClr" arg clrType

/// A property or field read as Bjolang sees it: a `System.String`, or an array
/// of them, converted to Bjolang strings, and anything else as it is.
let internal marshalResult (expr: TypedExpr) : TypedExpr =
    match expr.Type with
    | TCon((Name.Is TypeConstants.ClrStringName), []) -> conversion "StringFromClr" expr TypeConstants.stringType
    | TCon((Name.Is "Array"), [ TCon((Name.Is TypeConstants.ClrStringName), []) ]) ->
        conversion "StringsFromClr" expr (TCon(Name.ofString "Array", [ TypeConstants.stringType ]))
    | _ -> expr

/// Resolves a member on a dot form's target, and for a Bjolang string falls
/// back to .NET's string: `(.Substring s 1)` is a member BjoString does not
/// have, so it is called on the string converted. `resolve` is given the type
/// to resolve on, `None` meaning the target's own; the target comes back
/// converted when the fallback was taken. The first failure is the one
/// reported when both fail.
let internal onStringOrClrString
    (registry: TraitRegistry)
    (targetType: HMType)
    (target: TypedExpr)
    (resolve: System.Type option -> 'a)
    : 'a * TypedExpr =
    if prune registry targetType <> TypeConstants.stringType then
        resolve None, target
    else
        try
            resolve None, target
        with own ->
            try
                resolve (Some typeof<string>), toClrString target TypeConstants.clrStringType
            with _ ->
                raise own

/// The arguments of a resolved import's call, by index among the method's
/// own, that are Bjolang strings where the method takes .NET ones: an out
/// import's `StringIns`, or a generic one's.
let internal stringInsOf (info: ClrExternInfo) (outs: ExternOuts option) : (int * HMType) list =
    match outs with
    | Some o -> o.StringIns
    | None -> info.StringIns

/// The method's arguments, with those `stringIns` names converted to the .NET
/// string the method takes.
let internal convertStringIns (stringIns: (int * HMType) list) (args: TypedExpr list) : TypedExpr list =
    if stringIns.IsEmpty then
        args
    else
        args
        |> List.mapi (fun i arg ->
            match List.tryFind (fun (j, _) -> j = i) stringIns with
            | Some(_, clrType) -> toClrString arg clrType
            | None -> arg)

/// `marshalResult` for an import's property read, unless its declaration keeps
/// the .NET string. Under `#:copy`, a span is copied into a new array with its
/// own `ToArray`, in the same expression, so the span is never held.
let internal marshalExternResult (info: ClrExternInfo) (expr: TypedExpr) : TypedExpr =
    match DotNetInterop.spanArrayViewOf expr.Type with
    | Some array when info.IsCopy ->
        { Type = array
          Range = expr.Range
          Node = TDotMethodCall(expr, "ToArray", [], None) }
    | _ -> if declaresClrResult info then expr else marshalResult expr

/// Unifies a foreign member's parameter types into the argument types.
///
/// This is what makes reflection *drive* inference rather than merely check it:
/// an argument whose type was still open is pinned to the parameter type of the
/// overload that was selected.
///
/// Only sound where every argument is expected to match a parameter *exactly*,
/// which is true of the one caller left: a declared `import/extern` signature,
/// checked against the overload reflection chose for it. A call site goes
/// through `reconcileForeignArgs` instead, an argument there being allowed to
/// fit by conversion.
let internal unifyForeignArgs (registry: TraitRegistry) (argTypes: HMType list) (paramTypes: HMType list) =
    List.iter2
        (fun argType paramType ->
            // A .NET string parameter is declared as the Bjolang string a
            // caller passes, unless the declaration names the .NET type itself,
            // and a span parameter as the array.
            let wanted =
                if prune registry argType = paramType then paramType else seenParamType paramType

            unify registry argType wanted)
        argTypes
        paramTypes

/// Reconciles the arguments of a foreign call with the parameters of the
/// overload that was selected for it, one argument at a time.
///
/// Unification is nominal equality, Bjolang having no subtyping. A .NET
/// parameter also takes an argument that C# converts implicitly: a numeric
/// widening, a reference upcast, a box, a Bjolang string for a .NET one, an
/// array for a span. `DotNetInterop.conversionTo` decides which conversion,
/// if any, makes the argument fit. Overload selection ranks candidates by the
/// same function, so the two cannot disagree.
///
/// - The conversion is written into the tree, not left to the C# that reads
///   it. C# resolves the overload a second time from the call, and
///   `((double)(x))` pins it to the method this pass chose.
/// - An argument with no conversion is a type error here, at the argument.
///   This matters for what selection does not score: the receiver of an
///   instance member and the value of a property or indexer write.
/// - A parameter without a .NET type (`None`) holds a type variable. Its
///   argument is unified with it, after the string and span views. It is
///   never cast.
let internal reconcileForeignArgs
    (registry: TraitRegistry)
    (typedArgs: TypedExpr list)
    (paramTypes: HMType list)
    (clrParamTypes: System.Type option list)
    : TypedExpr list =
    let reconcile (arg: TypedExpr) (paramType: HMType) (clrParam: System.Type option) =
        let argType = prune registry arg.Type
        let paramType = prune registry paramType

        /// The argument unified with the parameter as Bjolang sees it, and
        /// converted to the parameter where the two differ.
        let settled () =
            match bjolangViewOf paramType, DotNetInterop.spanArrayViewOf paramType with
            | Some wanted, _ when argType <> paramType ->
                unify registry argType wanted
                toClrString arg paramType
            | _, Some array when argType <> paramType ->
                unify registry argType array
                toSpan arg paramType
            | _ ->
                unify registry argType paramType
                arg

        let cast () =
            if argType = paramType then
                arg
            else
                { arg with
                    Type = paramType
                    Node = TCast(arg, paramType) }

        match clrParam with
        | None -> settled ()
        | Some clrParam ->
            match DotNetInterop.conversionTo clrParam argType with
            | Some(DotNetInterop.Settle | DotNetInterop.ClrString | DotNetInterop.ArrayToSpan _ | DotNetInterop.OpenArrayToSpan) ->
                settled ()
            | Some DotNetInterop.Exact -> cast ()
            | Some(DotNetInterop.Widen | DotNetInterop.Upcast | DotNetInterop.Box | DotNetInterop.SpanToReadOnly) -> cast ()
            | None ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos arg.Range}: this has the type '%s{DotNetInterop.showType argType}', and the .NET type '%s{DotNetInterop.showType paramType}' is wanted here. There is no conversion from one to the other."

    List.map3 reconcile typedArgs paramTypes clrParamTypes

/// What every use of an `import/extern` alias starts from: the position its
/// diagnostics carry, the reflected type it names, and the type an instance
/// member's receiver has.
///
/// Returned as a triple rather than a record because the six forms that use an
/// extern — as a value, applied, and as a `task->event` — each bind all three
/// under these names and then go their own way.
let internal externTarget (info: ClrExternInfo) (r: Range) : string * System.Type * HMType =
    let where = Lexer.formatPos r
    // `ClrType` is the plain name, also for a member of a generic type.
    let clrType = DotNetInterop.resolveNamedTypeOrGeneric r info.ClrType info.MemberName

    // The receiver as Bjolang sees it: `BjoString.Utf8String` is `string`,
    // so that an instance member of Bjolang's string takes a string. A
    // member of a generic type gets its receiver from the signature instead.
    let receiverType =
        if clrType.IsGenericTypeDefinition then
            TCon(Name.ofString info.ClrType, [])
        else
            DotNetInterop.mapClrType clrType

    where, clrType, receiverType

/// The receiver of an instance member as .NET has it, for
/// `reconcileForeignArgs`. `None` for a member of a generic type definition:
/// its receiver is unified with the signature.
let internal receiverParam (clrType: System.Type) : System.Type option =
    if clrType.IsGenericTypeDefinition then None else Some clrType

/// The metadata of a *generic* `import/extern` call.
///
/// Reflection chose nothing here: the import already chose an overload against
/// the declared signature and solved its type arguments. The applied form and
/// the eta-expanded value form build this identically, which is why it is one
/// function.
let internal genericExternMeta
    (info: ClrExternInfo)
    (typeArgs: HMType list)
    (declaringTypeArgs: HMType list)
    (outs: ExternOuts option)
    (methodParams: HMType list)
    (retType: HMType)
    : DotNetMethodMetadata =
    // With outs, `retType` is the binding's result, and the metadata carries
    // the method's own answer.
    //
    // Under `#:copy`, `retType` is the array the answer is copied into, and
    // the metadata says a span: the emitter reads only that it is one, to
    // copy it with `ToArray`. The import does not record which of the two
    // span types the method answers, so the read-only one stands for both.
    //
    // A .NET string the method answers is in the metadata as what it is, so
    // that the emitter converts it to the Bjolang string `retType` is.
    let methodReturn =
        match outs, retType, info.StringResult with
        | Some o, _, _ -> o.MethodReturn
        | None, _, Some clrString -> clrString
        | None, TCon((Name.Is "Array"), [ elem ]), None when info.IsCopy -> TCon(Name.ofString "System.ReadOnlySpan", [ elem ])
        | None, _, None -> retType

    // The parameters the arguments are converted to, as the method takes them.
    let methodParams =
        match outs with
        | Some _ -> methodParams
        | None ->
            methodParams
            |> List.mapi (fun i t ->
                match List.tryFind (fun (j, _) -> j = i) info.StringIns with
                | Some(_, clrType) -> clrType
                | None -> t)

    { DeclaringType = info.ClrType
      MethodName = info.MemberName
      ParameterTypes = methodParams
      ReturnType = methodReturn
      TypeArguments = typeArgs
      DeclaringTypeArguments = declaringTypeArgs
      Outs = outs
      IsStatic = not info.IsInstance
      Exceptions = info.Exceptions
      // As the import resolved it: an `#:async` one by what its Task answers,
      // which `retType` already is, and one threading the token by a method
      // that takes it last. See `CheckDecl`'s `awaited` and `threadsToken`.
      Await = info.IsAsync
      AmbientToken = (info.IsAsync || info.Cancellable) && not info.Uncancellable
      Blocking = info.IsBlocking
      UsesType = info.UsesType
      Raises = info.Raises
      // An indexer's accessors are written `x[k]` and `x[k] = v` in C#.
      // `get_Item` and `set_Item` are the names C# gives them. A type that
      // renames its indexer with [IndexerName] is not recognized here.
      Syntax =
        match info.IsInstance, info.MemberName with
        | true, "get_Item" -> IndexerGet
        | true, "set_Item" -> IndexerSet
        | _ -> ByName
      // The definition the import chose against its declared signature. The
      // call's instantiation is `TypeArguments` and `DeclaringTypeArguments`,
      // which may be the caller's own type variables.
      Member =
        match info.Member with
        | Some(:? System.Reflection.MethodBase as m) -> Some m
        | _ -> None }

/// A foreign call's node: an instance member keeps its receiver, a static one
/// names the type it was declared on.
let internal foreignCallNode
    (declaringType: string)
    (memberName: string)
    (receiver: TypedExpr option)
    (args: TypedExpr list)
    (meta: DotNetMethodMetadata option)
    : TExprNode =
    match receiver with
    | Some recv -> TDotMethodCall(recv, memberName, args, meta)
    | None -> TForeignStaticCall(declaringType, memberName, args, meta)

/// The declared signature, enforced against the member reflection resolved.
///
/// Writing one down is how a reader learns what the member takes without
/// consulting the BCL; getting it wrong is an error rather than a silently
/// ignored comment. Checked against what the *caller* sees — a threaded token
/// is not a parameter anyone writes, and the receiver is one, so an instance
/// member's declared type carries it.
let internal checkDeclaredExtern
    (where: string)
    (registry: TraitRegistry)
    (info: ClrExternInfo)
    (receiverType: HMType)
    (hasReceiver: bool)
    (visibleParams: HMType list)
    (result: HMType)
    : unit =
    // A span parameter takes an array, so a span result declared as an array
    // would look like the same thing the other way round. It is not, and is
    // said so rather than reported as two types that differ. Under `#:copy`
    // the call answers the array, and the declaration is checked against it.
    let copied = DotNetInterop.spanArrayViewOf (prune registry result)

    match info.DeclaredType, copied with
    | _, None when info.IsCopy ->
        failwithf
            $"Type Error at %s{where}: '%s{info.ClrType}.%s{info.MemberName}' is imported #:copy, but the overload selected here answers %s{DotNetInterop.showType (prune registry result)}, not a span. #:copy only turns a span into an array."
    | Some(TFun(_, written, _)), Some _ when not info.IsCopy && prune registry written <> prune registry result ->
        failwithf
            $"Type Error at %s{where}: '%s{info.ClrType}.%s{info.MemberName}' answers a %s{DotNetInterop.showType (prune registry result)}, not an array. An array can be passed where a method takes a span, but a span it answers is not copied unless the clause asks. Declare the result as %s{DotNetInterop.showType (prune registry result)} to use the span in place, or write #:copy in the clause to answer a new array with a copy of its elements."
    | _ -> ()

    let result =
        match copied with
        | Some array when info.IsCopy -> array
        | _ -> result

    match info.DeclaredType with
    | Some declared ->
        let declaredParams =
            if hasReceiver then receiverType :: visibleParams else visibleParams

        // Written as the caller sees it, after the string conversions, unless
        // the declaration names the .NET string itself; see `declaresClrResult`.
        // A span parameter is written as the array it is passed as.
        let seenAs (view: HMType -> HMType) (written: HMType) (actual: HMType) =
            if prune registry written = actual then actual else view actual

        // Units are the declaration's own: .NET sees the carrier.
        match eraseUnits (prune registry declared) with
        | TFun(written, writtenResult, _) as erased when written.Length = declaredParams.Length ->
            unify
                registry
                erased
                (tfun (List.map2 (seenAs seenParamType) written declaredParams) (seenAs seenType writtenResult result))
        | erased -> unify registry erased (tfun (List.map seenParamType declaredParams) (seenType result))
    | None -> ()

let internal metadataOf (resolved: DotNetInterop.ResolvedCall) (exceptions: string list) : DotNetMethodMetadata =
    { DeclaringType = resolved.DeclaringType
      MethodName = resolved.Name
      ParameterTypes = resolved.ParameterTypes
      ReturnType = resolved.ReturnType
      // Overload resolution by argument type only ever selects a *constructed*
      // method, so there is nothing to write between angle brackets. A generic
      // import fills this in from its declared signature instead — see
      // `instantiateGenericExtern`.
      TypeArguments = []
      DeclaringTypeArguments = []
      Outs = None
      IsStatic = resolved.IsStatic
      Exceptions = exceptions
      // Ordinary calls, which are all of them but an `#:async` import's. The
      // async path builds on this and overrides both.
      Await = false
      AmbientToken = false
      // A direct `(.Method x)` reaches here, and there is no import clause it
      // could have carried a `#:blocking` claim on. An alias overrides this.
      Blocking = false
      UsesType = false
      Raises = Ast.Undeclared
      Syntax = resolved.Syntax
      Member = resolved.Member }

/// One use of a generic extern alias: its parameter types, its return type and
/// its .NET type arguments, all instantiated at fresh metavariables.
///
/// *All* — that is the point of packing them into one type before instantiating.
/// The type arguments were solved at the import in terms of the signature's own
/// variables, so instantiating the two apart would hand the call one set of
/// metavariables for the arguments to settle and a different set to write
/// between the angle brackets. Packed, `%a` is one variable, the argument that
/// pins it pins the bracket too, and there is nothing left for C# to infer.
///
/// The receiver is included in the parameters, exactly as the signature writes
/// it: an instance member's alias is a function of its receiver.
let internal instantiateGenericExtern (registry: TraitRegistry) (where: string) (info: ClrExternInfo) =
    let declared =
        match info.DeclaredType with
        | Some t -> t
        | None ->
            failwithf
                $"Type Error at %s{where}: '%s{Name.text info.Alias}' names the generic method '%s{info.ClrType}.%s{info.MemberName}' and has no declared signature. A generic method's type arguments come from the signature, so it is the one kind of import that cannot do without one."

    let typeArgs = Option.defaultValue [] info.GenericTypeArgs

    // An out import's out types and method return are in the same variables,
    // and are packed for the same reason.
    let outTypes, outReturn =
        match info.Outs with
        | Some o -> o.Types, [ o.MethodReturn ]
        | None -> [], []

    let packed =
        TTuple [ declared; TTuple typeArgs; TTuple info.DeclaringTypeArgs; TTuple outTypes; TTuple outReturn ]

    let vars = freeTVars registry packed |> List.distinct
    let instantiated, _, _ = instantiate registry (Scheme(vars, [], packed))

    match instantiated with
    | TTuple [ TFun(paramTypes, retType, _); TTuple instantiatedArgs; TTuple instantiatedOwnerArgs; TTuple instantiatedOuts; TTuple instantiatedReturn ] ->
        let outs =
            info.Outs
            |> Option.map (fun o ->
                { o with
                    Types = instantiatedOuts
                    MethodReturn = List.head instantiatedReturn })

        paramTypes, retType, instantiatedArgs, instantiatedOwnerArgs, outs
    // A property of a generic type: the declared type is the member's type,
    // or a function of the receiver.
    | TTuple [ memberType; TTuple instantiatedArgs; TTuple instantiatedOwnerArgs; TTuple _; TTuple _ ] when
        info.Kind <> ExternMethod
        ->
        [], memberType, instantiatedArgs, instantiatedOwnerArgs, None
    | _ ->
        failwithf
            $"Type Error at %s{where}: the declared signature of '%s{Name.text info.Alias}' is not a function type, so it cannot name a method."

/// What an `#:async` import's call resolves to.
///
/// Three things happen here that do not happen for an ordinary foreign call,
/// and all three are §7.2's rules rather than conveniences.
///
///   * **The token is threaded.** Nearly every async BCL method takes a
///     `CancellationToken` as a trailing parameter, so the overload is chosen
///     *with* one appended and the emitter fills it from the ambient token.
///     The alternative — make every caller pass it — is the parameter-through-
///     every-signature problem `current-cancel` exists to avoid, and a token
///     nobody remembers to pass is a `choose` that leaks work.
///
///   * **A method with no token overload has to say so.** `#:uncancellable` is
///     required rather than inferred, because "this cannot be stopped" is a
///     fact about a call that its reader needs and its writer knows.
///
///   * **The task is unwrapped.** `Task` is never a Bjolang type; the binding's
///     type is the task's result. There is nothing in the language that could
///     hold a `Task<T>` usefully — no `await` to spell, since suspension is
///     invisible at the call site.
///
/// The returned parameter list is what the *caller* wrote, with any threaded
/// token dropped: it is what the arguments are reconciled against and what a
/// declared signature is checked against.
/// Resolves an extern method call, on whichever half of the type it lives in.
///
/// Every caller below works in the method's *own* parameters: an instance
/// member's receiver has already been taken off the front, because it is the
/// alias's first argument and not one of the method's.
let internal resolveExternMethod
    (where: string)
    (info: ClrExternInfo)
    (clrType: System.Type)
    (argTypes: HMType list)
    : DotNetInterop.ResolvedCall =
    settleLiterals argTypes

    let declaredReturn =
        match info.DeclaredType with
        | Some(TFun(_, ret, _)) -> Some ret
        | _ -> None

    DotNetInterop.resolveMethodReturning where (not info.IsInstance) clrType info.MemberName argTypes declaredReturn

/// Resolve an extern call that threads the ambient cancellation token.
///
/// Shared by `#:async` and `#:cancellable`, which want the same overload
/// selection and differ only in what happens to the return type. The token is
/// appended to the argument types so that the token-taking overload is the one
/// selected; the caller's own arguments are the prefix.
let internal resolveTokenThreadedExtern
    (where: string)
    (info: ClrExternInfo)
    (clrType: System.Type)
    (argTypes: HMType list)
    : DotNetInterop.ResolvedCall * bool =

    let wantsToken = not info.Uncancellable

    if
        wantsToken
        && DotNetInterop.hasTokenOverload (not info.IsInstance) clrType info.MemberName (Some(argTypes.Length + 1))
    then
        resolveExternMethod where info clrType (argTypes @ [ DotNetInterop.cancellationTokenType ]), true
    elif wantsToken && info.IsAsync then
        failwithf
            $"Type Error at %s{where}: '%s{info.ClrType}.%s{info.MemberName}' has no overload taking these %d{argTypes.Length} argument(s) and a System.Threading.CancellationToken, so the ambient cancellation token cannot be passed to it.\n  An async call that cannot be cancelled outlives the scope that asked for it: a losing choose stops listening, and the work carries on. If that is genuinely the case here, write #:uncancellable in the import/extern clause so that the fact is visible where it is decided."
    elif wantsToken then
        failwithf
            $"Type Error at %s{where}: '%s{info.ClrType}.%s{info.MemberName}' is imported #:cancellable, but it has no overload taking these %d{argTypes.Length} argument(s) and a System.Threading.CancellationToken. Leave #:cancellable off — the call takes no token and there is nothing to thread."
    else
        resolveExternMethod where info clrType argTypes, false

let internal resolveAsyncExtern
    (where: string)
    (info: ClrExternInfo)
    (clrType: System.Type)
    (argTypes: HMType list)
    : DotNetInterop.ResolvedCall * HMType list * HMType * bool =

    let resolved, threadsToken = resolveTokenThreadedExtern where info clrType argTypes

    let awaited =
        match DotNetInterop.awaitedResultType resolved.RawReturnType with
        | Some t -> t
        | None ->
            failwithf
                $"Type Error at %s{where}: '%s{info.ClrType}.%s{info.MemberName}' is imported #:async, but the overload selected here returns %s{resolved.RawReturnType.Name}, which is not a Task, a ValueTask or either of their generic forms. Leave #:async off to call it directly."

    let visibleParams =
        if threadsToken then
            resolved.ParameterTypes |> List.truncate (resolved.ParameterTypes.Length - 1)
        else
            resolved.ParameterTypes

    resolved, visibleParams, awaited, threadsToken

