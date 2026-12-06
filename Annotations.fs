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

module Bjolang.Annotations

open Bjolang.Lexer
open Bjolang.Ast
open Bjolang.TypedAST
open Bjolang.Unification
open Bjolang.TypeEnv

let private typeNameMap =
    Map.ofList [
        Name.ofString "int", TypeConstants.intType
        Name.ofString "byte", TypeConstants.byteType
        Name.ofString "short", TypeConstants.shortType
        Name.ofString "ushort", TypeConstants.ushortType
        Name.ofString "uint", TypeConstants.uintType
        Name.ofString "long", TypeConstants.longType
        Name.ofString "ulong", TypeConstants.ulongType
        Name.ofString "double", TypeConstants.doubleType
        Name.ofString "decimal", TypeConstants.decimalType
        Name.ofString "float", TypeConstants.singleType
        Name.ofString "bigint", TypeConstants.bigintType
        Name.ofString "rational", TypeConstants.rationalType
        Name.ofString "int128", TypeConstants.int128Type
        Name.ofString "uint128", TypeConstants.uint128Type
        Name.ofString "string", TypeConstants.stringType
        Name.ofString "bool", TypeConstants.boolType
        // `void` in a Bjolang signature is the *unit* type, not C#'s `void`.
        // `System.Void` is spelled here too because programs already write it,
        // and there is nothing else it could reasonably mean: the interop void
        // is not a type a program can hold, pass or return.
        Name.ofString "void", TypeConstants.unitType
        Name.ofString "Unit", TypeConstants.unitType
        Name.ofString "System.Void", TypeConstants.unitType
        // Lowercase, like the other primitives. `Char` is the canonical name
        // the type carries internally, but a signature spells it `char`.
        Name.ofString "char", TypeConstants.charType
        // The non-generic task is `Task`, and the long spelling is the same
        // type rather than a second one — a signature that writes it out must
        // still match what a .NET method returning a bare `Task` comes back as.
        // See `DotNetInterop.clrToNullary`.
        Name.ofString "System.Threading.Tasks.Task", TCon(Name.ofString "Task", [])
    ]

/// Whether a type name means something. A dotted one is a .NET name, or the
/// key of a declared type, and `checkNameableAnnotation` answers for the first;
/// anything else has to be one the compiler spells, a builtin, declared,
/// imported, an alias or an `import/class` alias. Otherwise it became a C# type of that name, which C#
/// then could not find.
let private typeNameKnown (registry: TraitRegistry) (name: Name) =
    (Name.text name).Contains '.'
    || Set.contains name DotNetInterop.compilerTypeNames
    || Set.contains name registry.LocalTypes
    || Map.containsKey name registry.Records
    || Map.containsKey name registry.Unions
    || Map.containsKey name registry.Aliases
    || Map.containsKey name registry.ClrClasses

/// A name C# would have found in `System` worked by accident before, so the
/// error says how to bring that type in.
let private unknownType (registry: TraitRegistry) (r: Range) (name: Name) : 'a =
    let shown = Naming.showTypeName (Name.text name)

    let note =
        match hiddenSpellingNote registry.TypeSpellings name with
        | "" -> Diagnostics.withheldNote r.Module (Name.text name)
        | spelled -> spelled

    match note with
    | "" ->
        let hint =
            match DotNetInterop.tryResolveType ("System." + Name.text name) with
            | Some _ -> $" For .NET's, write (import/class (%s{shown} (: System.%s{shown})))."
            | None -> ""

        failwithf
            $"Type Error at %s{Lexer.formatPos r}: there is no type named '%s{shown}'. A type is declared with (type ...), brought in by import/class, or imported from the module that declares it.%s{hint}"
    | note -> failwithf $"Type Error at %s{Lexer.formatPos r}: there is no type named '%s{shown}'%s{note}."

/// A .NET type written in an annotation is a type *named in source*, so it is
/// subject to the same rule an `import/class` is: the package writing it has to
/// have declared the shared framework it comes from. Only a dotted name can be
/// one — everything else is a Bjolang type, an alias, or a primitive.
/// The number types a unit may be put on.
let private carrierNames : Set<Name> =
    [ "int"; "byte"; "short"; "ushort"; "uint"; "long"; "ulong"; "double"; "decimal"; "float"; "bigint"; "int128"; "uint128"; "rational" ]
    |> List.map Name.ofString
    |> Set.ofList

/// A unit expression in a type, over the table.
let private unitTermAt (registry: TraitRegistry) (r: Range) (text: string) : Units.UnitTerm =
    match UnitTable.resolveTypeUnit registry.UnitTable text with
    | Ok t -> t
    | Error e -> failwithf $"Type Error at %s{Lexer.formatPos r}: %s{e}."

let rec private resolveWith (checkNames: bool) (registry: TraitRegistry) (ptype: FType) : HMType =
    match ptype with
    // `<m/s>`: the unit with its dimensions' carrier, or double.
    | TName(name, r) when (Name.text name).Length > 2 && (Name.text name).StartsWith "<" && (Name.text name).EndsWith ">" ->
        let term = unitTermAt registry r ((Name.text name).Substring(1, (Name.text name).Length - 2))
        let carrier = UnitTable.defaultCarrier registry.UnitTable term |> Option.defaultValue "double"
        tnum (resolveWith checkNames registry (TName(Name.ofString carrier, r))) term
    // `(num %c %u)`, `(num %c %u^2)`: a number of any carrier at a unit.
    | TApp((Name.Is "num"), carrier :: (_ :: _ as args), r) when args |> List.forall (function TName _ -> true | _ -> false) ->
        let text =
            args
            |> List.map (function
                | TName(n, _) when (Name.text n).StartsWith "'" -> "%" + (Name.text n).Substring 1
                | TName(n, _) -> Name.text n
                | _ -> "")
            |> String.concat " "

        tnum (resolveWith checkNames registry carrier) (unitTermAt registry r text)
    // `(double m/s)`, `(long kg m^2/s^2)`, `(double %u)`: a number type and
    // a unit. The symbols are the expression, joined by spaces.
    | TApp(carrier, args, r) when
        Set.contains carrier carrierNames
        && not args.IsEmpty
        && args |> List.forall (function TName _ -> true | _ -> false)
        ->
        let text =
            args
            |> List.map (function
                | TName(n, _) when (Name.text n).StartsWith "'" -> "%" + (Name.text n).Substring 1
                | TName(n, _) -> Name.text n
                | _ -> "")
            |> String.concat " "

        tnum (resolveWith checkNames registry (TName(carrier, r))) (unitTermAt registry r text)
    | TName(name, nameRange) ->
        if (Name.text name).StartsWith("'") then
            TVar name
        else

        Diagnostics.refuseAmbiguous Diagnostics.TypeName nameRange (Name.text name)
        let name = originalTypeName registry name

        match Map.tryFind name registry.Aliases with
            | Some (args, t) when args.Length = 0 -> t
            | Some (args, _) ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos nameRange}: the type alias {Naming.showTypeName (Name.text name)} expects {args.Length} arguments, but got 0"
            | None ->
                match Map.tryFind name typeNameMap with
                | Some t -> t
                | None ->
                    DotNetInterop.checkNameableAnnotation nameRange (Name.text name) 0
                    if checkNames && not (typeNameKnown registry name) then unknownType registry nameRange name
                    TCon(name, [])
    | TApp((Name.Is "->"), args, _) ->
        let resolvedArgs = args |> List.map (resolveWith checkNames registry)
        tfun (List.take (resolvedArgs.Length - 1) resolvedArgs) (List.last resolvedArgs)
    // `(-bjo-> ...)` reaching here rather than as a `TArrow` — the nested
    // positions of an arrow are read by `parseArrowTypeInner`, which builds a
    // `TApp` for every applied form. A bjoroutine-typed *parameter* is not
    // reachable from source yet, but the metadata serializer writes what the
    // type says, so it can be read.
    | TApp((Name.Is "-bjo->"), args, _) ->
        let resolvedArgs = args |> List.map (resolveWith checkNames registry)
        TFun(List.take (resolvedArgs.Length - 1) resolvedArgs, List.last resolvedArgs, EAsync)
    // `(-?-> ...)`: a parameter this signature accepts at either colour.
    //
    // `EPoly` is a *quantified* variable — one per signature, shared by every
    // occurrence — so it is `instantiate` that turns it into something
    // solvable, exactly as a `TVar` becomes a `TMeta` there. The parser has
    // already refused every position where it would mean nothing, so anything
    // reaching here is a parameter arrow or came back from metadata.
    | TApp((Name.Is "-?->"), args, _) ->
        let resolvedArgs = args |> List.map (resolveWith checkNames registry)
        TFun(List.take (resolvedArgs.Length - 1) resolvedArgs, List.last resolvedArgs, EPoly)
    // `(out T)`: the parser lets it through as a parameter of any arrow, and
    // only `import/extern` takes it off before resolving the rest. So reaching
    // here means an arrow of some other signature.
    | TApp((Name.Is "out"), _, r) ->
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: (out T) marks an out parameter of a .NET method, and only an import/extern signature describes one. A Bjolang function returns what it produces."
    | TArrow(mandatory, keywords, restOpt, ret, colour, _) ->
        let mandatoryTypes = mandatory |> List.map (resolveWith checkNames registry)
        let keywordTypes = keywords |> List.map (fun (_, t) -> resolveWith checkNames registry t)
        let restArrayType =
            match restOpt with
            | Some rt -> [TCon(Name.ofString "Array", [resolveWith checkNames registry rt])]
            | None -> []
        let retType = resolveWith checkNames registry ret
        let allArgTypes = mandatoryTypes @ keywordTypes @ restArrayType
        TFun(allArgTypes, retType, colourEffect colour)
    // (assoc Trait item 'col) — an associated type projected out of an
    // implementor. Written by the export-metadata serializer rather than by
    // hand: inside a `def/trait` an associated type is named directly.
    // `(Tuple a b)` is the tuple type, not a one-off constructor named "Tuple".
    // It is also what `serializeHMType` writes for a `TTuple`, so without this
    // no exported signature mentioning a tuple could be read back.
    | TApp((Name.Is "Tuple"), args, _) -> TTuple(args |> List.map (resolveWith checkNames registry))
    // `(units double key^1 'u^1/2)`: a number type with a unit, as
    // `serializeHMType` writes it. Atoms are keys.
    | TApp((Name.Is "units"), carrier :: parts, r) when parts |> List.forall (function TName _ -> true | _ -> false) ->
        let texts = parts |> List.map (function TName(n, _) -> Name.text n | _ -> "")

        match Units.ofMetadataParts texts with
        | Ok unit -> tnum (resolveWith checkNames registry carrier) unit
        | Error e -> failwithf $"Type Error at %s{Lexer.formatPos r}: (units ...) %s{e}."
    //
    // A program writes it too, in an impl's associated type:
    // `(type %elem (assoc Iterable elem %s))` is the `%elem` of the `Iterable`
    // impl of the `%s` the impl's where clause constrains. The item may be
    // spelled `%elem`, as an associated type is everywhere else.
    | TApp((Name.Is "assoc"), [ TName(writtenTrait, _); TName(writtenItem, _); implType ], r) ->
        Diagnostics.refuseAmbiguous Diagnostics.TraitName r (Name.text writtenTrait)
        let traitName = originalTraitName registry writtenTrait
        let assocName = Name.ofString((Name.text writtenItem).TrimStart('\''))

        if checkNames then
            match Map.tryFind traitName registry.Traits with
            | None ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: (assoc %s{Name.text writtenTrait} ...) names '%s{Name.text writtenTrait}', which is not a trait in scope."
            | Some info when not (List.contains assocName info.AssociatedTypes) ->
                let declared =
                    if info.AssociatedTypes.IsEmpty then "it declares none"
                    else "it declares " + (info.AssociatedTypes |> List.map (fun a -> "%" + Name.text a) |> String.concat " ")

                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text writtenTrait}' has no associated type %%%s{Name.text assocName}; %s{declared}."
            | Some _ -> ()

        TAssoc(traitName, assocName, resolveWith checkNames registry implType)
    // `(dyn ->str)`, `(dyn Foldable #:item int)` — a trait object type.
    //
    // Resolves to a standard `TCon` whose constructor name is the unique key
    // generated by `Naming.dynTypeName`, with associated types passed positionally.
    // This allows unification, `prune`, substitution, and printing to process
    // dynamic types without special-case logic.
    | TApp((Name.Is "dyn"), TName(writtenTrait, _) :: assocItems, r) ->
        Diagnostics.refuseAmbiguous Diagnostics.TraitName r (Name.text writtenTrait)
        let traitName = originalTraitName registry writtenTrait

        let info =
            match Map.tryFind traitName registry.Traits with
            | Some i -> i
            | None ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text writtenTrait}' is not a trait in scope, so (dyn %s{Name.text writtenTrait} ...) names nothing. A bare trait name is not a type; only (dyn ...) makes one."

        match info.DynSafe with
        | Error why -> failwithf $"Type Error at %s{Lexer.formatPos r}: %s{why}"
        | Ok() -> ()

        let rec pinned items =
            match items with
            | [] -> []
            | TName(kw, _) :: t :: rest when (Name.text kw).StartsWith "#:" -> (Name.ofString((Name.text kw).Substring 2), t) :: pinned rest
            | _ ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: every associated type in a dyn type is pinned by name, as in (dyn %s{Name.text writtenTrait} #:item int)."

        let given = pinned assocItems

        let listed =
            if info.AssociatedTypes.IsEmpty then
                "it has none"
            else
                "it has " + String.concat " " (info.AssociatedTypes |> List.map (fun a -> "#:" + Name.text a))

        for (name, _) in given do
            if not (List.contains name info.AssociatedTypes) then
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text traitName}' has no associated type #:%s{Name.text name} — %s{listed}."

        for (name, count) in given |> List.countBy fst do
            if count > 1 then
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: #:%s{Name.text name} is pinned %d{count} times in this dyn type, and an associated type has one binding."

        // In declaration order, matching `TraitInfo` and generated C# interface
        // type parameter order.
        let ordered =
            info.AssociatedTypes
            |> List.map (fun assocName ->
                match given |> List.tryFind (fun (n, _) -> n = assocName) with
                | Some(_, t) -> resolveWith checkNames registry t
                | None ->
                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: the associated type #:%s{Name.text assocName} of '%s{Name.text traitName}' is not pinned. A dyn type pins every one of them, because the box hides the type that would otherwise answer them — %s{listed}.")

        TCon(Name.ofString(Naming.dynTypeName (Name.text traitName) (info.AssociatedTypes |> List.map Name.text)), ordered)
    // `(%f int)` — a type variable applied to arguments. `HMType` has no case
    // for this and deliberately never will: giving the unifier one makes it
    // higher-order. Only an inline trait's own constructor variable may be
    // written applied, and `resolveTemplate` reads those, not this function.
    //
    // Falling through to the general case turned it into a type constructor
    // literally named `'f`, which then failed much later with a confusing
    // complaint about a missing implementation for a type nobody wrote.
    // An arrow spelled with an effect this compiler does not know.
    //
    // Only reachable from module metadata written by a *newer* compiler —
    // `serializeHMType` writes `(-bjo-> ...)` for an `EAsync` arrow, and there
    // is no source syntax for one yet. Without this the name falls through to
    // the general case and becomes a type constructor literally called
    // `-bjo->`, which then fails somewhere else entirely, complaining about a
    // missing implementation for a type nobody wrote.
    | TApp(name, _, r) when (Name.text name).EndsWith "->" && Name.text name <> "->" ->
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: the arrow %s{Name.text name} carries an effect this compiler does not understand. The module was compiled by a newer Bjolang; rebuild it, or upgrade."

    | TApp(name, _, r) when (Name.text name).StartsWith "'" ->
        failwithf
            $"Kind Error at %s{Lexer.formatPos r}: the type variable %%%s{(Name.text name).TrimStart('\'')} is applied to arguments here. Bjolang has no higher-kinded type variables: only the constructor variable of an inline trait may be written applied, and only inside that trait's own signatures. A function cannot be generic over a type constructor."

    | TApp(name, args, appRange) ->
        Diagnostics.refuseAmbiguous Diagnostics.TypeName appRange (Name.text name)
        let name = originalTypeName registry name
        let resolvedArgs = args |> List.map (resolveWith checkNames registry)
        DotNetInterop.checkNameableAnnotation appRange (Name.text name) resolvedArgs.Length
        match Map.tryFind name registry.Aliases with
        | Some (typeParams, t) ->
            if typeParams.Length <> resolvedArgs.Length then
                // Use showTypeName to format the internal name (e.g. BjoMod.std.prelude__Map)
                // back into the user-facing name (e.g. Map).
                failwithf
                    $"Type Error at %s{Lexer.formatPos appRange}: the type alias {Naming.showTypeName (Name.text name)} expects {typeParams.Length} arguments, but got {resolvedArgs.Length}"
            let normalizeParam (p: Name) = if (Name.text p).StartsWith("'") then p else Name.ofString("'" + Name.text p)
            let subst = List.zip (typeParams |> List.map normalizeParam) resolvedArgs |> Map.ofList
            substTypeVars subst t
        | None ->
            if checkNames && not (typeNameKnown registry name) then unknownType registry appRange name
            TCon(name, resolvedArgs)

let resolveTypeAnnotation (registry: TraitRegistry) (ptype: FType) : HMType = resolveWith true registry ptype

/// The same, before the types of the group it is in are registered: a forward
/// declaration's guess, which the declaration's own check replaces.
let resolveTypeAnnotationEarly (registry: TraitRegistry) (ptype: FType) : HMType =
    resolveWith false registry ptype

// ---------------------------------------------------------------------------
// Spelling a type back as a surface type
// ---------------------------------------------------------------------------

let private traverse (f: 'a -> 'b option) (xs: 'a list) : 'b list option =
    let rec go acc rest =
        match rest with
        | [] -> Some(List.rev acc)
        | x :: tail ->
            match f x with
            | Some y -> go (y :: acc) tail
            | None -> None

    go [] xs

/// The inverse of `resolveTypeAnnotation`.
///
/// - A type variable is spelled only when `variables` is set. A copy's
///   signature (`Monomorphise`) must be ground. A body spliced into a generic
///   caller (`TraitInline`) names the caller's type variables.
/// - A type that is not known yet (`TMeta`) is never spelled.
let rec hmToFType (variables: bool) (r: Range) (t: HMType) : FType option =
    let go = hmToFType variables r

    match t with
    | TCon(name, []) -> Some(TName(name, r))
    | TCon(name, args) -> traverse go args |> Option.map (fun a -> TApp(name, a, r))
    | TTuple args -> traverse go args |> Option.map (fun a -> TApp(Name.ofString "Tuple", a, r))
    | TFun(args, ret, eff) ->
        let head =
            match groundEffect eff with
            | ESync -> Some "->"
            | EAsync -> Some "-bjo->"
            | _ -> None

        match head, traverse go (args @ [ ret ]) with
        | Some h, Some parts -> Some(TApp(Name.ofString h, parts, r))
        | _ -> None
    | TAssoc(traitName, assocName, implementor) ->
        go implementor
        |> Option.map (fun i -> TApp(Name.ofString "assoc", [ TName(traitName, r); TName(assocName, r); i ], r))
    | TNum(carrier, unit) ->
        go carrier
        |> Option.map (fun c -> TApp(Name.ofString "units", c :: (Units.toMetadataParts unit |> List.map (fun p -> TName(Name.ofString p, r))), r))
    | TVar n when variables -> Some(TName(n, r))
    | TVar _
    | TMeta _ -> None

/// `t` as a surface type, or `None` if it cannot be spelled as one faithfully.
/// `variables` is as for `hmToFType`.
///
/// The result is checked: it is resolved again and compared with `t`. A type
/// constructor whose name is also an alias key, a primitive under a second
/// spelling, and the internal name of a `dyn` type, which is not surface
/// syntax, all resolve to a different type. Each of them gives `None`.
let spellType (registry: TraitRegistry) (variables: bool) (r: Range) (t: HMType) : FType option =
    // An arrow's effect may be a solved cell, and `hmToFType` writes the arrow
    // head the cell resolved to. The comparison below is between a type that
    // has been through the parser and one that has not, so both sides are put
    // in the same terms first.
    let rec settle (t: HMType) =
        match t with
        | TCon(n, args) -> TCon(n, List.map settle args)
        | TFun(args, ret, eff) -> TFun(List.map settle args, settle ret, groundEffect eff)
        | TTuple args -> TTuple(List.map settle args)
        | TAssoc(traitName, assocName, implementor) -> TAssoc(traitName, assocName, settle implementor)
        | other -> other

    // `prune` raises when an associated type is projected out of a type with
    // no implementation. That gives `None`, not a failure.
    match (try Some(settle (prune registry t)) with _ -> None) with
    | None -> None
    | Some pruned ->

    match hmToFType variables r pruned with
    | Some ft when (try settle (resolveTypeAnnotation registry ft) = pruned with _ -> false) -> Some ft
    | _ -> None


// ---------------------------------------------------------------------------
// Inline-trait signature templates
// ---------------------------------------------------------------------------

let rec private hmToTpl (t: HMType) : TplType =
    match t with
    | TCon(n, args) -> TplCon(n, List.map hmToTpl args)
    | TVar n -> TplVar n
    | TFun(args, ret, eff) -> TplFun(List.map hmToTpl args, hmToTpl ret, eff)
    | TTuple ts -> TplTuple(List.map hmToTpl ts)
    | other ->
        failwithf $"Type error: %s{DotNetInterop.showType other} may not appear in an inline trait's signature"

/// Reads a trait signature that mentions the implementor *applied*.
///
/// The result is a `TplType`, never an `HMType`: `m` occurs at two different
/// argument lists in `bind`, and giving the unifier a case for that would make
/// it higher-order. Instantiation at an impl (see `instantiateTemplate`)
/// eliminates the hole and hands inference an ordinary first-order type.
let rec resolveTemplate (registry: TraitRegistry) (holeVar: Name) (ftype: FType) : TplType =
    let go = resolveTemplate registry holeVar
    let holeName = Name.ofString("'" + Name.text holeVar)

    match ftype with
    | TName(name, r) when name = holeName ->
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: the constructor variable %%%s{Name.text holeVar} must be written applied, as (%%%s{Name.text holeVar} ...)."
    | TName _ -> hmToTpl (resolveTypeAnnotation registry ftype)
    | TApp((Name.Is "->"), args, _) ->
        let resolved = args |> List.map go
        TplFun(List.take (resolved.Length - 1) resolved, List.last resolved, ESync)
    // A callback the method takes at either colour. Only a parameter reaches
    // here — `parseType` refuses `-?->` anywhere else — and the twin derived
    // from it is where the suspending one is answered.
    | TApp((Name.Is "-?->"), args, _) ->
        let resolved = args |> List.map go
        TplFun(List.take (resolved.Length - 1) resolved, List.last resolved, EPoly)
    // The derived twin's own parameters, read back from metadata.
    | TApp((Name.Is "-bjo->"), args, _) ->
        let resolved = args |> List.map go
        TplFun(List.take (resolved.Length - 1) resolved, List.last resolved, EAsync)
    | TArrow(mandatory, keywords, restOpt, ret, colour, r) ->
        // An *inline* trait, specifically. An interface trait's method may be
        // declared `-bjo->`: it has a dictionary, so the colour has an emitted
        // interface slot to live in and a dispatched call can read it before it
        // knows which implementation it reached. An inline trait has neither —
        // its methods are spliced at the call site — so there is nowhere to put
        // the claim and nothing that would check it.
        if colour <> Ordinary then
            failwithf
                $"Type Error at %s{Lexer.formatPos r}: an inline trait's methods cannot be bjoroutines. An inline trait is spliced rather than dispatched, so it has no interface for the colour to be declared in. A trait over a plain implementor — one that does not apply it, like (Iterable %%s) — may declare a method -bjo->."
        if not keywords.IsEmpty || restOpt.IsSome then
            failwithf
                $"Type Error at %s{Lexer.formatPos r}: an inline trait's methods may not take keyword or rest parameters."
        TplFun(mandatory |> List.map go, go ret, ESync)
    | TApp((Name.Is "Tuple"), args, _) -> TplTuple(args |> List.map go)
    | TApp(name, args, _) when name = holeName -> TplHole(args |> List.map go)
    | TApp(name, args, r) when (Name.text name).StartsWith "'" ->
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: only the trait's own constructor variable may be applied in a signature; %s{Name.text name} is an ordinary type variable."
    | TApp(name, args, _) ->
        match Map.tryFind name registry.Aliases with
        | Some _ ->
            // An alias may expand into anything, including something that hides
            // the hole. Resolving it as an ordinary type is only sound when no
            // argument mentions the hole.
            hmToTpl (resolveTypeAnnotation registry ftype)
        | None -> TplCon(name, args |> List.map go)

/// Instantiates a template for one call site: every ordinary type variable
/// becomes a fresh meta, and every *occurrence* of the hole becomes a meta of
/// its own together with the arguments it was applied to.
///
/// The hole metas are shared with the surrounding expression, which is the whole
/// point: the call node is fully typed immediately, with the constructor still
/// unknown, and whatever later pins one of them — an argument, an enclosing
/// `bind`, a declared return type — pins the constructor.
let instantiateTemplateFresh (tpl: TplType) : HMType * (HMType * HMType list) list =
    let varMap = System.Collections.Generic.Dictionary<Name, HMType>()
    let holes = ResizeArray<HMType * HMType list>()

    // One cell for every `EPoly` in the template, as `instantiate` makes one
    // for every `EPoly` in a scheme. An `EPoly` left standing reaches `unify`,
    // which refuses it: it is a quantified variable and this is what removes it.
    let mutable polyCell: Effect option = None

    let effectFor eff =
        match eff with
        | EPoly ->
            match polyCell with
            | Some cell -> cell
            | None ->
                let cell = freshEffect ()
                polyCell <- Some cell
                cell
        | other -> other

    let rec go t =
        match t with
        | TplVar n ->
            match varMap.TryGetValue n with
            | true, m -> m
            | _ ->
                let m = freshMeta ()
                varMap[n] <- m
                m
        | TplCon(n, args) -> TCon(n, List.map go args)
        | TplFun(args, ret, eff) -> TFun(List.map go args, go ret, effectFor eff)
        | TplTuple ts -> TTuple(List.map go ts)
        | TplHole args ->
            let argTypes = List.map go args
            let m = freshMeta ()
            holes.Add(m, argTypes)
            m

    let t = go tpl
    t, List.ofSeq holes

// ---------------------------------------------------------------------------
// Deferred trait resolution
// ---------------------------------------------------------------------------

/// Every type name a declaration mentions, resolved to the name it stands for.
///
/// The declaration itself outlives inference: the code generator emits a field
/// or a payload by the name written in it, and the metadata publishes it as
/// source text. Both read those names literally, so a payload written as the
/// bare `Crate` becomes `kitchen__Crate` here — where the table that knows
/// which `Crate` is meant is still at hand. Type variables are left alone.
let rec internal qualifyFTypeNames (registry: TraitRegistry) (ftype: FType) : FType =
    let qualify (n: Name) = if (Name.text n).StartsWith "'" then n else originalTypeName registry n
    let go = qualifyFTypeNames registry

    match ftype with
    | TName(n, r) -> TName(qualify n, r)
    // A trait is named by its own table, and an `assoc`'s item is the
    // trait's, not a type.
    | TApp((Name.Is "assoc"), [ TName(tr, trRange); item; implType ], r) ->
        TApp(Name.ofString "assoc", [ TName(originalTraitName registry tr, trRange); item; go implType ], r)
    | TApp((Name.Is "dyn"), TName(tr, trRange) :: items, r) ->
        TApp(Name.ofString "dyn", TName(originalTraitName registry tr, trRange) :: List.map go items, r)
    | TApp(n, args, r) -> TApp(qualify n, List.map go args, r)
    | TArrow(mandatory, keywords, restOpt, ret, colour, r) ->
        TArrow(
            List.map go mandatory,
            keywords |> List.map (fun (k, t) -> k, go t),
            Option.map go restOpt,
            go ret,
            colour,
            r
        )

