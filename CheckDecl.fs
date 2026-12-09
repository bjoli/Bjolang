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

module Bjolang.CheckDecl

open Bjolang.Lexer
open Bjolang.Ast
open Bjolang.TypedAST
open Bjolang.Unification
open Bjolang.TypeEnv
open Bjolang.Annotations
open Bjolang.Traits
open Bjolang.ForeignTyping
open Bjolang.InferExpr

/// Registers a `type` or `type-rec` group, and hands back the declarations as
/// everything downstream will see them: named by their keys.
///
/// A declared type's identity is the module that declared it plus its name
/// (`Naming.typeKey`), so two modules may each declare a `Banana` and mean two
/// types. Nothing else has to change to make that work — `Implementations`,
/// `Unions`, `InlineMethods` and the impl class C# is emitted as are all keyed
/// on a type's *name* (with its arguments, for an implementation at some), and
/// the name is now unique.
///
/// The bare name is what source goes on writing, here and in anything that
/// imports this module plainly. It is filed as a spelling in the table an
/// import modifier's type spellings go in, which `originalTypeName` resolves
/// before any registry is consulted.
/// The members a C# record declares or inherits, which a positional field
/// of the same name collides with (CS8866, CS0102).
let private recordMemberNames =
    Set.ofList
        [ "ToString"; "Equals"; "GetHashCode"; "GetType"; "MemberwiseClone"
          "Deconstruct"; "EqualityContract"; "PrintMembers" ]

/// Takes an imported type's spelling of `alias` out of `TypeSpellings`, and an
/// imported constructor's out of `ImportAliases`, for an `import/class` alias
/// of that name.
///
/// A type name this module defines wins over an imported one (rule 1 of
/// MODULES.org). A `type` declaration wins because `registerTypeDefs` files
/// its own spelling over the import's. An `import/class` alias goes in
/// `Aliases`, and `originalTypeName` reads `TypeSpellings` first, so the
/// import's spelling turned the alias's name into the imported type's key.
/// Then an `(import/class (Url (: System.Uri ...)))` in a module that imported
/// a `Url` type made every `Url` in the module mean the imported type.
///
/// A record's constructor has the record's name, and goes with it. A spelling
/// of this module's own type is left: that is a clash of two declarations, not
/// an import that a declaration shadows.
let private dropImportedTypeSpelling (currentModule: string) (alias: Name) (registry: TraitRegistry) =
    // A key this module made, of a type or of a case, has its prefix.
    let imported (a: ImportAlias) = Naming.bareTypeName currentModule (Name.text a.OriginalName) = Name.text a.OriginalName

    let types =
        match Map.tryFind alias registry.TypeSpellings with
        | Some a when imported a -> Map.remove alias registry.TypeSpellings
        | _ -> registry.TypeSpellings

    let values =
        match Map.tryFind alias registry.ImportAliases with
        | Some a when a.Kind = AliasConstructor && imported a -> Map.remove alias registry.ImportAliases
        | _ -> registry.ImportAliases

    let cases =
        match Map.tryFind alias registry.CaseSpellings with
        | Some keys ->
            match keys |> List.filter (fun k -> Naming.bareTypeName currentModule (Name.text k) <> Name.text k) with
            | [] -> Map.remove alias registry.CaseSpellings
            | own -> Map.add alias own registry.CaseSpellings
        | None -> registry.CaseSpellings

    { registry with
        TypeSpellings = types
        ImportAliases = values
        CaseSpellings = cases }

/// A module's declarations with each trait it declares named by its key
/// (`Naming.traitKey`), and the bare names of the trait and of its methods as
/// spellings of their keys: `(bare, key, kind)`.
///
/// The method names inside the declaration stay bare: a trait's signatures,
/// templates and defaults are keyed by method name within the trait, and an
/// impl names its methods the same way. The key of a method is what the
/// module binds and dispatches on.
///
/// A declaration read back from a `.dll` is keyed already, and gets no
/// spellings here: the import edges give the importer those.
let private keyTraits (moduleName: string) (decls: Decl list) : (Name * Name * AliasKind) list * Decl list =
    let spellings =
        decls
        |> List.collect (function
            | DTrait(name, _, _, _, signatures, _, _, _, _) when Naming.traitKey moduleName (Name.text name) <> Name.text name ->
                let key = Naming.traitKey moduleName (Name.text name)

                (name, Name.ofString key, AliasTrait)
                :: (signatures |> List.map (fun (m, _, _) -> m, Name.ofString(Naming.traitMethodKey key (Name.text m)), AliasMethod))
            | _ -> [])

    let keyed =
        decls
        |> List.map (function
            | DTrait(name, implementorVar, holeArity, assocTypes, signatures, defaults, clrSpec, supers, r) ->
                DTrait(Name.ofString(Naming.traitKey moduleName (Name.text name)), implementorVar, holeArity, assocTypes, signatures, defaults, clrSpec, supers, r)
            | d -> d)

    spellings, keyed

/// Registers the rules of a grammar, after its types.
///
/// The types are already registered: `DeclParser` puts them in a `DTypeRec`
/// before the `DGrammar`, and module metadata publishes them as ordinary
/// declarations. Here each item's type is resolved as a case payload is, and
/// each case name is keyed as `registerTypeDefs` keys it.
let registerGrammar (g: Grammar) (env: Env) : Env =
    let key (name: Name) = Name.ofString(Naming.typeKey env.CurrentModule (Name.text name))

    let resolve (t: FType) =
        resolveTypeAnnotation env.Registry (qualifyFTypeNames env.Registry (Grammar.applyProductions g t))

    // `production` is the key of the production an item is in: an `:or` is
    // always a whole production, and its alternatives are that union's cases.
    let rec item (production: Name) (i: GItem) : GrammarItem =
        let item = item production

        match i with
        | GType(t, _) -> GrType(resolve t)
        | GSpliceOnly(t, _) -> GrSpliceOnly(resolve t)
        | GKeyword(kw, _) -> GrKeyword kw
        | GList(kw, elements, _) -> GrList(kw, List.map (element production) elements)
        | GVec(elements, _) -> GrVec(List.map (element production) elements)
        | GOpt(inner, _) -> GrOpt(item inner)
        | GOr(alternatives, _) ->
            GrOr(alternatives |> List.map (fun (case, i, _) -> Name.ofString(Naming.caseKey env.CurrentModule (Name.text production) (Name.text case)), item i))
        | GEach(fields, _) -> GrEach(fields |> List.map (fun (name, i, _) -> name, item i))
        | GChecked(_, _, _, r) -> failwithf $"internal: a checked item at %s{Lexer.formatPos r} outside its production"

    and element (production: Name) (e: GElem) : GrammarElement =
        { Label = e.Label
          Item = item production e.Item
          Rep = e.Rep
          Range = e.Range }

    let typeParams = g.TypeArgs |> List.map (fun a -> if (Name.text a).StartsWith "'" then a else Name.ofString("'" + Name.text a))

    let productions =
        g.Productions
        |> List.map (fun p ->
            let production = key p.Name
            let item = item production

            let shape =
                match Grammar.shapeOf p with
                | Grammar.ShapeUnion alternatives ->
                    GsUnion(
                        alternatives
                        |> List.map (fun (case, i, _) -> Name.ofString(Naming.caseKey env.CurrentModule (Name.text production) (Name.text case)), item i)
                    )
                | Grammar.ShapeAlias i -> GsAlias(item i)
                | Grammar.ShapeNested i -> GsNested(item i)
                | Grammar.ShapeEach fields ->
                    GsSequence
                        [ { Label = None
                            Item = GrEach(fields |> List.map (fun (name, i, _) -> name, item i))
                            Rep = GOne
                            Range = p.Range } ]
                | Grammar.ShapeSequence elements -> GsSequence(List.map (element production) elements)
                // In the module that declares the grammar the check is the
                // name source wrote. Read back from metadata it is the
                // check's module and name, and an importer has the function
                // bound under its qualified reference: the module publishes it
                // implicitly for this.
                | Grammar.ShapeChecked(t, f, m) ->
                    let home = m |> Option.defaultValue env.CurrentModule
                    let reference = if g.RulesOnly then Name.ofString(Naming.qualifiedBinding home (Name.text f)) else f
                    GsChecked(resolve t, reference, home)

            key p.Name,
            { Name = Name.ofString(Naming.bareTypeName env.CurrentModule (Name.text p.Name))
              Grammar = Name.ofString(Naming.bareTypeName env.CurrentModule (Name.text g.Name))
              TypeParams = typeParams
              Shape = shape
              Range = p.Range })

    { env with
        Registry =
            { env.Registry with
                Grammars = productions |> List.fold (fun acc (k, p) -> Map.add k p acc) env.Registry.Grammars } }

let registerTypeDefs (isRec: bool) (typeDefs: TypeDef list) (env: Env) : Env * TypeDef list =
    let key (name: Name) = Name.ofString(Naming.typeKey env.CurrentModule (Name.text name))
    let caseKeyOf (unionName: Name) (caseName: Name) = Name.ofString(Naming.caseKey env.CurrentModule (Name.text (key unionName)) (Name.text caseName))

    let withSpellingOf (keyed: Name) (kind: AliasKind) (name: Name) (registry: TraitRegistry) =
        if keyed = name then
            registry
        else
            addSpelling
                name
                { OriginModule = env.CurrentModule
                  OriginalName = keyed
                  Kind = kind
                  IsMethod = false
                  IsMutable = false }
                registry

    let withSpelling (kind: AliasKind) (name: Name) (registry: TraitRegistry) =
        withSpellingOf (key name) kind name registry

    // The whole group's type names before any of its bodies: a `type-rec` names
    // its siblings, and a payload written with a bare name has to reach the
    // sibling's key rather than a same-named type declared elsewhere. A record
    // and a newtype are constructed by their name, so it is a constructor's
    // spelling too.
    let preRegistry =
        typeDefs
        |> List.fold
            (fun (reg: TraitRegistry) td ->
                let reg = withSpelling AliasType td.Name { reg with LocalTypes = Set.add (key td.Name) reg.LocalTypes }

                match td.Kind with
                | Record _
                | Newtype _ -> withSpelling AliasConstructor td.Name reg
                | Union _
                | Alias _ -> reg)
            env.Registry

    let mutable finalRegistry = preRegistry
    let mutable finalBindings = env.Bindings
    let keyedDefs = ResizeArray<TypeDef>()

    // A record and a newtype are built by their name, as a case is, so within
    // one module a case may not have the name of either: the two constructors
    // would be one binding. Checked by bare name against this group and against
    // what earlier `type` forms of the module registered.
    let constructorTypeNamed (name: Name) =
        typeDefs
        |> List.tryPick (fun other ->
            match other.Kind with
            | Record _ when other.Name = name -> Some "record"
            | Newtype _ when other.Name = name -> Some "newtype"
            | _ -> None)
        |> Option.orElse (if Map.containsKey (key name) finalRegistry.Records then Some "record" else None)
        |> Option.orElse (if Map.containsKey (key name) finalRegistry.Newtypes then Some "newtype" else None)

    // Precompute bare case name -> union key for unions declared in this module
    // only when a record or newtype needs to check for collisions.
    let ownUnionCases =
        lazy
            let tbl = System.Collections.Generic.Dictionary<Name, Name>()
            let modPrefix = Naming.typeKey env.CurrentModule ""

            // A bare case name two unions share goes to the union whose key
            // sorts first by text, whatever order the map iterates in.
            for KeyValue(unionKey, union) in finalRegistry.Unions do
                if
                    env.CurrentModule = ""
                    || (Name.text unionKey).StartsWith(modPrefix, System.StringComparison.Ordinal)
                then
                    if key (Name.ofString(Naming.bareTypeName env.CurrentModule (Name.text unionKey))) = unionKey then
                        let _, cases = union

                        for c, _ in cases do
                            let bare = Name.ofString(Naming.bareTypeName env.CurrentModule (Name.text c))
                            match tbl.TryGetValue bare with
                            | true, other when System.String.CompareOrdinal(Name.text other, Name.text unionKey) <= 0 -> ()
                            | _ -> tbl[bare] <- unionKey

            tbl

    let unionWithCaseNamed (name: Name) =
        match ownUnionCases.Value.TryGetValue name with
        | true, unionKey -> Some unionKey
        | false, _ -> None

    let refuseCaseNamedLikeType (caseName: Name) (unionName: Name) (kind: string) (r: Range) =
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: the case %s{Name.text caseName} of %s{Name.text unionName} has the name of the %s{kind} %s{Name.text caseName}, declared in the same module. A %s{kind} is built by its name, as a case is, so the two would be one constructor. Rename one of them, or move one to a module of its own."

    for td in typeDefs do
        match td.Kind with
        | Union cases ->
            for case in cases do
                match case with
                | SimpleCase(n, r)
                | DataCase(n, _, r) ->
                    match constructorTypeNamed n with
                    | Some kind -> refuseCaseNamedLikeType n td.Name kind r
                    | None -> ()
        | Record _
        | Newtype _ ->
            match unionWithCaseNamed td.Name with
            | Some unionKey ->
                let kind = (match td.Kind with Record _ -> "record" | _ -> "newtype")
                refuseCaseNamedLikeType td.Name (Name.ofString(Naming.bareTypeName env.CurrentModule (Name.text unionKey))) kind td.Range
            | None -> ()
        | Alias _ -> ()

    for td in typeDefs do
        // Names the C# a type becomes already has. A record is a C# record,
        // which has these members, and a case is a class nested in its union's.
        match td.Kind with
        | Record(fields, _) ->
            for f in fields do
                if Set.contains (Name.text f.Name) recordMemberNames then
                    failwithf
                        $"Type Error at %s{Lexer.formatPos td.Range}: the record %s{Name.text td.Name} has a field called %s{Name.text f.Name}, which is the name of a member every .NET record has. Call it something else."
        | Union cases ->
            for case in cases do
                match case with
                | SimpleCase(n, r)
                | DataCase(n, _, r) when n = td.Name ->
                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: the case %s{Name.text n} has the name of its type, which is a class its cases are nested in, and .NET does not let a member share it. Rename the case or the type."
                | _ -> ()
        | Alias _
        | Newtype _ -> ()

        // A constructor follows its type, in expression and in pattern
        // position alike, so its bare name is a spelling in exactly the same
        // sense. Registered before the payloads are resolved, because a case
        // may carry a value of the union it belongs to.
        match td.Kind with
        | Union cases ->
            for case in cases do
                let caseName =
                    match case with
                    | SimpleCase(n, _) -> n
                    | DataCase(n, _, _) -> n

                finalRegistry <- withSpellingOf (caseKeyOf td.Name caseName) AliasConstructor caseName finalRegistry
        | _ -> ()

        let name = key td.Name

        let keyedKind =
            match td.Kind with
            | Alias ftype -> Alias(qualifyFTypeNames finalRegistry ftype)
            | Newtype ftype -> Newtype(qualifyFTypeNames finalRegistry ftype)
            | Record(fields, isStruct) ->
                Record(fields |> List.map (fun f -> { f with Type = qualifyFTypeNames finalRegistry f.Type }), isStruct)
            | Union cases ->
                cases
                |> List.map (function
                    | SimpleCase(n, r) -> SimpleCase(caseKeyOf td.Name n, r)
                    | DataCase(n, types, r) ->
                        DataCase(caseKeyOf td.Name n, types |> List.map (qualifyFTypeNames finalRegistry), r))
                |> Union

        let td = { td with Name = name; Kind = keyedKind }
        keyedDefs.Add td

        let tArgs = td.TypeArgs |> List.map (fun a -> if (Name.text a).StartsWith("'") then a else Name.ofString("'" + Name.text a))
        let hmArgs = tArgs |> List.map TVar
        let parentType = TCon(td.Name, hmArgs)

        // A unit variable in a declared type has nothing to bind it. A type's
        // parameters are types: building or reading a value replaces them, and
        // leaves a unit variable as written, so no value could match it.
        let rejectUnitVariable (part: string) (t: HMType) (r: Range) =
            match unitVarsOf t with
            | [] -> ()
            | v :: _ ->
                let bare = Naming.bareTypeName env.CurrentModule (Name.text td.Name)
                let shown = DotNetInterop.showType t

                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: %s{part} has the type %s{shown}, and its unit %%%s{(Name.text v).TrimStart '\''} is a variable. The parameters of a type are types, not units. Make the whole number type the parameter instead: declare (%s{bare} %%a), write %%a in place of %s{shown}, and write (%s{bare} (double m)) where the type is used."

        match td.Kind with
        | Alias ftype ->
            let resolved = resolveTypeAnnotation finalRegistry ftype
            rejectUnitVariable $"the alias %s{Naming.bareTypeName env.CurrentModule (Name.text td.Name)}" resolved td.Range
            finalRegistry <- { finalRegistry with Aliases = Map.add td.Name (tArgs, resolved) finalRegistry.Aliases }
        | Newtype ftype ->
            // The constructor has the type's name and takes one argument, the
            // value as it is at run time: `(Banana 3)`.
            let underlying = resolveTypeAnnotation finalRegistry ftype
            rejectUnitVariable $"the newtype %s{Naming.bareTypeName env.CurrentModule (Name.text td.Name)}" underlying td.Range
            finalRegistry <- { finalRegistry with Newtypes = Map.add td.Name (tArgs, underlying) finalRegistry.Newtypes }
            DotNetInterop.newtypeKeys.TryAdd(td.Name, ()) |> ignore

            finalBindings <-
                NameMap.add td.Name { Scheme = Scheme(tArgs, [], tfun [ underlying ] parentType); IsMutable = false } finalBindings
        | Record(fields, _) ->
            let resolvedFields = fields |> List.map (fun f -> f.Name, resolveTypeAnnotation finalRegistry f.Type)

            for (fName, fType) in resolvedFields do
                rejectUnitVariable
                    $"the field '%s{Name.text fName}' of %s{Naming.bareTypeName env.CurrentModule (Name.text td.Name)}"
                    fType
                    td.Range

            finalRegistry <- { finalRegistry with Records = Map.add td.Name (tArgs, resolvedFields) finalRegistry.Records }

            // Only for a record that has one, so that `Map.tryFind` answering
            // `None` means "nothing here is mutable" rather than "not a record".
            match fields |> List.filter (fun f -> f.Mutable) |> List.map (fun f -> f.Name) with
            | [] -> ()
            | mutableNames ->
                finalRegistry <-
                    { finalRegistry with
                        MutableRecordFields = Map.add td.Name mutableNames finalRegistry.MutableRecordFields }
            // A type is registered once for each module whose interface
            // names it, so it can already be an owner. It is one owner, not
            // two: two would make the field look ambiguous.
            for (fName, _) in resolvedFields do
                let owners =
                    Map.tryFind fName finalRegistry.RecordFields |> Option.defaultValue []

                if not (List.contains td.Name owners) then
                    finalRegistry <-
                        { finalRegistry with
                            RecordFields = Map.add fName (owners @ [ td.Name ]) finalRegistry.RecordFields }
        | Union cases ->
            // The cases with their payloads, which code generation and the
            // exhaustiveness check read: the constructor bindings give each
            // constructor's type, and not which cases a union has.
            let mutable caseTable = []

            for case in cases do
                let caseName, resolvedArgs, caseRange =
                    match case with
                    | SimpleCase(n, cr) -> n, [], cr
                    | DataCase(n, types, cr) -> n, types |> List.map (resolveTypeAnnotation finalRegistry), cr

                for argType in resolvedArgs do
                    rejectUnitVariable
                        $"the case %s{Naming.bareTypeName env.CurrentModule (Name.text caseName)} of %s{Naming.bareTypeName env.CurrentModule (Name.text td.Name)}"
                        argType
                        caseRange

                // A case's key carries its union, so a case of another union
                // never collides here, in this module or another.
                if caseTable |> List.exists (fun (c, _) -> c = caseName) then
                    failwithf
                        $"Type Error at %s{Lexer.formatPos caseRange}: %s{Naming.showTypeName (Name.text td.Name)} lists the case %s{Naming.bareTypeName env.CurrentModule (Name.text caseName)} twice. Remove one of them."

                let schemeArgs = tArgs
                let consScheme =
                    if resolvedArgs.IsEmpty then
                        Scheme(schemeArgs, [], parentType)
                    else
                        Scheme(schemeArgs, [], tfun resolvedArgs parentType)
                finalBindings <- NameMap.add caseName { Scheme = consScheme; IsMutable = false } finalBindings
                caseTable <- caseTable @ [ (caseName, resolvedArgs) ]

            finalRegistry <- { finalRegistry with Unions = Map.add td.Name (tArgs, caseTable) finalRegistry.Unions }

        // An `#:opaque` type is registered in full wherever it is read, so that
        // the bodies its module published check where they are spliced. What
        // may *use* the representation is its scope, which is the declaring
        // module's code: `env.CurrentModule` is that module here, whether this
        // is its own compilation or an importer reading its metadata.
        if td.IsOpaque then
            let caseKeys =
                match td.Kind with
                | Union cases ->
                    cases
                    |> List.map (function
                        | SimpleCase(n, _)
                        | DataCase(n, _, _) -> n)
                // A newtype's one constructor is its name.
                | Newtype _ -> [ td.Name ]
                | _ -> []

            finalRegistry <-
                { finalRegistry with
                    OpaqueTypes = Map.add td.Name [ ScopeModule env.CurrentModule ] finalRegistry.OpaqueTypes
                    OpaqueCases =
                        caseKeys |> List.fold (fun acc c -> Map.add c td.Name acc) finalRegistry.OpaqueCases }

        // `#:carries (T ...)`: each a .NET exception type. `parseTypeDef`
        // rejects it on an alias.
        if not td.Carries.IsEmpty then
            let where = Lexer.formatPos td.Range

            for name in td.Carries do
                let t = DotNetInterop.resolveType $" at %s{where}" name

                if not (typeof<System.Exception>.IsAssignableFrom t) then
                    failwithf
                        $"Type Error at %s{where}: '%s{name}' is named in #:carries but does not derive from System.Exception."

            finalRegistry <-
                { finalRegistry with
                    CarriedExceptions = Map.add td.Name td.Carries finalRegistry.CarriedExceptions }

    // A newtype is erased to what it wraps, so one that wraps itself, however
    // deep, would be erased forever: `(Newtype (List Foo))` for `Foo` has no
    // .NET type. Checked once the whole group is registered, for a `type-rec`
    // whose newtypes wrap each other.
    for td in keyedDefs do
        match td.Kind with
        | Newtype _ ->
            let rec reaches (seen: Set<Name>) (t: HMType) =
                match t with
                | TCon(n, args) ->
                    n = td.Name
                    || List.exists (reaches seen) args
                    || (not (Set.contains n seen)
                        && match Map.tryFind n finalRegistry.Newtypes with
                           | Some(_, inner) -> reaches (Set.add n seen) inner
                           | None -> false)
                | TFun(args, ret, _) -> List.exists (reaches seen) (ret :: args)
                | TTuple args -> List.exists (reaches seen) args
                | _ -> false

            let _, underlying = finalRegistry.Newtypes[td.Name]

            if reaches (Set.singleton td.Name) underlying then
                failwithf
                    $"Type Error at %s{Lexer.formatPos td.Range}: the newtype %s{Naming.showTypeName (Name.text td.Name)} contains itself. A newtype is what it wraps at run time, so one inside itself would have no end. Declare it as a Record or a Union, whose values are objects that may refer to one another."
        | _ -> ()

    { env with Registry = finalRegistry; Bindings = finalBindings }, List.ofSeq keyedDefs

/// What a `(: name ...)` said about a name, before the definition is read.
///
/// `Written` is the annotation as the source spelled it, kept beside the
/// resolved type because several checks ask about the *shape* that was written
/// — whether it had keyword or rest parameters, whether its arrow was painted
/// `-bjo->` — which the `HMType` no longer distinguishes. `None` for a name
/// whose signature was manufactured rather than written, which is `main`.
type Signature =
    { Type: HMType
      Written: FType option
      /// The `(where ...)`, each constraint at the variable it names, with
      /// the associated types it pins. The trait is its key.
      Constraints: TraitConstraint list }

/// How a declaration names its traits: by a spelling source wrote, which
/// `TraitSpellings` resolves, or by key, as an implementation the compiler
/// derives does (`DDerived`). A key is never resolved as a spelling: a
/// standard trait's key is its bare name, which a module may spell another
/// trait with.
type private TraitNaming =
    | Spelled
    | Keyed

/// Keeps an imported implementation of the trait `traitKey`, which is not
/// registered yet, until it is (`TraitRegistry.PendingImpls`).
let private deferImpl (traitKey: Name) (decl: Decl) (env: Env) : Env =
    let waiting = Map.tryFind traitKey env.Registry.PendingImpls |> Option.defaultValue []

    { env with
        Registry =
            { env.Registry with
                PendingImpls = Map.add traitKey (waiting @ [ decl ]) env.Registry.PendingImpls } }

/// The key of the trait `name` names at `r`.
let private traitKeyAt (naming: TraitNaming) (registry: TraitRegistry) (r: Range) (name: Name) : Name =
    match naming with
    | Keyed -> name
    | Spelled ->
        Diagnostics.refuseAmbiguous Diagnostics.TraitName r (Name.text name)
        originalTraitName registry name

/// A `(where ...)` of a signature, an imported binding or an implementation
/// as constraints, each trait named by its key. `name` says whose, for a
/// message: `'f'`, or "the implementation of 'Iterable'".
///
/// A pin names an associated type of its trait, once. That is checked here
/// when the trait is known; a trait not known yet is reported where the
/// constraint is used.
let private signatureConstraints
    (naming: TraitNaming)
    (registry: TraitRegistry)
    (resolve: FType -> HMType)
    (name: string)
    (cs: MemberConstraint list)
    : TraitConstraint list =
    cs
    |> List.map (fun c ->
        let key = traitKeyAt naming registry c.MCRange c.MCTrait

        match Map.tryFind key registry.Traits with
        | Some info ->
            for (pinName, _) in c.MCPins do
                if not (List.contains pinName info.AssociatedTypes) then
                    let listed =
                        match info.AssociatedTypes with
                        | [] -> "it has none"
                        | names -> "it has " + (names |> List.map (fun n -> "#:" + Name.text n) |> String.concat ", ")

                    failwithf
                        $"Type Error at %s{Lexer.formatPos c.MCRange}: '%s{Name.text c.MCTrait}' in the where clause of %s{name} has no associated type #:%s{Name.text pinName}; %s{listed}."

            for (pinName, _) in c.MCPins |> List.countBy fst |> List.filter (fun (_, n) -> n > 1) do
                failwithf
                    $"Type Error at %s{Lexer.formatPos c.MCRange}: #:%s{Name.text pinName} is pinned more than once in the where clause of %s{name}."
        // A trait not known yet is reported where the constraint is used. One
        // an import spells another way has a name here, and that is said now.
        | None ->
            let respelled =
                registry.TraitSpellings
                |> Map.tryPick (fun visible alias ->
                    if
                        visible <> c.MCTrait
                        && Naming.bareTraitName (Name.text alias.OriginalName) = Name.text c.MCTrait
                        && Map.containsKey alias.OriginalName registry.Traits
                    then
                        Some visible
                    else
                        None)

            match respelled with
            | Some visible ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos c.MCRange}: there is no trait named '%s{Name.text c.MCTrait}'. It is imported as '%s{Name.text visible}': the modifier that gave it that name replaces the bare one. Import the module without it as well to have both."
            | None -> ()

        { TraitName = key
          TargetType = TVar c.MCVar
          Pins = c.MCPins |> List.map (fun (n, t) -> n, resolve t) })
    // And what they imply, after them: see `withSuperclasses`.
    |> fun given ->
        let same (a: TraitConstraint) (b: TraitConstraint) = a.TraitName = b.TraitName && a.TargetType = b.TargetType

        given @ (withSuperclasses registry given |> List.filter (fun e -> not (List.exists (same e) given)))

/// An implementation's target. `Procedure` stands for every function type and
/// is read as `(Procedure %f)`, the variable being the function type, which is
/// how metadata writes it back.
let private resolveImplTarget (registry: TraitRegistry) (target: FType) : HMType =
    match target with
    | TName((Name.Is ProcedureCtor), _) -> TCon(Name.ofString ProcedureCtor, [ TVar (Name.ofString "'f") ])
    | TApp((Name.Is ProcedureCtor), [ functionType ], _) -> TCon(Name.ofString ProcedureCtor, [ resolveTypeAnnotation registry functionType ])
    | _ -> resolveTypeAnnotation registry target

/// Refuses an implementation of `traitName` for a target whose head key is
/// `typeKey`, where the module declares neither the trait nor the head.
///
/// The orphan rule. An implementation in the trait's module or the type's is
/// seen by every module that can name both, and a call at the type means the
/// same in all of them. One in a third module would be seen by that module's
/// importers alone, and a module that does not import it would take the
/// trait's blanket, or another module's implementation, at the same type.
///
/// A blanket has no head, so only the trait's module may write one. A tuple,
/// a type of the runtime and a .NET type are declared by no module, so only
/// the trait's module may implement a trait for one. The standard library is
/// excepted: its modules implement its traits for the .NET types each of them
/// imports, one module for each type.
///
/// A REPL session is one program written an entry at a time, so a trait or a
/// type of an earlier entry counts as the entry's own. Not for `Eq` and `Ord`:
/// materialization compiles their implementations into the type's class,
/// which is emitted with the entry that declares the type.
let private refuseOrphan (env: Env) (traitName: Name) (typeKey: Name) (r: Range) : unit =
    let sessionWide =
        Naming.isReplEntry env.CurrentModule && Name.text traitName <> "Eq" && Name.text traitName <> "Ord"

    let traitHere =
        match Map.tryFind traitName env.Registry.TraitOrigins with
        | Some m -> m = env.CurrentModule || (sessionWide && Naming.isReplEntry m)
        | None -> false

    // `typeKey` is idempotent on a key this module built, so equality is the
    // "declared here" test.
    let typeHere =
        Naming.isModuleKey (Name.text typeKey)
        && (Naming.typeKey env.CurrentModule (Name.text typeKey) = Name.text typeKey || (sessionWide && Naming.isReplEntry (Name.text typeKey)))

    if not (traitHere || typeHere || Naming.isStdModuleKey env.CurrentModule) then
        let shownTrait = Naming.showTraitName (Name.text traitName)

        if Name.text typeKey = BlanketCtor then
            failwithf
                $"Orphan Rule Violation at %s{Lexer.formatPos r}: a blanket implementation of '%s{shownTrait}' may only be written in the module that defines the trait. A blanket applies at every type that has no implementation of its own, so declaring one here would change what '%s{shownTrait}' means for modules that do not import this one."

        let why =
            if Naming.isModuleKey (Name.text typeKey) then
                $"'%s{Naming.showTypeName (Name.text typeKey)}' is declared in another module, so '%s{shownTrait}' cannot be implemented for it here"
            elif isTupleCtor typeKey then
                $"a tuple is declared by no module, so '%s{shownTrait}' cannot be implemented for it here"
            elif Name.text typeKey = ProcedureCtor then
                $"a function type is declared by no module, so '%s{shownTrait}' cannot be implemented for it here"
            else
                $"'%s{Naming.showTypeName (Name.text typeKey)}' is a .NET type, so '%s{shownTrait}' cannot be implemented for it here"

        failwithf
            $"Orphan Rule Violation at %s{Lexer.formatPos r}: %s{why}. An implementation is written in the module that declares its trait or the one that declares its type — in the REPL, in the same entry as the type — so that every module that can name both sees it. Otherwise declare a wrapper type, a newtype of your own, and implement '%s{shownTrait}' for that; #:via gives it what the type it wraps implements."

/// Refuses an implementation of `traitName` for `targetType`, whose head key is
/// `typeKey`, that overlaps one already in scope.
///
/// Implementations of one trait may not overlap: no type may be an
/// instance of two of them, or a call at that type would have two
/// meanings, and which one it got would depend on what the compiler knew
/// where the call was checked. `(List int)` beside `(List string)` is
/// two; `(List int)` beside `(List %a)` would be one type with two.
///
/// The impls in scope include the imported ones. `refuseOrphan` makes this
/// enough: of two modules that may each write an impl of a trait for a head,
/// one declares the trait and the other the type, so the later one imports
/// the earlier and sees its impl here.
let private refuseOverlap (env: Env) (traitName: Name) (typeKey: Name) (targetType: HMType) (r: Range) : unit =
    let implKeyOfTarget = (implKey targetType).Value

    let refuse (otherType: HMType) (otherKey: string) (why: string) =
        let where =
            match Map.tryFind (env.CurrentModule, traitName, otherKey) env.ImplSites with
            | Some(_, otherRange) -> $"at %s{Lexer.formatPos otherRange}"
            | None -> "imported"

        let what =
            if Name.text typeKey = BlanketCtor then
                "a blanket implementation"
            else
                $"an implementation for %s{(DotNetInterop.showTypesTogether [ otherType; targetType ])[0]}"

        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{Naming.showTraitName (Name.text traitName)}' already has %s{what}, %s{where}. %s{why}"

    // An implementation's head is registered before the module's bodies are
    // checked (`checkDeclGroup`), so the one being checked may be in scope
    // already. It is told by where it is written.
    let isThisOne (otherKey: string) =
        match Map.tryFind (env.CurrentModule, traitName, otherKey) env.ImplSites with
        | Some(_, otherRange) -> otherRange = r
        | None -> false

    if Name.text typeKey = BlanketCtor then
        match Map.tryFind (env.CurrentModule, traitName, implKeyOfTarget) env.ImplSites with
        | Some(otherType, _) when not (isThisOne implKeyOfTarget) ->
            refuse otherType implKeyOfTarget "A trait has one blanket implementation."
        | _ -> ()
    else
        for other in implsAtHead env.Registry traitName typeKey |> List.filter (fun o -> not (isThisOne o.Key)) do
            let otherType = fst (ChampMap.find (RegistryKey.impl traitName other.Key) env.Registry.Implementations)

            match patternsOverlap otherType targetType with
            | Some _ when other.Key = implKeyOfTarget -> refuse otherType other.Key "Remove one of them."
            | Some common ->
                let shown = DotNetInterop.showTypesTogether [ otherType; targetType; common ]

                refuse
                    otherType
                    other.Key
                    $"This one, for %s{shown[1]}, overlaps it: %s{shown[2]} is an instance of both, so a call at it would have two implementations to choose from. Implementations of one trait may not overlap. Make the two targets distinct, or wrap one of the types in a type of its own."
            | None -> ()

/// What a blanket implementation stands on: its trait's superclasses at the
/// implementor, and theirs in turn. The blanket of a trait that requires
/// `Written` may call `written`, and its dictionary is built from the `Written`
/// one of the type it is used at. No program writes these, and
/// `Traits.implTargetOf` still refuses a where clause on a blanket. The
/// evidence has a bottom: a superclass is declared before the trait, so each
/// demand is of an earlier trait, and the chain ends.
let private blanketConstraints (registry: TraitRegistry) (traitInfo: TraitInfo) (targetType: HMType) : TraitConstraint list =
    let implementor = Map.ofList [ Name.ofString("'" + Name.text traitInfo.ImplementorVar), targetType ]

    traitInfo.Superclasses
    |> List.map (fun s -> { s with TargetType = substTypeVars implementor s.TargetType })
    |> withSuperclasses registry

/// A trait's own `(where ...)`, as constraints at its implementor variable.
///
/// With `strict`, the rules are checked: each constraint is at the
/// implementor, pins nothing, and names a first-order trait that does not
/// require this one in turn; and an inline-only trait has none. Without, the
/// clause is only read, for the provisional registration that comes before
/// every trait of a group is known.
let private traitSuperclasses
    (registry: TraitRegistry)
    (traitName: Name)
    (implementorVar: Name)
    (holeArity: int)
    (supers: MemberConstraint list)
    (strict: bool)
    : TraitConstraint list =
    supers
    |> List.map (fun c ->
        let superName = originalTraitName registry c.MCTrait
        let constraintOn = { TraitName = superName; TargetType = TVar c.MCVar; Pins = [] }

        if strict then
            let refuse (why: string) =
                failwithf $"Type Error at %s{Lexer.formatPos c.MCRange}: '%s{Naming.showTraitName (Name.text traitName)}' cannot require '%s{Name.text c.MCTrait}': %s{why}"

            if holeArity > 0 then
                refuse "it applies its implementor, so it is inline-only, and an inline-only trait cannot require other traits."

            if c.MCVar <> Name.ofString("'" + Name.text implementorVar) then
                refuse $"a trait's where clause is about its implementor, %%%s{Name.text implementorVar}, and this names %%%s{(Name.text c.MCVar).TrimStart '\''}."

            if not c.MCPins.IsEmpty then
                refuse "a trait's where clause cannot pin associated types."

            if superName = traitName then
                refuse "a trait cannot require itself."

            // Only a trait declared before this one, or imported, is known
            // here. That is also what keeps the requirements free of cycles.
            match Map.tryFind superName registry.Traits with
            | None -> refuse "no trait of that name is declared before it. A trait can require only one declared earlier, or imported."
            | Some info when info.HoleArity > 0 -> refuse "it is inline-only, and only a first-order trait can be required."
            | Some _ -> ()

            if withSuperclasses registry [ constraintOn ] |> List.exists (fun s -> s.TraitName = traitName) then
                refuse $"it requires '%s{Naming.showTraitName (Name.text traitName)}' in turn, so neither could be implemented first."

        constraintOn)

/// The variables that only the pins of `cs` name, such as the `%c` of
/// `#:cursor %c`. A scheme quantifies them as it does its type's.
let private pinOnlyVars (registry: TraitRegistry) (vars: Name list) (cs: TraitConstraint list) : Name list =
    cs
    |> List.collect (fun c -> c.Pins |> List.collect (snd >> freeTVars registry))
    |> List.distinct
    |> List.filter (fun v -> not (List.contains v vars))

/// `body` with every type a pin speaks for written as the pinned type.
///
/// A pin is given only while its function's body is checked. Lowering and the
/// code generator read the body's types without it, and a projection left
/// standing there is spelled as a type parameter that the function no longer
/// has: the pinned one's place is taken by the pinned type. `prune` writes a
/// solved cell's answer back into the cell, so the cells reached here are
/// rewritten wherever else they are read; a type held directly by a node is
/// replaced.
let private applyPins (registry: TraitRegistry) (body: TypedExpr) : TypedExpr =
    let pinned (t: HMType) = prune registry t

    body
    |> TypeVisitor.mapExpr (fun e ->
        let node =
            match e.Node with
            | TIdent(n, tArgs) -> TIdent(n, List.map pinned tArgs)
            | TCast(x, t) -> TCast(x, pinned t)
            | TCaseCast(x, t, c) -> TCaseCast(x, pinned t, c)
            | TIsInst(x, t) -> TIsInst(x, pinned t)
            | TIsInstCase(x, t, c) -> TIsInstCase(x, pinned t, c)
            | TInterfaceCall(i, m, mt, d, args) -> TInterfaceCall(pinned i, m, pinned mt, d, args)
            | TDynPack(tn, hole, v) -> TDynPack(tn, pinned hole, v)
            | other -> other

        { e with Type = pinned e.Type; Node = node })

/// The signatures a declaration group has read so far.
///
/// Threaded through `checkDecl` rather than held in `Env`, because an entry
/// lives only until the definition it describes is checked: `checkDef` and
/// `checkDefun` remove their own on the way out.
type Sigs = Map<Name, Signature>

/// A function of a module with no signature, for a tool that offers to write
/// it: the definition, its name, and the signature that its body gives it, as
/// source writes one above a definition: `(: (-> int int))`.
type MissingSignature =
    { Range: Range
      Name: Name
      Signature: string }

/// Called with each module-level function that has no signature, with the
/// signature that its check inferred, when that can be written.
let observeMissingSignature = Compilation.Per<(MissingSignature -> unit) option>((fun () -> None))

/// The signature of a function, as source writes it with no name, from the
/// scheme that its check gave it. `None` when it cannot be written: a type
/// that is not decided, or a constraint that pins an associated type.
///
/// - The scheme's type is flat: the positional parameters, the keyword
///   parameters in the order of the definition, then the rest array.
let private writtenSignature (registry: TraitRegistry) (args: DefunArg list) (scheme: Scheme) : string option =
    let (Scheme(_, constraints, t)) = scheme

    match prune registry t with
    | TFun(parameters, result, _) ->
        let keywords =
            args
            |> List.choose (function
                | KeywordArg(n, _) -> Some n
                | _ -> None)

        let hasRest =
            args
            |> List.exists (function
                | RestArg _ -> true
                | _ -> false)

        let positional = parameters.Length - keywords.Length - (if hasRest then 1 else 0)

        let targets = constraints |> List.map (fun c -> prune registry c.TargetType)
        let shown = DotNetInterop.showTypesTogether (parameters @ [ result ] @ targets)
        let shownParameters = List.truncate parameters.Length shown
        let shownResult = shown[parameters.Length]
        let shownTargets = List.skip (parameters.Length + 1) shown

        let parts =
            shownParameters
            |> List.mapi (fun i text ->
                if i < positional then
                    Some text
                elif i < positional + keywords.Length then
                    Some $"(#:%s{Name.text keywords[i - positional]} %s{text})"
                else
                    // The rest parameter is an array of its element type.
                    match prune registry parameters[i] with
                    | TCon((Name.Is "Array"), [ element ]) -> Some $"#:rest %s{DotNetInterop.showType element}"
                    | _ -> None)

        let where =
            match constraints with
            | [] -> ""
            | _ ->
                List.zip constraints shownTargets
                |> List.map (fun (c, target) -> $"(%s{Naming.showTraitName (Name.text c.TraitName)} %s{target})")
                |> String.concat " "
                |> fun clauses -> $" (where %s{clauses})"

        let text =
            (parts |> List.choose id) @ [ shownResult ] |> String.concat " " |> fun inner -> $"(: (-> %s{inner})%s{where})"

        // A variable that inference made has an invented name, `%t__3`. It
        // is written as the first of `%a`, `%b` ... that the signature does
        // not have, the same letter for each use of one variable.
        let text =
            let variable = System.Text.RegularExpressions.Regex @"%[^\s()]+"
            let invented = System.Text.RegularExpressions.Regex @"^%.*__\d+$"
            let all = [ for m in variable.Matches text -> m.Value ] |> List.distinct
            let made, written = all |> List.partition invented.IsMatch

            let letters =
                Seq.initInfinite (fun i -> if i < 26 then "%" + string (char (int 'a' + i)) else $"%%t%d{i - 25}")
                |> Seq.filter (fun name -> not (List.contains name written))

            let renamed = Seq.zip made letters |> Map.ofSeq

            variable.Replace(
                text,
                fun m ->
                    match Map.tryFind m.Value renamed with
                    | Some name -> name
                    | None -> m.Value
            )

        // A type that inference left open is shown with a `?`, and source
        // cannot write it.
        if
            positional < 0
            || parts |> List.exists Option.isNone
            || text.Contains '?'
            || constraints |> List.exists (fun c -> not c.Pins.IsEmpty)
        then
            None
        else
            Some text
    | _ -> None

/// Checks a single declaration and ensures any errors raised during type checking
/// have a source location attached.
/// 
/// This acts as a fallback for errors that occur outside of expression inference 
/// (such as parsing signatures or checking trait implementations). If an error 
/// doesn't already have a specific source location (`needsLocation`), we attach 
/// the location of the entire declaration to provide context to the user.
/// Adds a `def/dimension`, `def/unit` or `def/prefix` to the unit table,
/// under the module being checked.
let private registerUnitDecl (env: Env) (unitDecl: UnitDecl) (r: Range) : Env =
    let table = env.Registry.UnitTable
    let current = env.CurrentModule

    let result =
        match unitDecl with
        | UDimension(name, baseUnit, carrier) ->
            let carrierText = carrier |> Option.map (fun c -> " #:carrier " + c) |> Option.defaultValue ""
            let source = $"(def/dimension %s{name} #:base %s{baseUnit}%s{carrierText})"
            UnitTable.declareDimension table current name baseUnit carrier source
        | UUnit(name, definition) ->
            UnitTable.declareUnit table current name definition $"(def/unit %s{name} \"%s{definition}\")"
        | UPrefix(name, value) -> UnitTable.declarePrefix table current name value $"(def/prefix %s{name} \"%s{value}\")"

    match result with
    | Ok table -> { env with Registry = { env.Registry with UnitTable = table } }
    | Error e ->
        let stop = if e.EndsWith "?" then "" else "."
        failwithf $"Unit Error at %s{Lexer.formatPos r}: %s{e}%s{stop}"

let rec checkDecl (env: Env) (sigs: Sigs) (decl: Decl) : Env * Sigs * TDecl list =
    try
        checkDeclNode env sigs decl
    with ex when Diagnostics.needsLocation ex ->
        raise (Diagnostics.withLocation (declRange decl) ex)

and private checkDeclNode (env: Env) (sigs: Sigs) (decl: Decl) : Env * Sigs * TDecl list =
    // What module level looks like from inside this declaration: the imports,
    // the prelude and whatever this module has defined so far. Nothing a body
    // binds gets in, because every binder inside one goes through `addBinding`,
    // which does not touch this.
    //
    // It is what an `EResolved` resolves against — a name the compiler wrote,
    // which has to mean what it meant where it was written.
    let env =
        { env with
            LocalBindings = Map.empty
            Resolved = env.Bindings
            ResolvedFunMetas = env.FunMetas
            Unshadowed = Set.empty }

    match decl with
    | DSignature(name, ftype, constraints, _) ->
        let signature =
            { Type = resolveTypeAnnotation env.Registry ftype
              Written = Some ftype
              Constraints =
                signatureConstraints Spelled env.Registry (resolveTypeAnnotation env.Registry) $"'%s{Name.text name}'" constraints }

        env, Map.add name signature sigs, []

    | DDef(name, expr, r) ->
        checkDef env sigs name expr r


    | DDefDouble(name, defunArgs, syncBody, bjoBody, r) ->
        checkDefDouble env sigs name defunArgs syncBody bjoBody r


    | DDefun(name, defunArgs, body, colour, r) ->
        checkDefun env sigs decl name defunArgs body colour r


    | DDefTuple(names, expr, r) ->
        // The same level elevation as `DDef`, and for the same reason: each component
        // is generalized individually below.
        let exprType, typedExpr, elementMetas =
            atLevel (fun () ->
                let exprType, typedExpr = infer env expr
                let elementMetas = names |> List.map (fun _ -> freshMeta ())
                Diagnostics.locatedAt (exprRange expr) (fun () -> unify env.Registry exprType (TTuple elementMetas))
                solvePending env
                exprType, typedExpr, elementMetas)

        let newEnv =
            List.zip names elementMetas
            |> List.fold
                (fun acc (n, t) ->
                    addBinding
                        n
                        { Scheme = generalize env t
                          IsMutable = false }
                        acc)
                env

        newEnv, sigs, [ TDefTuple(names, typedExpr, exprType, r) ]

    | DDefPattern(pattern, expr, r) ->
        // The same level elevation as `DDef`, and for the same reason: each
        // binder is generalized individually below.
        let typedPattern, typedExpr, boundVars =
            atLevel (fun () ->
                let exprType, typedExpr = infer env expr
                let typedPattern, boundVars = checkPattern inferChecked env exprType pattern
                solvePending env
                typedPattern, typedExpr, boundVars)

        // In the order the pattern writes them, which is the order the module
        // class emits its fields in.
        let binders =
            patternBinders pattern
            |> List.choose (fun n -> Map.tryFind n boundVars |> Option.map (fun t -> n, t))

        let newEnv =
            binders
            |> List.fold
                (fun acc (n, t) ->
                    addBinding
                        n
                        { Scheme = generalize env t
                          IsMutable = false }
                        acc)
                env

        newEnv, sigs, [ TDefPattern(typedPattern, typedExpr, binders, r) ]

    | DDefMutable(name, expr, r) ->
        let exprType, typedExpr = infer env expr

        match Map.tryFind name sigs with
        | Some signature ->
            Diagnostics.locatedAt (exprRange expr) (fun () ->
                unifyExpecting env.Registry signature.Type exprType $"'%s{Name.text name}'")
        | None -> ()

        solvePending env

        // Not generalized, for the same reason `ELetMutable` is not: a cell that
        // can be assigned has to have a settled type. At module level it is also
        // what makes the binding emittable at all — a generalized one would want
        // a static field at an open type, which C# has nowhere to declare.
        let newEnv =
            addBinding
                name
                { Scheme = Scheme([], [], exprType)
                  IsMutable = true }
                env

        newEnv, Map.remove name sigs, [ TDefMutable(name, typedExpr, exprType, r) ]

    | DModule(moduleName, decls, r) ->
        checkModule env sigs moduleName decls r


    | DImport(paths, r) -> env, sigs, [ TImport(paths, r) ]

    // Registered by `checkDeclGroup` before anything in the group.
    | DUnitDecl _ -> env, sigs, []

    | DAlias(newName, oldName, r) ->
        checkAlias env sigs newName oldName r


    // A macro is checked as the `defun` it also produced. This carries no body
    // and contributes nothing to the program's runtime shape, so it stops here;
    // what an importing compilation reads is the assembly's macro list.
    // Neither survives type checking. A macro is already an ordinary `defun`
    // beside this, and `#:sync` is read off the declaration list by
    // `checkDeclGroup` before any body is looked at.
    | DMacro _
    | DClauseMacro _
    | DAccMacro _
    | DPatternMacro _
    | DHashMacro _
    | DSyncOnly _
    | DNoInline _
    | DInline _
    // Read off the declaration list by `checkDeclGroup`.
    | DNonBlocking _
    | DElsewhere _ -> env, sigs, []

    // Taken in when the group is done (see `checkDeclGroup`).
    | DDeprecated _ -> env, sigs, []
    | DExport(names, r) -> env, sigs, [ TExport(names, r) ]

    | DImportClass(specs, r) ->
        checkImportClass env sigs specs r


    | DImportExtern(specs, r) ->
        checkImportExtern env sigs specs r


    | DReExport(names, r) ->
        checkReExport env sigs names r

    | DType(typeDefs, r) ->
        let newEnv, keyed = registerTypeDefs false typeDefs env
        newEnv, sigs, [ TType(keyed, r) ]
    | DExtern(name, declaredOrigin, ftype, constraintPairs, r) ->
        checkExtern env sigs name declaredOrigin ftype constraintPairs r


    | DTrait(traitName, implementorVar, holeArity, assocTypes, signatures, defaults, clrSpec, supers, r) ->
        let env, sigs, decls =
            checkTrait env sigs traitName implementorVar holeArity assocTypes signatures defaults clrSpec supers r

        attachPending env sigs decls

    | DTypeRec(typeDefs, r) ->
        let newEnv, keyed = registerTypeDefs true typeDefs env
        newEnv, sigs, [ TTypeRec(keyed, r) ]
    | DGrammar(g, _) ->
        let newEnv = registerGrammar g env
        checkGrammar newEnv g
        newEnv, sigs, []
    | DImpl(traitName, targetTypeExpr, assocBindings, whereClause, implMethodWheres, methods, r) ->
        checkImpl Spelled env sigs traitName targetTypeExpr assocBindings whereClause implMethodWheres methods r

    // `checkDeclGroup` has left out one the module writes an implementation
    // in place of.
    | DDerived(DImpl(traitName, targetTypeExpr, assocBindings, whereClause, implMethodWheres, methods, r)) ->
        checkImpl Keyed env sigs traitName targetTypeExpr assocBindings whereClause implMethodWheres methods r

    | DDerived other -> failwithf $"internal: a derived declaration that is not an implementation, at %s{Lexer.formatPos (declRange other)}"


    | DInlineImpl(traitName, methodName, implKey, originModule, parameters, body, qualification, r) ->
        // An inline template read back from a compiled module's metadata. Like
        // `DImplExtern` there is nothing to check and nothing to emit: the
        // landing pad is already compiled into the assembly that declared it,
        // and this is only the body to splice instead of calling it.
        let env =
            addInlineTemplate
                traitName
                methodName
                implKey
                { Params = parameters
                  Keywords = []
                  Defaults = noDefaults
                  Body = body // still unread: see `Pipeline.inlineImplDecl`
                  Qualification = Map.ofList qualification
                  OriginModule = originModule
                  Inline = false
                  Imported = true }
                env

        env, sigs, []

    // An imported implementation whose trait is not registered yet waits for
    // it: the trait may come later as a linked trait, or not at all.
    | DImplExtern(traitName, _, _, _, _)
    | DImplVia(traitName, _, _, true, _) when not (Map.containsKey traitName env.Registry.Traits) ->
        deferImpl traitName decl env, sigs, []

    | DImplExtern(traitName, targetTypeExpr, assocBindings, whereClause, r) ->
        checkImplExtern env sigs traitName targetTypeExpr assocBindings whereClause r

    | DImplVia(traitName, targetTypeExpr, viaTypeExpr, isExtern, r) ->
        checkImplVia env sigs traitName targetTypeExpr viaTypeExpr isExtern r

    // A trait of a linked module goes into the registry and nowhere else. Its
    // methods are not bound and not dispatched on, so source cannot call them
    // and they do not shadow a name this module has. A body written in another
    // module reaches them when it is checked here (`TypeEnv.reachTraitMethods`).
    // A trait that is registered already, because an import gave it, stays as
    // it is.
    | DLinked(DTrait(key, _, _, _, _, _, _, _, _)) when Map.containsKey key env.Registry.Traits -> env, sigs, []

    | DLinked(DTrait(key, _, _, _, _, _, _, _, _) as inner) ->
        match Diagnostics.attempt (fun () -> checkDeclNode env sigs inner) with
        | Some(registered, _, decls) ->
            { registered with
                Registry =
                    { registered.Registry with
                        LinkedTraits = Set.add key registered.Registry.LinkedTraits }
                Bindings = env.Bindings
                FunMetas = env.FunMetas
                TraitMethodNames = env.TraitMethodNames
                DeprecatedNames = env.DeprecatedNames
                Escapes = env.Escapes },
            sigs,
            decls
        | None -> env, sigs, []

    | DLinked inner ->
        Diagnostics.attempt (fun () -> checkDeclNode env sigs inner)
        |> Option.defaultValue (env, sigs, [])


    // A spelling an import modifier produced for a type, a constructor, a trait
    // or a trait method. It binds nothing and emits nothing: what it does is
    // let `originalTypeName`, `originalTraitName` or `originalName` resolve the
    // spelling away before any registry keyed on the declaring module's own
    // name is consulted.
    | DImportAlias(visible, original, kind, _) ->
        { env with
            Registry =
                addSpelling
                    visible
                    { OriginModule = env.CurrentModule
                      OriginalName = original
                      Kind = kind
                      IsMethod = false
                      IsMutable = false }
                    env.Registry },
        sigs,
        []

/// Type-checks a group of declarations that share a signature scope: a module
/// body, or a whole program.
///
/// Signatures are collected up front so that declarations may refer to each
/// other out of order, which is why this cannot simply be a fold over
/// `checkDecl`. Signatures inherited from an enclosing group stay visible, with
/// the group's own taking precedence.

and private checkDef (env: Env) (sigs: Sigs) (name: Name) (expr: Expr) (r: Range) : Env * Sigs * TDecl list =
    // A declared signature is an expected type, so it is pushed into the
    // value rather than only checked against it afterwards — a list literal
    // needs it while its elements are being inferred, not after. The
    // annotated branch of `let` does the same.
    let declaredType = Map.tryFind name sigs |> Option.map (fun s -> s.Type)

    // One level in, so that the cells born here are visibly deeper than everything
    // already in the environment — imports, prelude and the module's
    // previous declarations. `solvePending` lies inside: the cells it
    // creates belong to this right-hand side, and created at the outer level they
    // would have dragged the rest down with them.
    let exprType, typedExpr =
        atLevel (fun () ->
            let exprType, typedExpr =
                match declaredType with
                | Some sigType -> inferChecked sigType env expr
                | None -> infer env expr

            match declaredType with
            | Some sigType ->
                Diagnostics.locatedAt (exprRange expr) (fun () ->
                    unifyExpecting env.Registry sigType exprType $"'%s{Name.text name}'")
            | None -> ()

            // Trait obligations are discharged before generalization: a scheme must
            // not be built over a constructor that resolution would still have
            // pinned down.
            solvePending env
            exprType, typedExpr)

    // The same value restriction `let` applies. It was missing here, so a
    // module-level `(def c (make-array 1))` was generalized over the element
    // type of a cell that only ever exists once — and could then be written
    // at one type and read at another, with nothing but the code generator's
    // inability to declare a generic static field standing in the way.
    let newEnv =
        addBinding
            name
            { Scheme =
                if isSyntacticValue env.Registry typedExpr then
                    generalize env exprType
                else
                    // Monomorphic, but inferred one level in — the cells must
                    // go down again before they become part of the environment.
                    demote env.Registry exprType
                    Scheme([], [], exprType)
              IsMutable = false }
            env

    // Keyword and rest metadata travels with a `def`'s signature too, for
    // the same reason it travels with `extern`'s: `FunMeta` is what carries
    // the *shape* of a call, and the flat function type alone cannot spread
    // arguments. Without this, aliasing a variadic function bound its
    // array form and nothing else — `(def f list)` typechecked, and then
    // `(f 1 2 3)` failed on arity because `f` had no metadata to spread by.
    //
    // Only `defun`, `extern` and imported signatures used to register it,
    // so `def` was the one declaration form where a `#:rest` signature was
    // accepted and then silently meant something narrower.
    let newEnv =
        match Map.tryFind name sigs with
        | Some { Written = Some(TArrow(mandatory, keywords, restOpt, _, _, _)) } when
            restOpt.IsSome || not keywords.IsEmpty
            ->
            let funMeta =
                { MandatoryCount = mandatory.Length
                  KeywordParams =
                    keywords |> List.map (fun (n, ft) -> n, resolveTypeAnnotation env.Registry ft)
                  RestParam = restOpt |> Option.map (resolveTypeAnnotation env.Registry) }

            { newEnv with FunMetas = NameMap.add name funMeta newEnv.FunMetas }
        | _ -> newEnv

    newEnv, Map.remove name sigs, [ TDef(name, typedExpr, exprType, r) ]

// One name, one signature, two hand-written bodies.
//
// The split happens here rather than in the parser because the second body
// needs a signature to be checked against, and the signature is a separate
// `(: name ...)` form the parser has not read yet. Here `sigs` holds it, so
// the suspending copy can be given the *same* one — which is most of what
// this form buys: arity and type drift between two hand-written bodies is
// what rots, and neither body gets to disagree with the declaration.
and private checkDefDouble (env: Env) (sigs: Sigs) (name: Name) (defunArgs: DefunArg list) (syncBody: Expr) (bjoBody: Expr) (r: Range) : Env * Sigs * TDecl list =
    let bjoName = Naming.suspendingCopyOf name

    match Map.tryFind name sigs with
    | None ->
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' requires a type signature (: %s{Name.text name} ...). A defbjouble is two bodies checked against one declaration, so the declaration is the part that cannot be left out."
    | Some signature ->
        // Both halves are checked as ordinary definitions, one per colour,
        // against the one signature — which `recolour` repaints for each.
        let env, sigs, syncDecls = checkDecl env sigs (DDefun(name, defunArgs, syncBody, Ordinary, r))

        // The suspending half is checked against the signature *repainted*,
        // exactly as a generated twin is. Without it a `-?->` parameter
        // here would be emitted `Func<A,B>` while the body awaited it, and
        // the mismatch would land in generated C#.
        //
        // Re-resolved from the repainted annotation rather than patched in
        // the `HMType`, so there is one place that knows what repainting
        // means.
        let bjoSignature =
            match signature.Written with
            | Some ftype ->
                let repainted = suspendingSignature ftype

                { signature with
                    Type = resolveTypeAnnotation env.Registry repainted
                    Written = Some repainted }
            | None -> signature

        let env, sigs, bjoDecls =
            checkDecl env (Map.add bjoName bjoSignature sigs) (DDefun(bjoName, defunArgs, bjoBody, Suspending, r))

        // **Leaves only**, and the check is mechanical: the `#:bjo` body
        // has to contain a yield point the `#:sync` body does not.
        //
        // Two bodies differing only in which ordinary functions they call
        // is a `defun` — one body, and a copy generated per colour. Writing
        // it by hand instead means maintaining two things that will drift,
        // for no gain the compiler could not have given for free.
        let syncPoints = syncDecls |> List.collect yieldPointsOfDecl |> Set.ofList
        let bjoPoints = bjoDecls |> List.collect yieldPointsOfDecl |> Set.ofList
        let added = Set.difference bjoPoints syncPoints

        if Set.isEmpty added then
            failwithf
                $"Type Error at %s{Lexer.formatPos r}: the two bodies of '%s{Name.text name}' contain the same yield points, so there is nothing a defbjouble is doing here that a defun would not do better.\n  A defbjouble is for a *leaf*: a procedure whose two colours call different .NET methods, which is the one thing no inference can derive. Anything above a leaf is written once with defun, and the copy for each colour is generated.\n  If the suspending half was meant to await something, it does not yet."

        // `DoubleDefs` is "a call from a bjoroutine means the other body",
        // and that is only true when the two bodies take the *same*
        // arguments — a leaf like `read-line`, where the caller's colour is
        // the whole of the question.
        //
        // A `-?->` parameter makes it false. There the copy is chosen by
        // the callback that was handed over, not by where the call sits, so
        // `vec-map` called from a bjoroutine with an ordinary lambda still
        // means the ordinary body. Registering it here would rewrite that
        // call to a twin whose parameter is a `Func<A,ValueTask<B>>` and hand
        // it a `Func<A,B>`, and it would also give every caller a copy of
        // its own for a call that never suspends.
        //
        // `wantsSuspendingCopy` selects it instead, under the same name, so
        // nothing is lost by staying out of this map.
        let declaresPoly =
            match signature.Written with
            | Some(TArrow(mandatory, keywords, restOpt, _, _, _)) ->
                mandatory @ (keywords |> List.map snd) @ (restOpt |> Option.toList)
                |> List.exists (function
                    | TApp((Name.Is "-?->"), _, _) -> true
                    | _ -> false)
            | _ -> false

        let registry =
            if declaresPoly then
                env.Registry
            else
                { env.Registry with
                    DoubleDefs = Map.add name bjoName env.Registry.DoubleDefs }

        { env with Registry = registry }, Map.remove name sigs, syncDecls @ bjoDecls

and private checkDefun (env: Env) (sigs: Sigs) (decl: Decl) (name: Name) (defunArgs: DefunArg list) (body: Expr) (colour: Colour) (r: Range) : Env * Sigs * TDecl list =
    // `defbjo` is the only thing that says a function may suspend. The
    // signature does not: `(: fetch (-> string string))` is what you write
    // for either colour, because an arrow says what a function takes and
    // returns and the definer says how it is called. So the declared type
    // arrives `ESync` and is repainted before anything is unified with it.
    let effect = colourEffect colour

    // A function without a signature is inferred, as `main` is: a fresh
    // type for each parameter, generalized at the end. An exported function
    // must have one; `checkDeclGroup` checks that for every `(export ...)`.
    let sigOpt = Map.tryFind name sigs

    // A module-level function of the module's own, not an implementation's
    // method, whose type is inferred. What `observeMissingSignature` is told
    // of, and what may take an inferred .NET constraint.
    let inferred = sigOpt.IsNone && Name.text name <> "main" && env.ImplMethod.IsNone

    // Extract structured keyword/rest info from the raw FType (if available)
    let mandatoryFTypes, keywordFTypes, restFTypeOpt, retFType =
        match sigOpt with
        | Some { Written = Some(TArrow(m, kw, rest, ret, _, _)) } -> m, kw, rest, Some ret
        | _ -> [], [], None, None

    // A plain `->` says nothing about the colour, so it agrees with either
    // definer and `recolour` supplies the answer — that is the normal case
    // and the one the design asks for.
    //
    // `-bjo->` does say something. It is what module metadata publishes,
    // and nothing stops a program writing one by hand, so it has to be
    // held to: a signature that claims a function suspends, over a `defun`
    // that cannot, is a contradiction rather than a decoration.
    match sigOpt with
    | Some { Written = Some(TArrow(_, _, _, _, Suspending, sr)) } when colour = Ordinary ->
        failwithf
            $"Type Error at %s{Lexer.formatPos sr}: the signature of '%s{Name.text name}' is written -bjo->, which says calling it is a yield point, but it is defined with defun. Define it with defbjo, or write the signature with ->."
    | _ -> ()

    // Whether the signature itself demanded the colour, alias and all.
    // Read from the *resolved* type rather than the annotation, which is
    // what makes `(: broken Filter)` answer the same as a written `-bjo->`.
    //
    // `main` is the exception, and has to be: it is the one definition
    // allowed no signature, and the one it is given is manufactured from
    // the definer — so reading it back would be asking the definition
    // about itself.
    let colourDeclared =
        name <> (Name.ofString "main")
        && (match sigOpt with
            | Some { Type = TFun(_, _, declared) } -> groundEffect declared = EAsync
            | _ -> false)

    let sigHMType = sigOpt |> Option.map (fun s -> recolour effect s.Type)

    // Extract explicit trait constraints from the signature
    let explicitConstraints =
        match sigOpt with
        | Some signature -> signature.Constraints
        | None -> []

    // What the pins say, granted to the body as given equalities, as a
    // member's are (see `checkImplMethod`): `(assoc Iterable elem %s)` is
    // `(Tuple %k %v)` for the whole body. `Unification.prune` reads them.
    let outerPins = env.Registry.PinnedAssocs

    let env = withPinsOf explicitConstraints env

    // From here up to `exitLevel` below we are one level in: parameters
    // without a signature, the return type and everything the body creates are born deeper than
    // the environment, and are thus what `generalize` gets to quantify.
    //
    // `atLevel` cannot be used — the block is hundreds of lines long
    // and yields a dozen names. A thrown type error leaves
    // the counter elevated, and `Session.restore` is the one that takes it down.
    enterLevel ()

    // For a function without a signature, where each parameter's type is
    // decided: see `Unification.decisionOf`. Stopped below, or by
    // `poisonFailed` when the check fails.
    Unification.recordBindings inferred

    // Match defun args with the signature types
    let mandatoryArgNames = mandatoryNames defunArgs
    let keywordArgDefs =
        defunArgs |> List.choose (function KeywordArg(n, defaultExpr) -> Some(n, defaultExpr) | _ -> None)
    let restArgName =
        defunArgs |> List.tryPick (function RestArg n -> Some n | _ -> None)

    // Resolve mandatory arg types from signature
    let mandatoryTypes =
        if mandatoryFTypes.Length > 0 then
            if mandatoryArgNames.Length <> mandatoryFTypes.Length then
                failwithf $"Type Error: Function '%s{Name.text name}' has %d{mandatoryArgNames.Length} mandatory args but signature specifies %d{mandatoryFTypes.Length} at %s{Lexer.formatPos r}"
            List.zip mandatoryArgNames (mandatoryFTypes |> List.map (resolveTypeAnnotation env.Registry))
        else
            // For main or functions without TArrow signature, use fresh metas
            mandatoryArgNames |> List.map (fun n -> n, freshMeta())

    // A type written at the parameter, `(: x int)`, has to agree with the
    // one the signature gives it. The body-local form has no signature and
    // takes its parameter types from exactly here, so the annotation means
    // the same thing in both places rather than being decoration in one.
    List.iter2
        (fun ann (_, t) ->
            match ann with
            | Some ft ->
                Diagnostics.locatedAt (ftypeRange ft) (fun () ->
                    unify env.Registry t (resolveTypeAnnotation env.Registry ft))
            | None -> ())
        (defunArgs |> List.choose (function MandatoryArg(_, a) -> Some a | _ -> None))
        mandatoryTypes

    // The flat type lays keywords out in the defun's order and the signature's
    // in its own, so two orders would pair them by position and report a
    // mismatch between two different keywords. The defun's order is the one
    // that means something — a default sees the keywords before it — so the
    // signature has to follow it.
    let defunKeywords = keywordArgDefs |> List.map fst
    let signatureKeywords = keywordFTypes |> List.map fst

    if sigOpt.IsSome && defunKeywords <> signatureKeywords && Set.ofList defunKeywords = Set.ofList signatureKeywords then
        let shown names = names |> List.map (fun n -> "#:" + Name.text n) |> String.concat " "

        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' takes its keywords in the order %s{shown defunKeywords} and its signature lists them as %s{shown signatureKeywords}. Write them in the same order in both; a default may use the keywords before it, so the defun's order is the one to keep."

    // Resolve keyword arg types from signature and type-check defaults
    let keywordTypes =
        keywordArgDefs |> List.map (fun (kwName, _defaultExpr) ->
            let kwType =
                match keywordFTypes |> List.tryFind (fun (n, _) -> n = kwName) with
                | Some (_, ft) -> resolveTypeAnnotation env.Registry ft
                | None ->
                    if sigOpt.IsSome then
                        failwithf $"Type Error: Keyword argument '#:%s{Name.text kwName}' not found in signature for '%s{Name.text name}' at %s{Lexer.formatPos r}"
                    else freshMeta()
            kwName, kwType)

    // Resolve rest arg type from signature
    let restArgType =
        match restArgName, restFTypeOpt with
        | Some _, Some ft -> Some (resolveTypeAnnotation env.Registry ft)
        | Some _, None ->
            if sigOpt.IsSome then
                failwithf $"Type Error: Function '%s{Name.text name}' has a rest arg but signature has no #:rest at %s{Lexer.formatPos r}"
            else Some (freshMeta())
        | None, _ -> None

    let expectedRetType =
        match retFType with
        | Some ft -> resolveTypeAnnotation env.Registry ft
        | None -> freshMeta()

    // Build the flat function type for unification
    let allArgTypes =
        (mandatoryTypes |> List.map snd) @
        (keywordTypes |> List.map snd) @
        (match restArgType with Some rt -> [TCon(Name.ofString "Array", [rt])] | None -> [])
    let funType = TFun(allArgTypes, expectedRetType, effect)

    match sigHMType with
    | Some st -> unify env.Registry funType st
    | None -> ()

    // Keyword/rest metadata has to exist *before* the body is inferred, or a
    // recursive call that passes a keyword argument, or omits an optional
    // one, has no metadata to resolve against: the keyword-application rule
    // would reject it and the flat `funType` would refuse to unify with the
    // shorter argument list.
    let funMeta = {
        MandatoryCount = mandatoryTypes.Length
        KeywordParams = keywordTypes
        RestParam = restArgType
    }

    let recEnv =
        let bound =
            addBinding
                name
                { Scheme = Scheme([], [], funType)
                  IsMutable = false }
                env

        let bound =
            // Implementing a method is not shadowing it. `addBinding` drops
            // the name from `TraitMethodNames`, which is right for a program
            // that binds over a method and wrong for the `impl` that
            // supplies one: the body of `(defun (= xs ys) ...)` for lists
            // compares the elements, and that call has to dispatch.
            if bound.ImplMethod = Some name then
                { bound with TraitMethodNames = Set.add name bound.TraitMethodNames }
            else
                bound

        { bound with FunMetas = NameMap.add name funMeta bound.FunMetas }

    /// The colour a `-?->` parameter has *inside this body*.
    ///
    /// Whichever copy this body is. A generated pair covers both colours
    /// between them — `expandPolymorphicDefuns` builds the other one from a
    /// signature where the same arrow reads `-bjo->` — so neither has a
    /// choice left to make. The `EPoly` stays in `mandatoryTypes` and in the
    /// published scheme, which is where a caller and an importing module
    /// read that a second copy exists.
    ///
    /// It matters because `EPoly` reaching a use site becomes a fresh cell,
    /// and a cell nothing constrains is answered by *defaulting* — with the
    /// enclosing member's colour. Inside a `defbjo` that made the ordinary
    /// copy await its own `Func<A,B>` parameter, which Roslyn rejects in a
    /// file nobody wrote. The parameter's colour is not the enclosing
    /// member's business; it is decided by which copy this is.
    ///
    /// `ESync` and not the definition's own colour, which is a distinction
    /// worth stating because they look interchangeable and are not: a
    /// `defbjo` declaring a `-?->` parameter is `Suspending` and is still
    /// the *ordinary-callback* copy. What tells the two apart is the
    /// signature, not the definer — a suspending copy is checked against a
    /// repainted one where the arrow already reads `-bjo->`, so `EPoly`
    /// never reaches here for it and this case cannot fire.
    let bodyParamType (t: HMType) =
        match t with
        | TFun(args, ret, EPoly) -> TFun(args, ret, ESync)
        | other -> other

    // Bind mandatory args
    let envWithMandatory =
        mandatoryTypes
        |> List.fold
            (fun acc (n, t) ->
                addLocalBinding n { Scheme = Scheme([], [], bodyParamType t); IsMutable = false } acc)
            recEnv

    // Bind keyword args
    let bodyEnv =
        keywordTypes
        |> List.fold
            (fun acc (n, t) ->
                addLocalBinding n { Scheme = Scheme([], [], bodyParamType t); IsMutable = false } acc)
            envWithMandatory

    // Bind rest arg as Array type
    let bodyEnv =
        match restArgName, restArgType with
        | Some rn, Some rt ->
            addLocalBinding rn { Scheme = Scheme([], [], TCon(Name.ofString "Array", [ bodyParamType rt ])); IsMutable = false } bodyEnv
        | _ -> bodyEnv

    // The signature's variables are the body's: see `scopedTypeVars`.
    let outerScoped = Unification.scopedTypeVars.Value
    // A variable only a pin names, such as `#:cursor %c`, is the signature's
    // too.
    Unification.scopedTypeVars.Value <-
        Set.union
            outerScoped
            (Set.ofList (freeTVars env.Registry funType @ pinOnlyVars env.Registry [] explicitConstraints))

    let typedBody, typedKeywordArgs =
        try
            // The return type is the body's expectation, so a literal the body ends
            // in is elaborated against it.
            let bodyType, typedBody = inferChecked expectedRetType bodyEnv body
            Diagnostics.locatedAt (exprRange (resultExpr body)) (fun () ->
                unifyExpecting env.Registry expectedRetType bodyType $"what '%s{Name.text name}' returns")
            let typedBody = bridgeToSuspending env expectedRetType typedBody

            // Type-check keyword default expressions, each against its parameter's
            // declared type, so `#:mode 'fast` elaborates as an argument would.
            let typedKeywordArgs, _ =
                List.zip keywordArgDefs keywordTypes
                |> List.fold (fun (typedArgs, currentEnv) ((kwName, defaultExpr), (_, kwType)) ->
                    let defaultType, typedDefault = inferChecked kwType currentEnv defaultExpr

                    try
                        unifyExpecting env.Registry kwType defaultType $"the default of #:%s{Name.text kwName}"
                    with ex when Diagnostics.needsLocation ex ->
                        raise (Diagnostics.withLocation (exprRange defaultExpr) ex)
                    let typedDefault = bridgeToSuspending env kwType typedDefault
                    let nextEnv = addBinding kwName { Scheme = Scheme([], [], kwType); IsMutable = false } currentEnv
                    (typedArgs @ [kwName, kwType, typedDefault], nextEnv)
                ) ([], envWithMandatory)

            typedBody, typedKeywordArgs
        finally
            Unification.scopedTypeVars.Value <- outerScoped

    solvePending env

    // Every pin in force, the enclosing implementation's included.
    let typedBody, typedKeywordArgs =
        if env.Registry.PinnedAssocs.IsEmpty then
            typedBody, typedKeywordArgs
        else
            applyPins env.Registry typedBody,
            typedKeywordArgs |> List.map (fun (n, t, e) -> n, prune env.Registry t, applyPins env.Registry e)

    exitLevel ()

    let scheme = generalize env funType
    let (Scheme(vars, _, schemeType)) = scheme
    let vars = vars @ pinOnlyVars env.Registry vars explicitConstraints

    // Collect trait constraints from the body and merge with explicit ones
    let inferredConstraints = collectTraitConstraints env typedBody
    let allConstraints =
        let seen = System.Collections.Generic.HashSet<Name * Name>()
        [ for c in explicitConstraints @ inferredConstraints do
            let key = (c.TraitName, match c.TargetType with TVar v -> v | _ -> Name.ofString "")
            if seen.Add(key) then yield c ]
        // An inferred constraint implies its superclasses as a written one does.
        |> withSuperclasses env.Registry
    // A constraint may only land on a type variable this signature
    // quantifies.
    //
    // A local binding is generalized over variables of its own, and a
    // constraint collected from the body can land on one of *those*:
    // `(defun (inner y) (+ y y))` inside a generic function acquires `Num`
    // at `inner`'s variable rather than at the enclosing function's.
    // Attached to this scheme anyway it became a C# `where` clause naming a
    // type parameter the method does not declare — `CS0699`, in generated
    // code — and a published signature constraining a variable it never
    // mentions. Nothing compared the two, because nobody wrote either down.
    //
    // Checked before the declaration rule below, which would otherwise ask
    // for a clause naming that same unmentionable variable.
    for c in allConstraints do
        match c.TargetType with
        | TVar v when not (List.contains v vars) ->
            failwithf
                $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' would carry the constraint '%s{Name.text c.TraitName}' at a type variable its signature does not mention. A local binding in the body was generalized on its own and picked the constraint up there. Annotate that local's parameter with one of this signature's variables — (defun (helper (: y %%a)) ...) — so the constraint lands where it can be declared."
        | _ -> ()

    // A CLR constraint has to be written down.
    //
    // `Eq` or `->str` at a type variable is a *capability*: an open world,
    // anyone may implement one, and inferring it from the body says no more
    // than the body already said. `Num` is not that. Nothing declared in
    // Bjolang can ever satisfy it, so the constraint is an enumeration of
    // the types .NET ships — a statement about what the type *is*. A
    // function with a signature must write it there. A function without one
    // keeps the inferred constraint (see the check below).
    //
    // Inferred silently it also made a published contract depend on a body:
    // adding a `/` widened a signature with no diff in it, and a partial
    // `(where (Ordered %a))` was completed to include `Num` without a word.
    let undeclared =
        inferredConstraints
        |> List.filter (fun c ->
            (match Map.tryFind c.TraitName env.Registry.Traits with
             | Some info -> info.ClrConstraint.IsSome
             | None -> false)
            && not (
                explicitConstraints
                |> List.exists (fun d -> d.TraitName = c.TraitName && d.TargetType = c.TargetType)
            ))

    // A function without a signature has nowhere to write the clause, and
    // publishes nothing: an exported function has a signature. Its inferred
    // constraint stays.
    if not undeclared.IsEmpty && not inferred then
        // The whole clause, explicit ones included, so the message is
        // something to paste rather than something to merge by hand.
        let shown (c: TraitConstraint) =
            let written =
                match prune env.Registry c.TargetType with
                | TVar v -> "%" + (Name.text v).TrimStart('\'')
                | t -> DotNetInterop.showType t

            $"(%s{Name.text c.TraitName} %s{written})"

        let clause =
            (explicitConstraints @ undeclared) |> List.map shown |> String.concat " "

        let needs = undeclared |> List.map shown |> String.concat " and "

        // A method of an `impl` has no signature of its own to write the
        // clause in. The implementation's `(where ...)` is where it goes.
        if env.ImplMethod.IsSome then
            let wanted = undeclared |> List.map shown |> String.concat " "

            failwithf
                $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' needs %s{needs}, which the implementation does not declare. A constraint on a .NET interface says which types this *is*, so it is written down. Add it to the implementation:\n  (impl (Trait Type) (where %s{wanted}) ...)"

        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' needs %s{needs}, which its signature does not declare. A constraint on a .NET interface says which types this *is* rather than what they can do, and nothing written in Bjolang can ever satisfy one — so it belongs in the signature. Write:\n  (: %s{Name.text name} ... (where %s{clause}))"

    let schemeWithConstraints = Scheme(vars, allConstraints, schemeType)

    // For a mismatch at a call, and for a tool that offers to write the
    // signature.
    if inferred then
        let written = writtenSignature env.Registry defunArgs schemeWithConstraints

        // In the order of the function's type.
        let parameters =
            [ for (n, t) in mandatoryTypes -> $"'%s{Name.text n}'", Unification.decisionOf t
              for (n, t) in keywordTypes -> $"#:%s{Name.text n}", Unification.decisionOf t
              match restArgName, restArgType with
              | Some n, Some t -> yield $"'%s{Name.text n}'", Unification.decisionOf (TCon(Name.ofString "Array", [ t ]))
              | _ -> () ]

        Unification.recordBindings false

        unsignedFunctions[name] <-
            { Scheme = schemeWithConstraints
              Signature =
                written |> Option.defaultWith (fun () -> DotNetInterop.showType (prune env.Registry schemeType))
              Parameters = parameters }

        match observeMissingSignature.Value with
        | Some tell -> written |> Option.iter (fun text -> tell { Range = r; Name = name; Signature = text })
        | None -> ()

    let finalEnv =
        addBinding
            name
            { Scheme = schemeWithConstraints
              IsMutable = false }
            env
    // The pins hold in this body only.
    let finalEnv =
        { finalEnv with
            FunMetas = NameMap.add name funMeta finalEnv.FunMetas
            Registry = { finalEnv.Registry with PinnedAssocs = outerPins } }

    let finalEnv =
        if colourDeclared then
            { finalEnv with
                Registry =
                    { finalEnv.Registry with
                        ColourDeclared = Set.add name finalEnv.Registry.ColourDeclared } }
        else
            finalEnv

    let restArgInfo =
        match restArgName, restArgType with
        | Some rn, Some rt -> Some(rn, rt)
        | _ -> None

    // A `-?->` parameter whose colour the body never uses.
    //
    // The two copies would come out byte-identical. What makes them differ
    // is the *call* — one emits `f(x)`, the other `await f(x)` — so a
    // parameter that is only stored gives the second copy nothing to do.
    // Either it should be written `->`, or the body meant to use it and
    // does not.
    //
    // Generated copies only. A `defbjouble`'s `#:sync` half has the same
    // `EPoly` parameter and hands it on, and its twin is written by hand.
    if Set.contains (Naming.suspendingCopyOf name) env.Registry.GeneratedCopies then
        for (paramName, paramType) in mandatoryTypes do
            match prune env.Registry paramType with
            | TFun(_, _, EPoly) when not (usesColour env paramName typedBody) ->
                Diagnostics.warn
                    $"'%s{Name.text name}' declares its parameter '%s{Name.text paramName}' as -?->, which says it will be given a function of either colour — but the body neither calls it nor hands it to another -?->. Both copies of '%s{Name.text name}' would be identical. Write the parameter -> if it is an ordinary function, or use it if the body meant to.\n  at %s{Lexer.formatPos r}"
            | _ -> ()

    // Unit variables are quantified by the scheme and are no type arguments.
    let typeArgs =
        match unitVarsOf schemeType with
        | [] -> vars
        | unitVars -> vars |> List.filter (fun v -> not (List.contains v unitVars))

    let decl = TDefun(name, typeArgs, mandatoryTypes, typedKeywordArgs, restArgInfo, expectedRetType, effect, typedBody, r)
    finalEnv, Map.remove name sigs, [ decl ]

and private checkModule (env: Env) (sigs: Sigs) (moduleName: Name) (decls: Decl list) (r: Range) : Env * Sigs * TDecl list =
    // The module's key from here on.
    let moduleName = Name.text moduleName
    let traitSpellings, decls = keyTraits moduleName decls
    // Rule 5 for aliases, decided over the module as written rather than as
    // checked: an alias may appear above the definition it would collide
    // with, and by the time the fold reached it the collision would look
    // like ordinary shadowing.
    let aliasesHere =
        decls |> List.choose (function DAlias(n, _, ar) -> Some(n, ar) | _ -> None)

    if not aliasesHere.IsEmpty then
        let definedHere =
            decls
            |> List.collect (function
                | DDef(n, _, _)
                | DDefMutable(n, _, _)
                | DDefun(n, _, _, _, _)
                | DMacro(n, _)
                | DClauseMacro(n, _)
                | DAccMacro(n, _)
                | DPatternMacro(n, _) -> [ n ]
                | DDefTuple(ns, _, _) -> ns
                | DDefPattern(pattern, _, _) -> patternBinders pattern
                | _ -> [])
            |> Set.ofList

        for (name, ar) in aliasesHere do
            if Set.contains name definedHere then
                failwithf
                    $"Alias Error: '%s{Name.text name}' at %s{Lexer.formatPos ar} is also defined in this module. An alias is a top-level binding, so it may not take a name the module defines for itself."

        for (name, group) in aliasesHere |> List.groupBy fst do
            if group.Length > 1 then
                let positions = group |> List.map (snd >> Lexer.formatPos) |> String.concat " and "

                failwithf
                    $"Alias Error: '%s{Name.text name}' is aliased more than once, at %s{positions}. Two aliases producing one name is an error, not a shadowing."

    // A module's own definition takes its name over from an import (rule 1 of
    // MODULES.org), so the import's entry in `ImportAliases` is dropped. Left
    // in place, it goes on saying that the name lives in the imported module:
    // the export metadata then publishes this module's definition with the
    // import as its origin, and an importer calling it reaches the other one.
    let ownDefinitions =
        decls
        |> List.collect (function
            | DDef(n, _, _)
            | DDefMutable(n, _, _)
            | DDefun(n, _, _, _, _) -> [ n ]
            | DDefDouble(n, _, _, _, _) -> [ n; Naming.suspendingCopyOf n ]
            | DDefTuple(ns, _, _) -> ns
            | DDefPattern(pattern, _, _) -> patternBinders pattern
            | _ -> [])
        |> Set.ofList

    // The same goes for an import's `defbjouble`: `DoubleDefs` is keyed by
    // name, so the prelude's entry for `read-all` would make this module's own
    // `read-all` look like one too, and a suspending body's call to it would be
    // pointed at the prelude's `read-all__bjo`. A `defbjouble` of this
    // module's keeps the entry, as checking it registers its own pair.
    //
    // And for `BlockingNames`, keyed by name as well: the blocking lint would
    // report this module's `read-all` as parking because the prelude's does.
    // Whether an own definition parks is for the call graph to find out.
    let ownDoubles =
        decls |> List.choose (function DDefDouble(n, _, _, _, _) -> Some n | _ -> None) |> Set.ofList

    let env =
        if ownDefinitions.IsEmpty then
            env
        else
            { env with
                Registry =
                    { env.Registry with
                        CaseSpellings = env.Registry.CaseSpellings |> Map.filter (fun name _ -> not (Set.contains name ownDefinitions))
                        ImportAliases =
                            env.Registry.ImportAliases
                            // A trait method's and a constructor's bare name
                            // is a spelling too, and goes for the same reason.
                            |> Map.filter (fun name alias ->
                                not (
                                    (alias.Kind = AliasDef
                                     || alias.Kind = AliasMethod
                                     || alias.Kind = AliasConstructor)
                                    && Set.contains name ownDefinitions
                                ))
                        DoubleDefs =
                            env.Registry.DoubleDefs
                            |> Map.filter (fun name _ ->
                                Set.contains name ownDoubles || not (Set.contains name ownDefinitions))
                        BlockingNames = Set.difference env.Registry.BlockingNames ownDefinitions
                        WaitingNames = Set.difference env.Registry.WaitingNames ownDefinitions
                        RaisingNames =
                            env.Registry.RaisingNames
                            |> Map.filter (fun name _ -> not (Set.contains name ownDefinitions)) } }

    // The promises of `#:non-blocking` and `#:elsewhere param`, for the lint
    // of a call that parks (`EffectGraph`). Each is on a function that this
    // module defines.
    let env =
        let argumentsOf (name: Name) =
            decls
            |> List.tryPick (function
                | DDefun(n, args, _, _, _)
                | DDefDouble(n, args, _, _, _) when n = name -> Some args
                | _ -> None)

        let parametersOf (name: Name) = argumentsOf name |> Option.map mandatoryNames

        let needsDefinition (marker: string) (name: Name) (r: Range) =
            match parametersOf name with
            | Some parameters -> parameters
            | None ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: #:%s{marker} is on the signature of '%s{Name.text name}', and this module does not define a function '%s{Name.text name}'. The marker is for a defun, a defbjo or a defbjouble."

        let nonBlocking =
            decls
            |> List.choose (function
                | DNonBlocking(name, r) ->
                    needsDefinition "non-blocking" name r |> ignore
                    Some name
                | _ -> None)

        let elsewhere =
            decls
            |> List.choose (function
                | DElsewhere(name, parameter, r) ->
                    let parameters = needsDefinition $"elsewhere %s{Name.text parameter}" name r

                    // A rest parameter's arguments come after the positional
                    // ones at a call, so a position could not be counted from
                    // the last argument.
                    if (argumentsOf name).Value |> List.exists (function RestArg _ -> true | _ -> false) then
                        failwithf
                            $"Type Error at %s{Lexer.formatPos r}: #:elsewhere is on the signature of '%s{Name.text name}', which has a #:rest parameter. The marker is not supported on such a function."

                    match List.tryFindIndex ((=) parameter) parameters with
                    | Some index -> Some(name, parameters.Length - 1 - index)
                    | None ->
                        let written = parameters |> List.map (fun p -> "'" + Name.text p + "'") |> String.concat ", "

                        let has =
                            if parameters.IsEmpty then
                                "has no positional parameter"
                            else
                                $"has the positional parameters %s{written}"

                        failwithf
                            $"Type Error at %s{Lexer.formatPos r}: #:elsewhere names '%s{Name.text parameter}', and '%s{Name.text name}' %s{has}. The marker names the positional parameter that takes the function run on another thread; a keyword or rest parameter cannot be named."
                | _ -> None)

        if nonBlocking.IsEmpty && elsewhere.IsEmpty then
            env
        else
            let ownElsewhere =
                elsewhere
                |> List.groupBy fst
                |> List.fold
                    (fun acc (name, group) -> Map.add ("", name) (group |> List.map snd |> List.sort) acc)
                    env.Registry.ElsewhereParams

            { env with
                Registry =
                    { env.Registry with
                        NonBlockingNames = Set.union env.Registry.NonBlockingNames (Set.ofList nonBlocking)
                        ElsewhereParams = ownElsewhere } }

    // The bare names of this module's traits and their methods, before
    // anything is checked: a signature's where clause, a forward declaration
    // and an impl above the trait all name a trait by its bare name, and
    // resolve it to the key through this. Filed over an import's spelling of
    // the same name, as a module's own type is (rule 1).
    let env =
        { env with
            Registry =
                traitSpellings
                |> List.fold
                    (fun acc (bare, key, kind) ->
                        addSpelling
                            bare
                            { OriginModule = moduleName
                              OriginalName = key
                              Kind = kind
                              IsMethod = false
                              IsMutable = false }
                            acc)
                    env.Registry }

    let finalEnv, finalSigs, typedDecls =
        checkDeclGroup
            { env with
                CurrentModule = moduleName
                Registry = { env.Registry with UnitTable = { env.Registry.UnitTable with Current = moduleName } } }
            sigs
            decls

    // Every name this module defines is also reachable as
    // `Module_Module::name`.
    //
    // That spelling is what a macro expansion uses for a binding of the
    // macro's own module: the expansion lands somewhere else, where a local
    // of the same name would otherwise take it over. `Codegen` already
    // emits `::` as a class-qualified reference and `AlphaRename` already
    // refuses to touch one, so the only thing missing was somewhere to look
    // it up.
    //
    // Restricted to what the module actually defines rather than to
    // everything in scope at its end, so `Foo_Module::print` is not a name
    // just because `Foo` imported the prelude.
    //
    // The name to look the binding up under and the name to qualify it as
    // are two things: they differ for an import brought in under a
    // modifier, where the qualified spelling has to name the member the
    // origin's class actually defines.
    let definedHere =
        decls
        |> List.collect (function
            | DDef(n, _, _)
            | DDefMutable(n, _, _) -> [ n, Name.ofString(Naming.qualifiedBinding moduleName (Name.text n)) ]
            | DExtern(visible, origin, _, _, _) ->
                // A facade's re-export lives in another module's class, so
                // its qualified spelling names that one.
                let m = if origin.OriginModule = "" then moduleName else origin.OriginModule
                [ visible, Name.ofString(Naming.qualifiedBinding m (Name.text origin.OriginalName)) ]
            | DDefun(n, _, _, _, _) -> [ n, Name.ofString(Naming.qualifiedBinding moduleName (Name.text n)) ]
            | DDefTuple(ns, _, _) -> ns |> List.map (fun n -> n, Name.ofString(Naming.qualifiedBinding moduleName (Name.text n)))
            | DDefPattern(pattern, _, _) ->
                patternBinders pattern |> List.map (fun n -> n, Name.ofString(Naming.qualifiedBinding moduleName (Name.text n)))
            | _ -> [])

    let qualified =
        definedHere
        |> List.fold
            (fun acc (visible, qualifiedSpelling) ->
                match NameMap.tryFind visible finalEnv.Bindings with
                | Some binding -> NameMap.add qualifiedSpelling binding acc
                | None -> acc)
            finalEnv.Bindings

    // The keyword and rest metadata goes with the qualified spelling. A body
    // spliced from another module names the binding by that spelling (see
    // `AlphaRename.reachHidden`), and without the metadata a call with a rest
    // or a keyword argument does not check.
    let qualifiedMetas =
        definedHere
        |> List.fold
            (fun acc (visible, qualifiedSpelling) ->
                match NameMap.tryFind visible finalEnv.FunMetas with
                | Some meta -> NameMap.add qualifiedSpelling meta acc
                | None -> acc)
            finalEnv.FunMetas

    { finalEnv with
        Bindings = qualified
        FunMetas = qualifiedMetas
        CurrentModule = env.CurrentModule },
    finalSigs,
    [ TModule(Name.ofString moduleName, typedDecls, r) ]

// `(:alias new old)`. A second spelling of a binding or a macro already in
// scope, sharing the original's scheme, keyword and rest metadata, and
// mutability — `set!` through one writes to the original's cell, because
// codegen resolves the alias to it rather than emitting a copy.
//
// Types, traits and constructors are refused. A type has `type` aliases of
// its own, and a constructor follows its type: neither is a binding, so
// neither could share one.
and private checkAlias (env: Env) (sigs: Sigs) (newName: Name) (oldName: Name) (r: Range) : Env * Sigs * TDecl list =
    let where = Lexer.formatPos r

    // Through the table first, so that aliasing a *prefixed* type or trait
    // is refused for what it is rather than reported as unbound.
    let target = originalName env.Registry oldName

    let isConstructor =
        env.Registry.Unions
        |> Map.exists (fun _ (_, cases) -> cases |> List.exists (fun (c, _) -> c = target))

    if Map.containsKey (originalTraitName env.Registry oldName) env.Registry.Traits then
        failwithf
            $"Alias Error: '%s{Name.text oldName}' at %s{where} is a trait, and (:alias ...) makes a second spelling of a def or a macro. Import the module that declares it with (prefix-types ...) to change what its traits are called."

    let typeTarget = originalTypeName env.Registry oldName

    if
        Set.contains typeTarget env.Registry.LocalTypes
        || Map.containsKey typeTarget env.Registry.Aliases
        || Map.containsKey typeTarget env.Registry.Records
    then
        failwithf
            $"Alias Error: '%s{Name.text oldName}' at %s{where} is a type, and (:alias ...) makes a second spelling of a def or a macro. Write (type (: %s{Name.text newName} %s{Name.text oldName})) for a type, or import its module with (prefix-types ...)."

    if isConstructor then
        failwithf
            $"Alias Error: '%s{Name.text oldName}' at %s{where} is a constructor, and (:alias ...) makes a second spelling of a def or a macro. A constructor follows its type: import its module with (prefix-types ...) to change what it is called."

    match NameMap.tryFind oldName env.Bindings with
    | Some binding ->
        // Resolved through the table, so a chain of facades flattens here
        // rather than at every use. An origin module of `""` means "look it
        // up where the whole program is known": a name defined in this
        // module, or a compiler builtin with no module class at all.
        let resolution =
            match Map.tryFind oldName env.Registry.ImportAliases with
            | Some a -> { a with Kind = AliasDef }
            | None -> { OriginModule = ""; OriginalName = oldName; Kind = AliasDef; IsMethod = false; IsMutable = false }

        // `addBinding` for the reason `DExtern` uses it — a second spelling
        // is a binder, and one that lands on a trait method's name shadows
        // it. The `FunMeta` goes on *after*, since `addBinding` drops the
        // one the new name had and this is the case that wants a new one.
        let newEnv =
            addBinding
                newName
                binding
                { env with
                    Registry =
                        { env.Registry with
                            ImportAliases = Map.add newName resolution env.Registry.ImportAliases } }

        let newEnv =
            match NameMap.tryFind oldName env.FunMetas with
            | Some meta -> { newEnv with FunMetas = NameMap.add newName meta newEnv.FunMetas }
            | None -> newEnv

        newEnv, sigs, [ TAlias(newName, Some resolution, r) ]

    // A macro is not a binding. It was registered under the new name before
    // this module was parsed — it had to be, since the parser decides what a
    // head symbol means when it meets it — so there is nothing left to do.
    | None when Macro.isMacro oldName || Macro.isPatternMacro oldName || Macro.isHashMacro oldName ->
        env, sigs, [ TAlias(newName, None, r) ]

    | None ->
        failwithf
            $"Alias Error: '%s{Name.text oldName}' is not in scope at %s{where}. (:alias ...) needs a binding or a macro to make a second spelling of."

// `(import/class (Alias (: Clr.Class type #:exceptions (E ...))) ...)`
//
// Two passes, because a constructor signature is written in terms of the
// alias it is declaring — `(-> string StreamWriter)` — so the alias has to
// be a type before that signature can be resolved.
and private checkImportClass (env: Env) (sigs: Sigs) (specs: ClassImportSpec list) (r: Range) : Env * Sigs * TDecl list =
    let baseInfos = specs |> List.map classInfoOfSpec

    // The alias becomes a type alias as well as a class: that is what lets
    // an ordinary signature say `StreamWriter` and mean
    // `System.IO.StreamWriter`, with no second spelling to keep in sync.
    let registryWithAliases =
        baseInfos
        |> List.fold
            (fun (reg: TraitRegistry) info ->
                let aliasTarget = classAliasTarget info
                let reg = dropImportedTypeSpelling env.CurrentModule info.Alias reg

                { reg with
                    ClrClasses = Map.add info.Alias info reg.ClrClasses
                    Aliases = Map.add info.Alias (info.TypeParams, aliasTarget) reg.Aliases
                    // Both spellings name a type here: the alias, and the
                    // .NET name it expands to.
                    LocalTypes = reg.LocalTypes |> Set.add info.Alias |> Set.add (Name.ofString info.ClrName) })
            env.Registry

    for spec in specs do
        match spec.ConstructorType with
        | Some(TArrow(mandatory, _, _, _, _, _)) when
            mandatory
            |> List.exists (function
                | TApp((Name.Is "out"), _, _) -> true
                | _ -> false)
            ->
            failwithf
                $"Type Error at %s{Lexer.formatPos spec.Range}: constructors with out parameters are not supported. '%s{spec.ClrClass}' is imported with (out T) in its constructor signature; wrap the constructor in a C# factory method that returns the outs, or import such a method with import/extern."
        | _ -> ()

    let infos =
        List.map2
            (fun (info: ClrClassInfo) (spec: ClassImportSpec) ->
                { info with
                    CtorType = spec.ConstructorType |> Option.map (resolveTypeAnnotation registryWithAliases) })
            baseInfos
            specs

    // The declared constructor signature must name a constructor of the
    // class. It is checked here, once: a call selects its constructor by its
    // arguments, so a call can use a constructor that was not declared.
    let checkDeclaredConstructor (info: ClrClassInfo) (spec: ClassImportSpec) =
        let where = Lexer.formatPos spec.Range

        match info.CtorType with
        | Some(TFun(declaredParams, declaredResult, _)) ->
            match declaredResult with
            | TCon(name, _) when Name.text name = info.ClrName -> ()
            | other ->
                failwithf
                    $"Type Error at %s{where}: the constructor signature of '%s{Name.text info.Alias}' returns %s{DotNetInterop.showType other}. A constructor returns the class, %s{DotNetInterop.showType (classAliasTarget info)}."

            if info.TypeParams.IsEmpty then
                let clrType = DotNetInterop.resolveType $" at %s{where}" info.ClrName
                DotNetInterop.resolveConstructor where clrType declaredParams |> ignore
            else
                let definition =
                    DotNetInterop.resolveType $" at %s{where}" $"%s{info.ClrName}`%d{info.TypeParams.Length}"

                DotNetInterop.genericConstructorFits where definition declaredParams |> ignore
        | Some other ->
            failwithf
                $"Type Error at %s{where}: the constructor signature of '%s{Name.text info.Alias}' is %s{DotNetInterop.showType other}, which is not a function type."
        | None -> ()

    List.iter2 checkDeclaredConstructor infos specs

    let finalRegistry =
        infos
        |> List.fold (fun (reg: TraitRegistry) info -> { reg with ClrClasses = Map.add info.Alias info reg.ClrClasses }) registryWithAliases

    { env with Registry = finalRegistry }, sigs, [ TImportClass(infos, r) ]

// `(import/extern (alias (: Clr.Type.Member type #:exceptions (E ...))) ...)`
and private checkImportExtern (env: Env) (sigs: Sigs) (specs: ExternImportSpec list) (r: Range) : Env * Sigs * TDecl list =
    // Every target this group names, so that the note below can tell an
    // oversight from a pair.
    let importedTargets = specs |> List.map (fun s -> s.ClrTarget) |> Set.ofList

    let checkClause (spec: ExternImportSpec) : ClrExternInfo =
            let where = Lexer.formatPos spec.Range
            let split = spec.ClrTarget.LastIndexOf "."

            let kind =
                if spec.IsGet then ExternGet
                elif spec.IsSet then ExternSet
                elif spec.IsEvent then ExternEvent true
                elif spec.IsEventRemove then ExternEvent false
                else ExternMethod

            if split <= 0 || split = spec.ClrTarget.Length - 1 then
                let what =
                    match kind with
                    | ExternMethod -> "a method"
                    | ExternEvent _ -> "an event"
                    | _ -> "a property or field"

                failwithf
                    $"Syntax error at %s{where}: '%s{spec.ClrTarget}' does not name %s{what}. Write the declaring type and the member together, as in System.Console.WriteLine."

            let typeName = spec.ClrTarget.Substring(0, split)
            let memberName = spec.ClrTarget.Substring(split + 1)

            // `(out T)` parameters. Such an import is resolved here against its
            // whole signature, and may name an instance method of a generic
            // type by the type's plain name.
            let declaresOuts =
                match spec.ExplicitType with
                | Some(TArrow(mandatory, _, _, _, _, _)) ->
                    mandatory
                    |> List.exists (function
                        | TApp((Name.Is "out"), _, _) -> true
                        | _ -> false)
                | _ -> false

            if declaresOuts && kind <> ExternMethod then
                failwithf
                    $"Syntax error at %s{where}: (out T) marks an out parameter of a method, and #:get, #:set, #:event and #:event-remove name another member."

            // A generic type is written by its plain name. Its arity comes
            // from the definition that has the member.
            let clrType = DotNetInterop.resolveNamedTypeOrGeneric spec.Range typeName memberName

            // Whether the member is static or an instance one is read off
            // the metadata rather than written in the clause. There is
            // nothing an author could add — the name denotes one or the
            // other — and an instance member simply takes its receiver as
            // the alias's first argument.
            //
            // Checked at the import rather than at the first call: an
            // import that names nothing is wrong whether or not anybody got
            // around to using it.
            let existsStatic, existsInstance =
                match kind with
                | ExternMethod ->
                    DotNetInterop.hasStaticMethod clrType memberName,
                    DotNetInterop.hasInstanceMethod clrType memberName
                | ExternEvent _ ->
                    DotNetInterop.hasEvent true clrType memberName, DotNetInterop.hasEvent false clrType memberName
                | _ ->
                    DotNetInterop.hasMember true clrType memberName,
                    DotNetInterop.hasMember false clrType memberName

            // Static first, which is how C# reads `Type.Member` too. A type
            // with both under one name is vanishingly rare and the static
            // one is what the spelling says.
            let isInstance =
                if existsStatic then false
                elif existsInstance then true
                else
                    match kind with
                    | ExternMethod ->
                        failwithf
                            $"Type Error at %s{where}: '%s{clrType.FullName}' has no public method named '%s{memberName}', static or instance."
                    | ExternGet ->
                        failwithf
                            $"Type Error at %s{where}: '%s{clrType.FullName}' has no public property or field named '%s{memberName}'."
                    | ExternSet ->
                        failwithf
                            $"Type Error at %s{where}: '%s{clrType.FullName}' has no public property or field named '%s{memberName}'."
                    | ExternEvent _ ->
                        failwithf
                            $"Type Error at %s{where}: '%s{clrType.FullName}' has no public event named '%s{memberName}', static or instance."

            match kind with
            | ExternGet ->
                // Readability and writability are settled here for the same
                // reason existence is: the clause is where the claim was
                // made. The resolved type is thrown away — each use
                // re-resolves it, and there is only ever one answer.
                let memberType = DotNetInterop.resolveMemberRead where clrType memberName (not isInstance)

                if spec.IsCopy && (DotNetInterop.spanArrayViewOf memberType).IsNone then
                    failwithf
                        $"Syntax error at %s{where}: '%s{clrType.FullName}.%s{memberName}' is imported #:copy, but its type is %s{DotNetInterop.showType memberType}, not a span. #:copy only turns a span into an array. Leave it off."
            | ExternSet -> DotNetInterop.resolveMemberWrite where clrType memberName (not isInstance) |> ignore
            | ExternEvent _ ->
                DotNetInterop.resolveEvent where clrType memberName (not isInstance) |> ignore

                if clrType.IsGenericTypeDefinition then
                    failwithf
                        $"Type Error at %s{where}: '%s{spec.ClrTarget}' is an event of the generic type '%s{DotNetInterop.csharpTypeName clrType}'. #:event cannot name one yet. Use a C# shim."
            | ExternMethod ->
                checkExceptionTypes where spec.Exceptions

                // A span cannot be a task's result, and the copy of an out
                // call's answer would have to be made among its outs.
                if spec.IsCopy && spec.IsAsync then
                    failwithf
                        $"Syntax error at %s{where}: '%s{clrType.FullName}.%s{memberName}' is imported both #:async and #:copy. A task cannot answer a span, so there is nothing to copy. Leave #:copy off."

                if spec.IsCopy && declaresOuts then
                    failwithf
                        $"Type Error at %s{where}: '%s{clrType.FullName}.%s{memberName}' declares (out T) parameters and is imported #:copy. A span result is not copied for a method with out parameters. Copy it in the package's C# glue, (csharp \"glue\") in its manifest, and import that."

                if spec.IsCopy && not (DotNetInterop.hasSpanResultOverload (not isInstance) clrType memberName) then
                    failwithf
                        $"Syntax error at %s{where}: '%s{clrType.FullName}.%s{memberName}' is imported #:copy, but no overload of it answers a span. #:copy only turns a span into an array. Leave it off."

                // An awaited call's outs would be written after the await, and
                // C# forbids out parameters on an async method anyway. A
                // threaded token changes the parameter list the outs are
                // positioned in. `#:blocking` emits nothing, so it combines.
                if declaresOuts && (spec.IsAsync || spec.Cancellable) then
                    failwithf
                        $"Type Error at %s{where}: out parameters cannot be async: '%s{clrType.FullName}.%s{memberName}' declares (out T) parameters and is imported #:async or #:cancellable. A method with out parameters is synchronous in C#; import it without those flags."

                // Both of these are arity-independent, so they can be
                // answered here rather than at the first call — which is the
                // point. `#:async` on a method that returns nothing
                // awaitable is a mistake about the method, and the import is
                // where the claim was made.
                if spec.IsAsync && not (DotNetInterop.hasAwaitableOverload (not isInstance) clrType memberName) then
                    failwithf
                        $"Type Error at %s{where}: '%s{clrType.FullName}.%s{memberName}' is imported #:async, but no overload of it returns a Task or a ValueTask. An ordinary method is imported without #:async and called directly."

                if spec.IsAsync
                   && not spec.Uncancellable
                   && not (DotNetInterop.hasTokenOverload (not isInstance) clrType memberName None) then
                    failwithf
                        $"Type Error at %s{where}: '%s{clrType.FullName}.%s{memberName}' has no overload taking a System.Threading.CancellationToken, so the ambient cancellation token cannot be threaded into it.\n  Write #:uncancellable here to explicitly allow this. By default, we require all imported .NET async methods to accept a CancellationToken. If a method doesn't support cancellation, it will keep running in the background even if Bjolang has aborted the operation (e.g. if a choose block timed out). Marking it with #:uncancellable makes it obvious to developers where a background resource leak might come from."

                // §7.5's lint. A synchronous method with an `…Async` sibling
                // is almost always the wrong one to have imported: the
                // sibling does not park a pool thread, and with `#:async`
                // the call site reads identically. Said rather than
                // enforced, because there are real reasons to want the
                // synchronous one — a startup path with no fiber in sight,
                // say — and being told the name is enough to make the choice
                // deliberate.
                let hasSibling =
                    if isInstance then
                        DotNetInterop.hasInstanceMethod clrType (memberName + "Async")
                    else
                        DotNetInterop.hasStaticMethod clrType (memberName + "Async")

                // Unless the sibling is imported here too, which is what the
                // `#:sync` half of a `defbjouble` looks like: the pair is
                // the point, and the advice has already been taken two
                // clauses down. Telling someone to do the thing they have
                // visibly done is how a note stops being read.
                let siblingImported = Set.contains (spec.ClrTarget + "Async") importedTargets

                if not spec.IsAsync && hasSibling && not siblingImported then
                    Diagnostics.progress
                        $"Note at %s{where}: '%s{clrType.FullName}.%s{memberName}' has an async sibling, '%s{memberName}Async'. The synchronous one parks a thread; importing the sibling with #:async does not, and the call site reads the same either way (§7.5)."

                if spec.Uncancellable && not (spec.IsAsync || spec.Cancellable) then
                    failwithf
                        $"Syntax error at %s{where}: #:uncancellable says not to thread the ambient cancellation token into this call, but without #:async or #:cancellable there is no token to thread and nothing to cancel."

                if spec.Cancellable && spec.IsAsync then
                    failwithf
                        $"Syntax error at %s{where}: #:cancellable is what #:async already does — the ambient token is threaded into every #:async call that has an overload to take it. Write one or the other."

                // The two say opposite things about the same call. An
                // `#:async` import compiles to an await, which is a fiber
                // giving its thread back; `#:blocking` says the thread is
                // held. A call does one or the other.
                if spec.IsBlocking && spec.IsAsync then
                    failwithf
                        $"Syntax error at %s{where}: '%s{clrType.FullName}.%s{memberName}' is imported both #:async and #:blocking, and those are opposites. An #:async call compiles to an await and hands its thread back; a #:blocking one holds it. Write whichever the method actually does."

                if spec.Cancellable && not (DotNetInterop.hasTokenOverload (not isInstance) clrType memberName None) then
                    failwithf
                        $"Type Error at %s{where}: '%s{clrType.FullName}.%s{memberName}' is imported #:cancellable, but no overload of it takes a System.Threading.CancellationToken. There is nothing to thread."

            // The binding's type, the type arguments, and the outs of an out
            // import. It is resolved here, like a generic method, whether or
            // not the method is generic: the declaration is what picks the
            // overload, and the call site has no outs to pick it by.
            let outImport =
                match spec.ExplicitType with
                | Some(TArrow(mandatory, keywords, restOpt, ret, _, _)) when declaresOuts ->
                    if not keywords.IsEmpty || restOpt.IsSome then
                        failwithf
                            $"Type Error at %s{where}: '%s{Name.text spec.Alias}' declares (out T) parameters and keyword or rest parameters. A .NET method's parameters are positional, so an out import lists them in C# order."

                    let items =
                        mandatory
                        |> List.map (function
                            | TApp((Name.Is "out"), [ inner ], _) -> resolveTypeAnnotation env.Registry inner, true
                            | other -> resolveTypeAnnotation env.Registry other, false)

                    let receiver, methodItems =
                        if not isInstance then
                            None, items
                        else
                            match items with
                            | (_, true) :: _ ->
                                failwithf
                                    $"Type Error at %s{where}: '%s{Name.text spec.Alias}' names the instance method '%s{clrType.FullName}.%s{memberName}', whose first argument is its receiver, and declares that as (out T). The receiver is read, never written."
                            | (recv, false) :: rest -> Some recv, rest
                            | [] ->
                                failwithf
                                    $"Type Error at %s{where}: '%s{Name.text spec.Alias}' names the instance method '%s{clrType.FullName}.%s{memberName}', whose receiver is its first argument, but its declared type takes none."

                    let result = resolveTypeAnnotation env.Registry ret

                    let resolved =
                        DotNetInterop.resolveOutMethod where (not isInstance) clrType memberName receiver methodItems result

                    let bindingParams = (Option.toList receiver) @ resolved.ParameterTypes

                    Some(TFun(bindingParams, result, ESync), resolved.TypeArguments, resolved.Outs, resolved.Member)
                | _ -> None

            let declaredType =
                match outImport with
                | Some(binding, _, _, _) -> Some binding
                | None -> spec.ExplicitType |> Option.map (resolveTypeAnnotation env.Registry)

            // A member whose overloads are *all* generic definitions is
            // resolved here, once, against the signature — and a member with
            // even one ordinary overload keeps being resolved per call site
            // from its argument types, exactly as before. Which of the two a
            // name gets is a property of the .NET method group rather than
            // of anything written in the clause.
            //
            // A group with both kinds is resolved here too when the signature
            // names one of its generic definitions and none of its ordinary
            // overloads: see `tryResolveMixedGenericMethod`.
            //
            // An `#:async` import is resolved by what its Task answers, and
            // one that threads the ambient token by a method that takes it
            // after the declared parameters. The call site reads the same two
            // facts back off the clause, in `genericExternMeta`.
            let awaited = spec.IsAsync
            let threadsToken = (spec.IsAsync || spec.Cancellable) && not spec.Uncancellable

            // The binding's type, from the declared one and the answer of the
            // generic method resolved against it.
            //
            // A method that answers nothing keeps the *interop* void as its
            // type, not the unit the signature spells it with. The two are the
            // same thing to a reader and not to the emitter: a void call is a
            // statement, and a unit is a value C# would have to produce.
            //
            // A span answer is matched by a declared array, because a span
            // parameter is. The binding answers that array under `#:copy`,
            // which the call makes; without it, a span is not a Bjolang value
            // and the import is refused.
            let normalize (declaredParams: HMType list) (declaredReturn: HMType) (resolvedReturn: HMType) =
                match DotNetInterop.spanArrayViewOf resolvedReturn with
                | Some array when spec.IsCopy ->
                    if array = declaredReturn then declaredType
                    else Some(TFun(declaredParams, array, ESync))
                | Some _ when resolvedReturn <> declaredReturn ->
                    failwithf
                        $"Type Error at %s{where}: '%s{clrType.FullName}.%s{memberName}' answers a %s{DotNetInterop.showType resolvedReturn}, not an array. Declare the result as %s{DotNetInterop.showType resolvedReturn} to use the span in place, or write #:copy in the clause to answer a new array with a copy of its elements."
                | _ when resolvedReturn = declaredReturn -> declaredType
                | _ -> Some(TFun(declaredParams, resolvedReturn, ESync))

            let mixedGeneric () =
                match declaredType with
                | Some(TFun(declaredParams, declaredReturn, _)) ->
                    let methodParams =
                        if not isInstance then Some declaredParams
                        else
                            match declaredParams with
                            | _ :: rest -> Some rest
                            | [] -> None

                    methodParams
                    |> Option.bind (fun ps ->
                        DotNetInterop.tryResolveMixedGenericMethod
                            where (not isInstance) clrType memberName ps declaredReturn awaited threadsToken)
                    |> Option.map (fun resolved ->
                        Some resolved.TypeArguments,
                        normalize declaredParams declaredReturn resolved.ReturnType,
                        (resolved.StringIns, resolved.StringResult),
                        resolved.Member)
                | _ -> None

            // The type arguments, the binding's type, and for a generic method
            // the .NET strings its call converts.
            let noStrings = ([], None)

            // A member of a generic type definition, as
            // `ReadOnlyMemory<T>.Slice`, is resolved here against its
            // declared signature, which gives the type's arguments.
            let genericOwner = clrType.IsGenericTypeDefinition

            let genericMember () =
                let declared =
                    match declaredType with
                    | Some t -> t
                    | None ->
                        failwithf
                            $"Type Error at %s{where}: '%s{spec.ClrTarget}' is a member of the generic type '%s{DotNetInterop.csharpTypeName clrType}', so this import needs a declared signature. The signature gives the type arguments. Write one, as in (: %s{spec.ClrTarget} (-> (MyType %%a) ...))."

                if not isInstance && kind <> ExternMethod then
                    failwithf
                        $"Type Error at %s{where}: '%s{spec.ClrTarget}' is a static property or field of the generic type '%s{DotNetInterop.csharpTypeName clrType}'. import/extern cannot name one yet. Use a static method of the type, or a C# shim."

                match kind, declared with
                | ExternGet, TFun([ receiver ], memberType, _) ->
                    let own, resolved = DotNetInterop.resolveMemberReadInfo where clrType memberName false

                    DotNetInterop.resolveGenericTypeMember where clrType memberName own (Some receiver) memberType
                    |> ignore

                    Some [], [], declaredType, noStrings, Some resolved
                | ExternSet, TFun([ receiver; memberType ], _, _) ->
                    let own, _, resolved = DotNetInterop.resolveMemberWriteClr where clrType memberName false

                    DotNetInterop.resolveGenericTypeMember where clrType memberName own (Some receiver) memberType
                    |> ignore

                    Some [], [], declaredType, noStrings, Some resolved
                | ExternGet, _ ->
                    failwithf
                        $"Type Error at %s{where}: '%s{Name.text spec.Alias}' reads a property of a generic type, so its declared type is a function of the receiver, as (-> (MyType %%a) int)."
                | ExternSet, _ ->
                    failwithf
                        $"Type Error at %s{where}: '%s{Name.text spec.Alias}' writes a property of a generic type, so its declared type is a function of the receiver and the value, as (-> (MyType %%a) int void)."
                | ExternEvent _, _ ->
                    failwithf
                        $"Type Error at %s{where}: '%s{spec.ClrTarget}' is an event of a generic type, which #:event cannot name yet."
                | ExternMethod, TFun(declaredParams, declaredReturn, _) ->
                    let receiver, methodParams =
                        if not isInstance then
                            None, declaredParams
                        else
                            match declaredParams with
                            | recv :: rest -> Some recv, rest
                            | [] ->
                                failwithf
                                    $"Type Error at %s{where}: '%s{Name.text spec.Alias}' names the instance method '%s{DotNetInterop.csharpTypeName clrType}.%s{memberName}', whose receiver is its first argument, but its declared type takes none."

                    let resolved =
                        DotNetInterop.resolveGenericMethod
                            where
                            (not isInstance)
                            clrType
                            memberName
                            receiver
                            methodParams
                            declaredReturn
                            awaited
                            threadsToken

                    Some resolved.TypeArguments,
                    resolved.DeclaringTypeArguments,
                    normalize declaredParams declaredReturn resolved.ReturnType,
                    (resolved.StringIns, resolved.StringResult),
                    Some(resolved.Member :> System.Reflection.MemberInfo)
                | ExternMethod, _ ->
                    failwithf
                        $"Type Error at %s{where}: '%s{Name.text spec.Alias}' names a method, so its declared type has to be a function type."

            let genericTypeArgs, declaringTypeArgs, declaredType, (stringIns, stringResult), clauseMember =
                match outImport with
                | Some(_, typeArgs, _, m) -> Some typeArgs, [], declaredType, noStrings, Some(m :> System.Reflection.MemberInfo)
                | None when genericOwner -> genericMember ()
                | None when kind <> ExternMethod -> None, [], declaredType, noStrings, None
                | None when not (DotNetInterop.isGenericOnlyMethod (not isInstance) clrType memberName) ->
                    match mixedGeneric () with
                    | Some(typeArgs, declared, strings, m) -> typeArgs, [], declared, strings, Some(m :> System.Reflection.MemberInfo)
                    | None -> None, [], declaredType, noStrings, None
                | None ->
                    match declaredType with
                    | Some(TFun(declaredParams, declaredReturn, _)) ->
                        // The receiver is the alias's first parameter and
                        // none of the method's, so it comes off before
                        // reflection sees the signature.
                        let methodParams =
                            if not isInstance then
                                declaredParams
                            else
                                match declaredParams with
                                | _ :: rest -> rest
                                | [] ->
                                    failwithf
                                        $"Type Error at %s{where}: '%s{Name.text spec.Alias}' names the instance method '%s{clrType.FullName}.%s{memberName}', whose receiver is its first argument, but its declared type takes none."

                        let resolved =
                            DotNetInterop.resolveGenericMethod
                                where
                                (not isInstance)
                                clrType
                                memberName
                                None
                                methodParams
                                declaredReturn
                                awaited
                                threadsToken

                        Some resolved.TypeArguments,
                        [],
                        normalize declaredParams declaredReturn resolved.ReturnType,
                        (resolved.StringIns, resolved.StringResult),
                        Some(resolved.Member :> System.Reflection.MemberInfo)
                    | Some _ ->
                        failwithf
                            $"Type Error at %s{where}: '%s{Name.text spec.Alias}' names a method, so its declared type has to be a function type."
                    | None ->
                        failwithf
                            $"Type Error at %s{where}: '%s{clrType.FullName}.%s{memberName}' is generic, so this import needs a declared signature — that is where its type arguments come from. Write one, as in (: %s{spec.ClrTarget} (-> (Set %%a) %%a (Set %%a)))."

            match spec.Raises with
            | Raises names -> checkRaisesTypes where names
            | Undeclared
            | NoRaise -> ()

            { Alias = spec.Alias
              // A generic definition by the name it was written with, which
              // is what `externTarget` and the published clause read back.
              ClrType =
                if clrType.IsGenericTypeDefinition then
                    DotNetInterop.clrTypeName clrType
                else
                    clrType.FullName
              MemberName = memberName
              Kind = kind
              IsInstance = isInstance
              DeclaredType = declaredType
              GenericTypeArgs = genericTypeArgs
              DeclaringTypeArgs = declaringTypeArgs
              Outs = outImport |> Option.map (fun (_, _, outs, _) -> outs)
              StringIns = stringIns
              StringResult = stringResult
              Member = clauseMember
              Exceptions = spec.Exceptions
              IsAsync = spec.IsAsync
              Uncancellable = spec.Uncancellable
              Cancellable = spec.Cancellable
              IsBlocking = spec.IsBlocking
              UsesType = spec.UsesType
              IsCopy = spec.IsCopy
              Raises = spec.Raises }

    // One clause's failure costs that clause, as one declaration's does in a
    // group: the others are bound, and the failed alias is a placeholder, so
    // its uses are not reported again as unknown names.
    let checkedClauses =
        specs
        |> List.map (fun spec ->
            spec, Diagnostics.recover "type check" (Some spec.Range) None (fun () -> Some(checkClause spec)))

    let infos = checkedClauses |> List.choose snd

    let failed =
        checkedClauses
        |> List.choose (fun (spec, info) -> if info.IsNone then Some spec.Alias else None)

    Diagnostics.poison (failed |> List.map Name.text)

    let newRegistry =
        infos
        |> List.fold
            (fun (reg: TraitRegistry) info ->
                { reg with
                    ClrExterns = Map.add info.Alias info reg.ClrExterns
                    ExternOrigins = Map.add info.Alias env.CurrentModule reg.ExternOrigins })
            env.Registry

    // The alias takes its name over from an import, as a `defun` does (rule 1
    // of MODULES.org). A call reaches an extern only where no binding has the
    // name, so that a local shadows it; an imported binding left in place
    // would shadow this module's own import instead. A prelude that gains a
    // function of the same name then broke the module.
    //
    // The registry's tables keyed by name lose the import's entry too, as for
    // a module's own definition. `ImportAliases` is what an inline template's
    // qualification reads: left in place, a copy of a body that calls the
    // alias called the import's function instead, and its type did not match.
    let shadowing =
        infos
        |> List.fold
            (fun (acc: Env) info ->
                { acc with
                    Bindings = NameMap.remove info.Alias acc.Bindings
                    FunMetas = NameMap.remove info.Alias acc.FunMetas
                    TraitMethodNames = Set.remove info.Alias acc.TraitMethodNames
                    Registry =
                        { acc.Registry with
                            ImportAliases =
                                match Map.tryFind info.Alias acc.Registry.ImportAliases with
                                | Some alias when alias.Kind = AliasDef -> Map.remove info.Alias acc.Registry.ImportAliases
                                | _ -> acc.Registry.ImportAliases
                            DoubleDefs = Map.remove info.Alias acc.Registry.DoubleDefs
                            BlockingNames = Set.remove info.Alias acc.Registry.BlockingNames
                            WaitingNames = Set.remove info.Alias acc.Registry.WaitingNames
                            RaisingNames = Map.remove info.Alias acc.Registry.RaisingNames } })
            { env with Registry = newRegistry }

    let withPlaceholders =
        failed
        |> List.fold
            (fun (acc: Env) alias -> addBinding alias { Scheme = Scheme([ (Name.ofString "a") ], [], TVar (Name.ofString "a")); IsMutable = false } acc)
            shadowing

    withPlaceholders, sigs, (if infos.IsEmpty then [] else [ TImportExtern(infos, r) ])

and private checkReExport (env: Env) (sigs: Sigs) (names: Name list) (r: Range) : Env * Sigs * TDecl list =
    // A re-exported name was defined elsewhere and already carries a
    // signature from there, so the local-signature rule `export` enforces
    // cannot apply. What can be checked is that the name is actually in
    // scope here — otherwise the module would advertise something it does
    // not have.
    //
    // A *type* is here too, and it is a different thing from a binding in
    // every respect but the one that matters: it is in scope, and the
    // module wants its importers to be able to write the name. It has no
    // signature to carry and is not in `Bindings` at all, so what crosses
    // is the spelling together with the declaration it stands for — under
    // the key its own module gave it, so that there is one type and not
    // two. See `ModuleMetadata.ReExportedType`, which is where the
    // reasoning about the key lives.
    //
    // Exporting a union exports its cases, and re-exporting one does too:
    // a union that arrives without its cases is a type nothing can take
    // apart, and the cases travel inside the declaration rather than as
    // eleven more names to have written.
    let where = Lexer.formatPos r

    // A method of a trait that is keyed, which is every trait outside the
    // standard library, is bound under its key, `fruit__weigh`, and the name
    // source writes is a spelling of it in `ImportAliases`. It is in scope as
    // much as a binding is, and re-exporting it publishes its trait: a trait
    // travels with its methods (`Exports.exportedTraits`). A standard trait's
    // method is bound under its bare name, which is why `(re-export = compare)`
    // never needed this.
    //
    // A method of a trait this module declares is published by `export`, as a
    // type it declares is, and is refused here for the same reason.
    let isTraitMethodSpelling (name: Name) =
        match Map.tryFind name env.Registry.ImportAliases with
        | Some alias when
            alias.Kind = AliasMethod
            && (Set.contains alias.OriginalName env.TraitMethodNames
                || NameMap.containsKey alias.OriginalName env.Bindings)
            ->
            match Map.tryFind alias.OriginalName env.Registry.TraitMethods with
            | Some traitKey when Naming.traitKey env.CurrentModule (Naming.bareTraitName (Name.text traitKey)) = Name.text traitKey ->
                failwithf
                    "Re-export Error: '%s' at %s is a method of '%s', a trait this module declares, and (re-export ...) publishes a name this module imported. Write (export %s)."
                    (Name.text name)
                    where
                    (Naming.bareTraitName (Name.text traitKey))
                    (Name.text name)
            | _ -> true
        | _ -> false

    // An imported (import/extern ...) alias, such as `int-max` from a module
    // that exports it, arrives as an import of its own and is in
    // `ClrExterns`, not in `Bindings`. `Exports` publishes a re-exported one
    // as the import it is.
    let isExternAlias (name: Name) = Map.containsKey name env.Registry.ClrExterns

    for name in names do
        if not (NameMap.containsKey name env.Bindings) && not (isTraitMethodSpelling name) && not (isExternAlias name) then
            let keyed = originalTypeName env.Registry name

            if Set.contains keyed env.Registry.LocalTypes then
                // A type this module declared is published by `export`,
                // which publishes the declaration. Re-exporting one would
                // be the same declaration written twice under one key.
                if keyed = Name.ofString(Naming.typeKey env.CurrentModule (Name.text name)) then
                    failwithf
                        "Re-export Error: '%s' at %s is a type this module declares, and (re-export ...) publishes a name this module imported. Write (export %s)."
                        (Name.text name)
                        where
                        (Name.text name)
            elif Map.containsKey (originalTraitName env.Registry name) env.Registry.Traits then
                failwithf
                    "Re-export Error: '%s' at %s is a trait. A trait travels with its methods, so re-export one of them and the whole trait crosses with it."
                    (Name.text name)
                    where
            elif Map.containsKey name env.Registry.ClrClasses then
                failwithf
                    "Re-export Error: '%s' at %s is an (import/class ...) alias of this module's, and an alias is a name for a .NET class rather than something imported. Write (export %s), or import the class here as well."
                    (Name.text name)
                    where
                    (Name.text name)
            else
                failwithf
                    "Re-export Error: '%s' is not in scope at %s. A re-exported name must be a binding or a type this module imported."
                    (Name.text name)
                    where

    env, sigs, [ TReExport(names, r) ]

and private checkExtern (env: Env) (sigs: Sigs) (name: Name) (declaredOrigin: ImportAlias) (ftype: FType) (whereClause: MemberConstraint list) (r: Range) : Env * Sigs * TDecl list =
    // An unfilled origin module means "the module this declaration is in",
    // which is only knowable here. A filled one is a facade's: the module
    // publishing the name generated no code for it.
    let origin =
        if declaredOrigin.OriginModule = "" then
            { declaredOrigin with OriginModule = env.CurrentModule }
        else
            declaredOrigin

    let t = resolveTypeAnnotation env.Registry ftype
    let scheme = generalize env t
    let (Scheme(vars, _, schemeType)) = scheme
    // Add constraints from DLL metadata, which names each trait by its key.
    let constraints =
        signatureConstraints Keyed env.Registry (resolveTypeAnnotation env.Registry) $"'%s{Name.text name}'" whereClause

    let vars = vars @ pinOnlyVars env.Registry vars constraints
    let schemeWithConstraints = Scheme(vars, constraints, schemeType)
    // The same hazard as a top-level definition over a method, arriving by
    // a different route and with nothing in this file to point at — so the
    // module it came from is the location, which is where the fix is.
    match Map.tryFind name env.Registry.TraitMethods with
    | Some traitName when Set.contains name env.TraitMethodNames ->
        Diagnostics.warn
            $"'%s{Name.text name}' is imported from '%s{Naming.moduleNameOfPath origin.OriginModule}' and is a method of the trait '%s{Name.text traitName}', so the import binds over it. A call to '%s{Name.text name}' in this module reaches the imported binding rather than dispatching. Import that module with (except ... %s{Name.text name}) or (rename ... (%s{Name.text name} another-name)) if that is not what you meant."
    | _ -> ()

    // Through `addBinding`, because an import is a binder like any other.
    // Writing `Bindings` directly left the name in `TraitMethodNames`, so a
    // module that bound over `sign` and exported it published a binding the
    // importer resolved and then never called: every `(sign x)` over there
    // went on dispatching `Num`. That is the bug shadowing was supposed to
    // have fixed, surviving across a module boundary.
    // Assignable only in a REPL entry, whose earlier entries are other modules
    // of the same session. In a file only the defining module writes a
    // `def/mutable`; `InferExpr`'s `ESet` says so when it is tried.
    let newEnv =
        addBinding
            name
            { Scheme = schemeWithConstraints
              IsMutable = origin.IsMutable && TypeEnv.compilingReplEntry.Value }
            env

    // Every imported binding gets a table entry, whether or not a modifier
    // renamed it. The degenerate one carries no new spelling but does carry
    // the module the name came from, which is what an `(:alias ...)` of it
    // needs to resolve to a qualified reference — and what makes a facade
    // of a facade flatten, since the entry already holds the ultimate
    // origin rather than the module it was read from.
    let newEnv =
        { newEnv with
            Registry =
                { newEnv.Registry with
                    ImportAliases = Map.add name origin newEnv.Registry.ImportAliases } }

    // Keyword and rest metadata travels with an imported signature too.
    // Without it a call that passes a keyword argument, or omits an optional
    // one, has nothing to resolve against, and the flat function type
    // refuses to unify with the shorter argument list the caller wrote.
    let newEnv =
        match ftype with
        | TArrow(mandatory, keywords, restOpt, _, _, _) ->
            let funMeta =
                { MandatoryCount = mandatory.Length
                  KeywordParams =
                    keywords |> List.map (fun (n, ft) -> n, resolveTypeAnnotation env.Registry ft)
                  RestParam = restOpt |> Option.map (resolveTypeAnnotation env.Registry) }

            { newEnv with FunMetas = NameMap.add name funMeta newEnv.FunMetas }
        | _ -> newEnv

    newEnv, sigs, [ TExtern(name, origin, ftype, r) ]

/// Checks the pending implementations (`TraitRegistry.PendingImpls`) whose
/// trait is registered now, after the declarations `decls`.
and private attachPending (env: Env) (sigs: Sigs) (decls: TDecl list) : Env * Sigs * TDecl list =
    let ready =
        env.Registry.PendingImpls
        |> Map.filter (fun key _ -> Map.containsKey key env.Registry.Traits)

    if ready.IsEmpty then
        env, sigs, decls
    else
        let env =
            { env with
                Registry =
                    { env.Registry with
                        PendingImpls = Map.fold (fun pending key _ -> Map.remove key pending) env.Registry.PendingImpls ready } }

        ready
        |> Name.entriesByText
        |> List.collect snd
        |> List.fold
            (fun (env, sigs, decls) impl ->
                let env, sigs, more = checkDeclNode env sigs impl
                env, sigs, decls @ more)
            (env, sigs, decls)

and private checkTrait (env: Env) (sigs: Sigs) (traitName: Name) (implementorVar: Name) (holeArity: int) (assocTypes: Name list) (signatures: (Name * FType * MemberConstraint list) list) (defaults: Decl list) (clrSpec: (string * FType list * (Name * string) list) option) (supers: MemberConstraint list) (r: Range) : Env * Sigs * TDecl list =
    // The member constraints ride the signature list; split them off here
    // so the many readers of `(name, type)` pairs below keep their shape.
    let memberWheres: Map<Name, Ast.MemberConstraint list> =
        signatures
        |> List.choose (fun (name, _, cs) -> if List.isEmpty cs then None else Some(name, cs))
        |> Map.ofList

    let signatures = signatures |> List.map (fun (name, fType, _) -> name, fType)
    // The kind is derived, not declared: an implementor written applied to
    // arguments cannot be an interface, because there is no C# interface
    // that abstracts over a type constructor.
    let kind = if holeArity > 0 then InlineTrait else InterfaceTrait

    // A trait that stands for a .NET interface. Everything about it is
    // checked here rather than at a use site: the interface is named in
    // this declaration, so this is the only place a diagnostic can point at
    // where the name was written. See `Docs/Numerics.org`.
    let clrConstraint =
        clrSpec
        |> Option.map (fun (ifaceName, argExprs, memberSpecs) ->
            let args = argExprs |> List.map (resolveTypeAnnotation env.Registry)

            if holeArity > 0 then
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' applies its implementor, so it is inline-only and cannot stand for a .NET interface. A C# interface cannot abstract over a type constructor, which is the same reason the trait is inline-only."

            if not assocTypes.IsEmpty then
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' stands for a .NET interface and cannot declare associated types. There is no implementation to bind one in — the interface is the implementation."

            if not defaults.IsEmpty then
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' stands for a .NET interface and cannot give default method bodies. There is no implementation for one to land in."

            // The constraint has to *say* something about the implementor,
            // or a `(where ...)` on it constrains nothing and the C# clause
            // would name a type parameter the method does not have.
            let implVar = Name.ofString("'" + Name.text implementorVar)

            if not (args |> List.exists (fun a -> freeTVars env.Registry a |> List.contains implVar)) then
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' stands for '%s{ifaceName}' but never applies it to %%%s{Name.text implementorVar}, so a constraint on it would say nothing about the implementor. Write (#:clr-constraint (%s{ifaceName} %%%s{Name.text implementorVar}))."

            let iface =
                match DotNetInterop.tryResolveGenericInterface ifaceName args.Length with
                | Some t -> t
                | None ->
                    let applied =
                        if args.IsEmpty then ifaceName else $"%s{ifaceName} at %d{args.Length} type argument(s)"

                    failwithf
                        $"Interop Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' stands for '%s{applied}', which is not a .NET interface this compiler can find. Names must be fully qualified, as in System.Numerics.INumber, and the number of arguments has to be the number the interface declares."

            // Every method must say which member it is. There is no
            // implementation to fall back on and no default body to inherit,
            // so a method without one names nothing at all.
            let memberMap = Map.ofList memberSpecs

            for (mName, _) in signatures do
                if not (Map.containsKey mName memberMap) then
                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text mName}' is a method of '%s{Name.text traitName}', which stands for the .NET interface '%s{ifaceName}', so it has to say which member of it to call. Write (: %s{Name.text mName} ... #:clr-member SomeMember)."

            let declared = signatures |> List.map fst |> Set.ofList

            for (mName, _) in memberSpecs do
                if not (Set.contains mName declared) then
                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' binds a #:clr-member for '%s{Name.text mName}', which it does not declare. Add (: %s{Name.text mName} ...) to the trait, or remove the binding."

            // Resolved against the interface here, where the diagnostic can
            // point at the declaration. Whether the member is static is
            // read rather than written: the metadata already knows.
            let members =
                memberSpecs
                |> List.map (fun (mName, memberName) ->
                    match DotNetInterop.tryFindInterfaceMember iface memberName with
                    | Some kind ->
                        mName,
                        { MemberName = memberName
                          IsStatic = (kind = DotNetInterop.StaticMember) }
                    | None ->
                        let available =
                            DotNetInterop.interfaceMemberNames iface |> String.concat ", "

                        failwithf
                            $"Interop Error at %s{Lexer.formatPos r}: '%s{ifaceName}' has no member '%s{memberName}', named by '%s{Name.text mName}' in trait '%s{Name.text traitName}'. It offers: %s{available}.")
                |> Map.ofList

            { InterfaceName = ifaceName
              Args = args
              Members = members })

    for (name, fType) in signatures do
        match fType with
        | TArrow(mandatory, keywords, restOpt, _, colour, ar) when
            mandatory @ (keywords |> List.map snd) @ (restOpt |> Option.toList)
            |> List.exists (function
                | TApp((Name.Is "-?->"), _, _) -> true
                | _ -> false)
            ->
            // A method declared `-?->` at a parameter may not also declare
            // a colour of its own. The twin derived below is what answers
            // the suspending case, and it is derived rather than written.
            if colour = Suspending then
                failwithf
                    $"Type Error at %s{Lexer.formatPos ar}: trait '%s{Name.text traitName}' declares '%s{Name.text name}' -bjo-> and gives it a -?-> parameter. A -?-> already says calling it suspends whenever the callback does, so the two together leave the callback no say. Write the method's own arrow ->."

            // A trait standing for a .NET interface has one member per
            // method and no second one to derive a twin into.
            if clrConstraint.IsSome then
                failwithf
                    $"Type Error at %s{Lexer.formatPos ar}: trait '%s{Name.text traitName}' stands for a .NET interface, so '%s{Name.text name}' is the member it names and there is no second member for a -?-> to be answered by. Declare the parameter ->."
        | _ -> ()

    let hmSignatures =
        match kind with
        | InterfaceTrait ->
            signatures
            |> List.map (fun (name, fType) -> name, resolveTypeAnnotation env.Registry fType)
            |> Map.ofList
        | InlineTrait -> Map.empty

    let templates =
        match kind with
        | InterfaceTrait -> Map.empty
        | InlineTrait ->
            signatures
            |> List.map (fun (name, fType) -> name, resolveTemplate env.Registry implementorVar fType)
            |> Map.ofList

    // A method taking a callback of either colour gets a second one,
    // `name__bjo`, taking the suspending callback and suspending with it.
    //
    // Derived rather than declared, and merged into the same map, so that
    // everything downstream finds two methods where the author wrote one:
    // the interface gets both slots, `DImpl` checks both bodies against
    // them, and `EffectGraph` picks between them with the name rewriting it
    // already does for a top-level `-?->`.
    //
    // Not published. `Exports` leaves a twin out and an importing module
    // derives its own from the `-?->` it reads back, so the rule lives in
    // one place and metadata never says the same thing twice.
    let hmSignatures =
        hmSignatures
        |> Map.fold
            (fun acc name t ->
                if declaresPolyParam t then
                    Map.add (Naming.suspendingCopyOf name) (suspendingTwin t) acc
                else
                    acc)
            hmSignatures

    let templates =
        templates
        |> Map.fold
            (fun acc name tpl ->
                if templateDeclaresPolyParam tpl then
                    Map.add (Naming.suspendingCopyOf name) (suspendingTwinTemplate tpl) acc
                else
                    acc)
            templates

    if kind = InlineTrait && not assocTypes.IsEmpty then
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' applies its implementor, so it is inline-only and cannot declare associated types. An inline trait's methods may be generic in their own right instead."

    // A default body is not checked here — there is nothing to check it
    // against. Its type comes from the impl it is spliced into, and until
    // there is one the implementor is an abstract variable that no `.NET`
    // overload, record field or numeric literal could be resolved at.
    //
    // What *is* checked is that it stands for a method this trait declares.
    // A defaulted name with no signature would otherwise sit in the trait
    // being silently ignored by every impl, since only declared methods are
    // ever looked up.
    let declaredMethods = signatures |> List.map fst |> Set.ofList

    let defaultBodies =
        defaults
        |> List.map (fun d ->
            match d with
            | DDefun(name, _, _, _, dr) ->
                if not (Set.contains name declaredMethods) then
                    failwithf
                        $"Type Error at %s{Lexer.formatPos dr}: trait '%s{Name.text traitName}' gives a default body for '%s{Name.text name}', which it does not declare. Add (: %s{Name.text name} ...) to the trait, or remove the body."

                name, d
            | _ ->
                failwithf
                    $"Syntax error at %s{Lexer.formatPos r}: only 'defun' declarations may appear in trait '%s{Name.text traitName}'.")

    for (name, _) in defaultBodies |> List.countBy fst |> List.filter (fun (_, n) -> n > 1) do
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' gives more than one default body for '%s{Name.text name}'."

    // ---- Member-level `(where ...)` clauses -----------------------------
    //
    // Validated once, here, against the trait declaration, and resolved
    // into the trait's own variable space: the constrained variable stays
    // a `TVar`, and a pin's type may name the trait's associated types as
    // bare variables, resolved to projections at each use the way the
    // signatures themselves are. `traitCallType` instantiates these per
    // call; the impl checker grants them as given equalities per body.
    //
    // The messages here are the member-level ones. The impl-level
    // restriction — a constraint with associated types on an *impl* —
    // stays refused with its own message: an impl is one class, and its
    // constraints' associated types would have to be class parameters
    // fixed before any call site exists. A method has no such problem: a
    // generic method takes whatever each call site brings.
    let resolvedMemberWheres: Map<Name, TraitConstraint list> =
        let resolved =
            memberWheres
            |> Map.map (fun methodName cs ->
                if kind <> InterfaceTrait then
                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text traitName}' is an inline trait, and only an interface trait's member may carry a where clause — an inline method has no dictionary slot to receive the evidence."

                let sigVars =
                    match Map.tryFind methodName hmSignatures with
                    | Some t -> freeTVars env.Registry t |> Set.ofList
                    | None -> Set.empty

                cs
                |> List.map (fun (mc: Ast.MemberConstraint) ->
                    let cTrait = originalTraitName env.Registry mc.MCTrait
                    let cr = mc.MCRange

                    // Rule 1: a member's where constrains variables of its
                    // own signature, and never the implementor. What the
                    // implementor must satisfy is an impl-level matter.
                    if mc.MCVar = Name.ofString("'" + Name.text implementorVar) then
                        failwithf
                            $"Type Error at %s{Lexer.formatPos cr}: the where clause of '%s{Name.text methodName}' constrains '%%%s{Name.text implementorVar}', the trait's own implementor. A member's where may only constrain the member's own type variables; what the implementor satisfies is written on each impl."

                    if not (Set.contains mc.MCVar sigVars) then
                        let written = "%" + (Name.text mc.MCVar).TrimStart('\'')

                        failwithf
                            $"Type Error at %s{Lexer.formatPos cr}: the where clause of '%s{Name.text methodName}' constrains '%s{written}', which its signature does not mention. A member may only constrain its own type variables."

                    let cInfo =
                        match Map.tryFind cTrait env.Registry.Traits with
                        | Some i -> i
                        | None ->
                            failwithf
                                $"Unknown trait '%s{Name.text cTrait}' in the where clause of '%s{Name.text methodName}' at %s{Lexer.formatPos cr}"

                    if cInfo.Kind = InlineTrait then
                        failwithf
                            $"Type Error at %s{Lexer.formatPos cr}: '%s{Name.text cTrait}' is an inline-only trait, so it cannot appear in a member's where clause. There is no dictionary for the call site to pass."

                    // The colour decision, made rather than left: a
                    // constraint whose methods suspend would make this
                    // member a yield point its own arrow never declares.
                    // Refused, so the wrong program is an error instead.
                    let coloured =
                        cInfo.Signatures
                        |> Name.entriesByText
                        |> List.filter (fun (n, _) -> not (Naming.isSuspendingCopy (Name.text n)))
                        |> List.tryPick (fun (n, t) ->
                            match t with
                            | TFun(_, _, EAsync) -> Some n
                            | _ -> None)

                    match coloured with
                    | Some n ->
                        failwithf
                            $"Type Error at %s{Lexer.formatPos cr}: '%s{Name.text cTrait}' declares '%s{Name.text n}' with -bjo->, so calling it through this constraint is a yield point — one '%s{Name.text methodName}''s own arrow does not declare. A member's where clause may only name traits whose methods are ordinary."
                    | None -> ()

                    // Rule 2: every associated type pinned, by name, the
                    // way a dyn type pins them — one rule shared between
                    // the two is worth more than a laxer one that differs.
                    for (pinName, _) in mc.MCPins do
                        if not (List.contains pinName cInfo.AssociatedTypes) then
                            let listed =
                                match cInfo.AssociatedTypes with
                                | [] -> "it has none"
                                | names -> "it has " + (names |> List.map (fun n -> "#:" + Name.text n) |> String.concat ", ")

                            failwithf
                                $"Type Error at %s{Lexer.formatPos cr}: '%s{Name.text cTrait}' has no associated type #:%s{Name.text pinName} — %s{listed}."

                    for (pinName, count) in mc.MCPins |> List.countBy fst |> List.filter (fun (_, n) -> n > 1) do
                        ignore count

                        failwithf
                            $"Type Error at %s{Lexer.formatPos cr}: #:%s{Name.text pinName} is pinned more than once in '%s{Name.text methodName}''s where clause."

                    for assocName in cInfo.AssociatedTypes do
                        if not (mc.MCPins |> List.exists (fun (n, _) -> n = assocName)) then
                            failwithf
                                $"Type Error at %s{Lexer.formatPos cr}: the associated type #:%s{Name.text assocName} of '%s{Name.text cTrait}' is not pinned in '%s{Name.text methodName}''s where clause. A member's constraint pins every one of them, the way a dyn type does — pin it to a fresh variable, #:%s{Name.text assocName} %%some-var, to say it does not matter."

                    { TraitName = cTrait
                      TargetType = TVar mc.MCVar
                      Pins = mc.MCPins |> List.map (fun (n, t) -> n, resolveTypeAnnotation env.Registry t) })
                |> withSuperclasses env.Registry)

        // A member with a `-?->` parameter has a derived suspending twin;
        // the twin inherits the wheres, being the same source.
        resolved
        |> Map.toList
        |> List.collect (fun (name, cs) ->
            let twin = Naming.suspendingCopyOf name

            if Map.containsKey twin hmSignatures then
                [ name, cs; twin, cs ]
            else
                [ name, cs ])
        |> Map.ofList

    let superclasses = traitSuperclasses env.Registry traitName implementorVar holeArity supers true

    let traitInfo =
        { ImplementorVar = implementorVar
          AssociatedTypes = assocTypes
          Signatures = hmSignatures
          Kind = kind
          HoleArity = holeArity
          Templates = templates
          Defaults = Map.ofList defaultBodies
          ClrConstraint = clrConstraint
          MemberWheres = resolvedMemberWheres
          Superclasses = superclasses
          // Derived from signatures and superclasses and computed on
          // declaration: an imported trait reconstructs its dyn-safety
          // verdict without serializing it to metadata.
          DynSafe =
            dynSafety traitName implementorVar kind clrConstraint hmSignatures resolvedMemberWheres
            |> Result.bind (fun () -> superclassesBoxable env.Registry traitName superclasses) }

    let newEnv = addTrait traitName traitInfo env
    let newEnv = registerDynImpl traitName traitInfo newEnv

    // Whatever the kind, the method names are recorded so that `infer` can
    // recognize them in application position without searching every trait.
    // Read off the maps rather than the source, so a derived twin is a
    // method like any other.
    //
    // Each under its key (`Naming.traitKey`), which is what the module binds
    // and dispatches on; the trait's own maps stay keyed by the bare name.
    let methodKey (m: Name) = Name.ofString(Naming.traitMethodKey (Name.text traitName) (Name.text m))

    let methodNames =
        match kind with
        | InterfaceTrait -> hmSignatures |> Map.keys |> Seq.map methodKey |> List.ofSeq
        | InlineTrait -> templates |> Map.keys |> Seq.map methodKey |> List.ofSeq

    // A method name identifies its trait, and that is the *only* thing that
    // can: nothing at a call site says which trait `pure` came from. Two
    // traits of one module claiming one name is therefore a program with no
    // meaning, and it has to be rejected here rather than silently dispatched
    // to whichever was registered last. Two modules' traits never meet here:
    // their methods have two keys, and a use of the bare name that both
    // imports offer is refused as ambiguous.
    //
    // The first clash by text is the one reported.
    let clashes =
        methodNames
        |> List.filter (fun m ->
            match Map.tryFind m newEnv.Registry.TraitMethods with
            | Some owner -> owner <> traitName
            | None -> false)

    match Name.sortByText clashes with
    | m :: _ ->
        let owner = Map.find m newEnv.Registry.TraitMethods

        failwithf
            $"Type Error at %s{Lexer.formatPos r}: trait '%s{Naming.showTraitName (Name.text traitName)}' declares a method '%s{Naming.showTraitName (Name.text m)}', but '%s{Naming.showTraitName (Name.text owner)}' already does. A call site says nothing about which trait a method name belongs to, so the two are indistinguishable. Rename one of them."
    | [] -> ()

    let newEnv =
        { newEnv with
            Registry =
                { newEnv.Registry with
                    TraitMethods =
                        methodNames
                        |> List.fold (fun acc m -> Map.add m traitName acc) newEnv.Registry.TraitMethods } }

    // An inline trait's methods are deliberately *not* bound into
    // `env.Bindings`. There is no single scheme they could be bound under —
    // `m` appears applied to two different arguments in `bind` — and a
    // weaker stand-in would be worse than nothing.
    let mutable finalEnv = newEnv

    if kind = InterfaceTrait then
        for kvp in hmSignatures do
            let scheme = traitMethodScheme env.Registry traitName implementorVar assocTypes kvp.Value
            finalEnv <- addBinding (methodKey kvp.Key) { Scheme = scheme; IsMutable = false } finalEnv

    // Last, because `addBinding` above cleared each name as it bound it.
    // Declaring a trait is the one thing that makes a name mean "dispatch on
    // the trait", and it is done here rather than beside each binding
    // because an *inline* trait's methods are never bound at all.
    //
    // A name may be a prelude function and a trait method both — `wrap` is,
    // being a CML combinator and the method of a `Wrapper` declared in a
    // module of its own. The declaration wins there, which is what
    // shadowing means.
    finalEnv <-
        { finalEnv with
            TraitMethodNames =
                methodNames |> List.fold (fun acc m -> Set.add m acc) finalEnv.TraitMethodNames }

    finalEnv, sigs, [ TTrait(traitName, implementorVar, kind, holeArity, assocTypes, hmSignatures, r) ]

/// The head of an implementation, checked and registered: its trait, its
/// target, its associated types and its where clause. `checkDeclGroup`
/// registers the head of every implementation in a group before it checks
/// the group's bodies, so a call above an implementation finds it, and
/// `checkImpl` checks the head again where the implementation stands.
///
/// Answers the environment it is registered in, with the trait's key and
/// info, the target, the target as a pattern, the associated types and what
/// the implementation requires.
and private registerImplHead
    (naming: TraitNaming)
    (env: Env)
    (traitName: Name)
    (targetTypeExpr: FType)
    (assocBindings: (Name * FType) list)
    (whereClause: MemberConstraint list)
    (r: Range)
    : Env * Name * TraitInfo * HMType * ImplTarget * (Name * HMType) list * TraitConstraint list =
    // The trait may be written under a spelling a `prefix` produced; the
    // registries are keyed on the name the `def/trait` gave it.
    let traitName = traitKeyAt naming env.Registry r traitName
    let targetType = resolveImplTarget env.Registry targetTypeExpr

    let typeKey =
        match implCtorKey targetType with
        | Some k -> k
        | None -> failwithf $"Trait implementations require concrete target types at %s{Lexer.formatPos r}"

    refuseOrphan env traitName typeKey r
    refuseOverlap env traitName typeKey targetType r

    let hmAssocBindings =
        assocBindings
        |> List.map (fun (name, fType) -> name, resolveTypeAnnotation env.Registry fType)

    let hmAssocBindingsMap = Map.ofList hmAssocBindings

    let traitInfo =
        match Map.tryFind traitName env.Registry.Traits with
        | Some info -> info
        | None -> failwithf $"Unknown trait '%s{Name.text traitName}' at %s{Lexer.formatPos r}"

    checkAssocBindings traitName traitInfo (assocBindings |> List.map fst) r

    // A trait that stands for a .NET interface has no implementations to
    // write: whether a type satisfies it is decided by the runtime, and a
    // `impl` would be a second answer to a question already answered.
    match traitInfo.ClrConstraint with
    | Some clr ->
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text traitName}' stands for the .NET interface '%s{clr.InterfaceName}', so it has no implementations to write — a type satisfies it by implementing the interface, which '%s{Naming.showTypeName (Name.text typeKey)}' either does or does not. Remove the impl."
    | None -> ()

    // The `(where ...)`, checked against what the impl can actually hold.
    //
    // Each constraint becomes a dictionary the impl class carries, so it has
    // to be phrased over a variable of the impl's own target: there is
    // nowhere else for the evidence to come from, and a variable named here
    // and nowhere in the target would be one the class has no parameter for.
    let targetVars = freeTVars env.Registry targetType |> Set.ofList

    let implConstraints =
        signatureConstraints naming env.Registry (resolveTypeAnnotation env.Registry) $"the implementation of '%s{Name.text traitName}'" whereClause
        |> List.map (fun c ->
            let cTrait = c.TraitName

            let varName =
                match c.TargetType with
                | TVar v -> v
                | _ -> Name.ofString ""

            if not (Set.contains varName targetVars) then
                let written = "%" + (Name.text varName).TrimStart('\'')

                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: the where clause of this implementation constrains '%s{written}', which the implemented type does not mention. An impl may only constrain its own type variables."

            match Map.tryFind cTrait env.Registry.Traits with
            | None -> failwithf $"Unknown trait '%s{Name.text cTrait}' in the where clause at %s{Lexer.formatPos r}"
            | Some cInfo ->
                // An inline trait has no dictionary — that is what makes it
                // inline-only — so there is nothing an impl could hold to
                // discharge a constraint over one.
                if cInfo.Kind = InlineTrait then
                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text cTrait}' is an inline-only trait, so it cannot appear in an implementation's where clause. There is no dictionary for the impl to carry."

                // A pin says what an associated type of the constrained
                // variable's implementation is, and may say it only in
                // terms of the impl's own variables: there is nothing else
                // for the class to be generic over.
                for (pinName, pinType) in c.Pins do
                    for v in freeTVars env.Registry pinType do
                        if not (Set.contains v targetVars) then
                            failwithf
                                $"Type Error at %s{Lexer.formatPos r}: the where clause of this implementation pins #:%s{Name.text pinName} of '%s{Name.text cTrait}' to a type that names '%%%s{(Name.text v).TrimStart('\'')}', which the implemented type does not mention. A pin of an impl is written over the impl's own type variables."

                c)

    // An `Eq` or `Ord` of a declared record or union is also the type's .NET
    // `Equals`, `GetHashCode` or `CompareTo` (see `materializableImpl` in
    // `Codegen`). .NET has one such member for all instances of a generic
    // type, and nothing passes it a dictionary. So the implementation has to
    // cover every instance, and require only `Eq` or `Ord` of the type's
    // parameters, which the type rebuilds from their own .NET members.
    // Otherwise `=` and .NET code (a `Dictionary`, a `HashSet`, LINQ) would
    // give different answers.
    if Name.text traitName = "Eq" || Name.text traitName = "Ord" then
        let declaredParams =
            match targetType with
            | TCon(key, _) ->
                match Map.tryFind key env.Registry.Records, Map.tryFind key env.Registry.Unions with
                | Some(ps, _), _
                | None, Some(ps, _) -> Some(key, ps)
                | None, None -> None
            | _ -> None

        match declaredParams, targetType with
        | Some(key, ps), TCon(_, args) ->
            let netMember = if Name.text traitName = "Eq" then "Equals and GetHashCode" else "CompareTo"
            let shownType = Naming.showTypeName (Name.text key)

            let generic =
                if ps.IsEmpty then
                    shownType
                else
                    let shownParams = ps |> List.map (fun p -> "%" + (Name.text p).TrimStart '\'')
                    "(" + String.concat " " (shownType :: shownParams) + ")"

            let vars =
                args
                |> List.choose (function
                    | TVar v -> Some v
                    | _ -> None)

            if vars.Length <> args.Length || (List.distinct vars).Length <> args.Length then
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: an implementation of '%s{Name.text traitName}' has to cover every %s{shownType}, and this one is for %s{DotNetInterop.showType targetType}. Write it for %s{generic}. The implementation is also the type's .NET %s{netMember}, which is one member for every %s{shownType}, so one for some of them would give another answer than '%s{Name.text traitName}' where .NET code compares them. For the instances that compare differently, declare a type of their own."

            for c in implConstraints do
                if Name.text c.TraitName <> "Eq" && Name.text c.TraitName <> "Ord" then
                    let written =
                        match c.TargetType with
                        | TVar v -> "%" + (Name.text v).TrimStart '\''
                        | t -> DotNetInterop.showType t

                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: an implementation of '%s{Name.text traitName}' for %s{shownType} may require only Eq or Ord of its parameters, and this one requires %s{Naming.showTraitName (Name.text c.TraitName)} of %s{written}. The implementation is also the type's .NET %s{netMember}, and .NET calls those with no %s{Naming.showTraitName (Name.text c.TraitName)} to give them. Compare with a function of your own, or implement '%s{Name.text traitName}' for a type whose fields need no %s{Naming.showTraitName (Name.text c.TraitName)}."
        | _ -> ()

    // A projection in an associated type, `(assoc Iterable elem %s)`, names
    // the impl of a type this impl does not know. It is that impl's only
    // through the where clause, which says there is one: so the projection
    // has to be of a trait the where clause names, on the variable it
    // constrains. At a concrete type it reduces through that impl; a
    // projection of anything else would name an impl nothing guarantees.
    for (assocName, t) in hmAssocBindings do
        let rec check (t: HMType) =
            match t with
            | TAssoc(pTrait, pItem, inner) ->
                let held =
                    match inner with
                    | TVar v ->
                        implConstraints |> List.exists (fun c -> c.TraitName = pTrait && c.TargetType = TVar v)
                    | _ -> false

                if not held then
                    let shown = DotNetInterop.showType inner

                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: (type %%%s{Name.text assocName} ...) projects %%%s{Name.text pItem} of '%s{Name.text pTrait}' out of '%s{shown}', and this implementation's where clause does not say (%s{Name.text pTrait} %s{shown}). A projection names the impl of one of the impl's own type variables, which the where clause constrains: add (where (%s{Name.text pTrait} %s{shown}))."
            | TCon(_, args)
            | TTuple args -> List.iter check args
            | TFun(args, ret, _) ->
                List.iter check args
                check ret
            | _ -> ()

        check t

    let implTarget = implTargetOf traitName traitInfo targetType implConstraints r

    let implConstraints =
        if Name.text typeKey = BlanketCtor then blanketConstraints env.Registry traitInfo targetType else implConstraints

    let implTarget = { implTarget with Constraints = implConstraints }

    let registered =
        let added = addImplementation traitName targetType implTarget hmAssocBindingsMap env
        { added with ImplSites = Map.add (env.CurrentModule, traitName, implTarget.Key) (targetType, r) added.ImplSites }

    registered, traitName, traitInfo, targetType, implTarget, hmAssocBindings, implConstraints

and private checkImpl (naming: TraitNaming) (env: Env) (sigs: Sigs) (traitName: Name) (targetTypeExpr: FType) (assocBindings: (Name * FType) list) (whereClause: MemberConstraint list) (implMethodWheres: (Name * MemberConstraint list) list) (methods: Decl list) (r: Range) : Env * Sigs * TDecl list =
    let env, traitName, traitInfo, targetType, implTarget, hmAssocBindings, implConstraints =
        registerImplHead naming env traitName targetTypeExpr assocBindings whereClause r

    // Defaults are spliced in *here*, before anything looks at the method
    // list, so that everything below — the definition-site check, the
    // completeness check, the landing pads, the inline templates — sees an
    // impl that wrote every method out by hand. A defaulted method is
    // therefore not a second kind of method with a dispatch path of its own;
    // it is the same method, and it costs exactly what writing it would.
    //
    // Re-checking one body per impl rather than checking it once against the
    // trait is what makes a default able to say something the trait's own
    // signature cannot: `(clr-abs x)` picks `Math.Abs(int)` in the `int`
    // impl and `Math.Abs(double)` in the `double` one, from argument types
    // that only exist once the implementor is known.
    let definedMethodNames =
        methods
        |> List.choose (function
            | DDefun(name, _, _, _, _) -> Some name
            | _ -> None)
        |> Set.ofList

    let inheritedMethods =
        traitInfo.Defaults
        |> Name.entriesByText
        |> List.filter (fun (name, _) -> not (Set.contains name definedMethodNames))
        |> List.map snd

    let methods = methods @ inheritedMethods

    // A hand-written body for a constrained member must repeat the
    // member's `(where ...)` as `(: name (where ...))` beside its defun —
    // required rather than inferred: it is more to write, and what the
    // impl reader then sees is a method that takes evidence. The trait's
    // own clause stays the authority for what is *checked*; the
    // repetition has to name the same traits.
    for name in Name.sortByText definedMethodNames do
        let traitWheres =
            Map.tryFind name traitInfo.MemberWheres |> Option.defaultValue []

        let written =
            implMethodWheres |> List.tryFind (fun (n, _) -> n = name) |> Option.map snd

        match traitWheres, written with
        | [], None -> ()
        | [], Some _ ->
            failwithf
                $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' carries no where clause in trait '%s{Name.text traitName}', so this implementation may not add one. Remove the (: %s{Name.text name} (where ...)) form."
        | cs, None ->
            let spelled = cs |> List.map (fun c -> Name.text c.TraitName) |> String.concat ", "

            failwithf
                $"Type Error at %s{Lexer.formatPos r}: trait '%s{Name.text traitName}' declares '%s{Name.text name}' with a where clause (over %s{spelled}), and an implementation writing it by hand repeats the clause: add (: %s{Name.text name} (where ...)) beside the defun, spelled as the trait spells it."
        | cs, Some ws ->
            let want = cs |> List.map (fun c -> Name.text c.TraitName) |> List.sort |> String.concat ", "

            let got =
                ws
                |> List.map (fun (w: Ast.MemberConstraint) -> Name.text (traitKeyAt naming env.Registry w.MCRange w.MCTrait))
                |> List.sort
                |> String.concat ", "

            if want <> got then
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: the where clause written for '%s{Name.text name}' does not match the trait's. The trait constrains %s{want}; this one names %s{got}."

    // A marker beside no method is a leftover.
    for (name, _) in implMethodWheres do
        if not (Set.contains name definedMethodNames) then
            failwithf
                $"Type Error at %s{Lexer.formatPos r}: (: %s{Name.text name} (where ...)) has no hand-written '%s{Name.text name}' beside it in this implementation. The clause rides the method; remove it, or write the method."

    /// Does the trait declare this method with a callback of either colour?
    let takesEitherColour (name: Name) =
        match traitInfo.Kind with
        | InlineTrait ->
            Map.tryFind name traitInfo.Templates
            |> Option.map templateDeclaresPolyParam
            |> Option.defaultValue false
        | InterfaceTrait ->
            Map.tryFind name traitInfo.Signatures
            |> Option.map declaresPolyParam
            |> Option.defaultValue false

    // The second body, from the same source, for the twin the trait
    // derived. Generated here and checked below like any other method, for
    // the reason `expandPolymorphicDefuns` gives at the top level: the
    // parameter's colour is in every type on every node, so re-checking one
    // source against a repainted signature cannot miss an occurrence and a
    // substitution afterwards could.
    //
    // A default body is copied too — it arrived above as an ordinary method
    // and is one from here on.
    let methods =
        methods
        @ (methods
           |> List.choose (function
               | DDefun(name, args, body, _, mr) when takesEitherColour name ->
                   Some(DDefun(Name.ofString(Naming.suspendingCopy (Name.text name)), args, body, Suspending, mr))
               | _ -> None))

    // Which of them the author did not write, so that a diagnostic about
    // one says so rather than pointing at a line where, as written, there
    // is nothing wrong.
    let env =
        { env with
            Registry =
                { env.Registry with
                    GeneratedCopies =
                        methods
                        |> List.fold
                            (fun acc m ->
                                match m with
                                | DDefun(name, _, _, _, _) when Naming.isSuspendingCopy (Name.text name) -> Set.add name acc
                                | _ -> acc)
                            env.Registry.GeneratedCopies } }

    let regEnv = env

    // FIX 1: Prepend the "'" to the substitution keys so they match TVar "'c"
    let mutable substitutions = Map.add (Name.ofString("'" + Name.text traitInfo.ImplementorVar)) targetType Map.empty

    for (k, v) in hmAssocBindings do
        substitutions <- Map.add (Name.ofString("'" + Name.text k)) v substitutions

    let rec applySubst t =
        match prune regEnv.Registry t with
        | TVar name ->
            match Map.tryFind name substitutions with
            | Some concrete -> concrete
            | None -> t
        | TCon(n, args) -> TCon(n, args |> List.map applySubst)
        | TFun(args, ret, eff) -> TFun(args |> List.map applySubst, applySubst ret, eff)
        | TTuple args -> TTuple(args |> List.map applySubst)
        | _ -> t

    // The where clause's pins hold in every method's body: `(Iterable %b
    // #:elem (assoc Iterable elem %a))` says the two element types are one.
    let typedMethods =
        methods
        |> List.map (
            checkImplMethod (withPinsOf implConstraints regEnv) traitInfo implTarget implConstraints targetType traitName applySubst substitutions r
        )

    // Ensure all required methods from the trait are implemented
    let requiredMethods =
        match traitInfo.Kind with
        | InlineTrait -> Map.keys traitInfo.Templates
        | InterfaceTrait -> Map.keys traitInfo.Signatures

    // The first missing method by text is the one reported.
    let missingMethods =
        requiredMethods
        |> Seq.filter (fun requiredMethod ->
            methods
            |> List.exists (function
                | DDefun(name, _, _, _, _) -> name = requiredMethod
                | _ -> false)
            |> not)

    if not (Seq.isEmpty missingMethods) then
        failwithf
            "Implementation of trait '%s' is missing required method '%s' at %s"
            (Name.text traitName) (Name.text (List.head (Name.sortByText missingMethods))) (Lexer.formatPos r)

    // Register every method as an inline template — interface traits
    // included. A statically resolvable call is inlined whatever the kind of
    // trait it belongs to; the difference is only that an interface trait
    // also keeps its dictionary path for the generic case.
    //
    // The body stored is the untyped one. Re-inferring it at the splice is
    // what lets it take a type the trait signature could not express, and a
    // typed AST is not serializable anyway: `HMType` is full of mutable
    // metavariable cells.
    let finalEnv =
        methods
        |> List.fold
            (fun acc methodDecl ->
                match methodDecl with
                | DDefun(name, defunArgs, body, _, _) ->
                    let paramNames = mandatoryNames defunArgs

                    // Keyword and rest parameters would have to survive the
                    // splice as a calling convention, which a spliced body
                    // has no call to carry. Such a method simply is not
                    // inlineable; the landing pad still is.
                    let inlineable =
                        traitName <> (Name.ofString "Written")
                        && Name.text traitName <> "Displayed"
                        && (defunArgs |> List.forall (function MandatoryArg _ -> true | _ -> false))

                    if inlineable then
                        addInlineTemplate
                            traitName
                            name
                            implTarget.Key
                            { Params = paramNames
                              Keywords = []
                              Defaults = noDefaults
                              Body = Lazy<_>.CreateFromValue body
                              // Filled in after inference, where a
                              // name-to-module map exists.
                              Qualification = Map.empty
                              OriginModule = acc.CurrentModule
                              Inline = false
                              Imported = false }
                            acc
                    else
                        acc
                | _ -> acc)
            regEnv

    // The dictionaries the class holds, named exactly as a constrained
    // function's parameters are — `Lowering` puts them in scope for the
    // method bodies under the same names, so a body cannot tell whether the
    // dictionary it dispatches through arrived as an argument or was stored
    // by the constructor.
    //
    // The dictionary's type is the trait applied to the variable and to each
    // of the trait's associated types projected out of it, as a constrained
    // function's dictionary parameter is: `Iterable<T_s, T_s_elem, T_s_cursor>`.
    // The projections are type parameters of the class (see
    // `implAssocTypeArgs`).
    let dictFields =
        implConstraints
        |> List.filter (fun c -> not (isClrTrait finalEnv.Registry c.TraitName))
        |> List.map (fun c ->
            let varName =
                match c.TargetType with
                | TVar v -> v
                | other -> failwithf $"Internal error: impl constraint over %s{DotNetInterop.showType other}"

            // A pinned associated type is the pinned type, and no type
            // parameter of the class.
            let assocArgs =
                match Map.tryFind c.TraitName finalEnv.Registry.Traits with
                | Some info ->
                    info.AssociatedTypes
                    |> List.map (fun a ->
                        match List.tryFind (fun (p, _) -> p = a) c.Pins with
                        | Some(_, pinned) -> pinned
                        | None -> TAssoc(c.TraitName, a, c.TargetType))
                | None -> []

            dictParamName c.TraitName varName, TCon(c.TraitName, c.TargetType :: assocArgs))

    finalEnv,
    sigs,
    [ TImpl(traitName, traitInfo.Kind, traitInfo.HoleArity, targetType, hmAssocBindings, dictFields, typedMethods, r) ]


/// One method of an `impl`, checked against the trait's signature instantiated
/// at this implementation.
///
/// The definition-site check. Checking each body here, once, is what keeps the
/// error out of the instantiation sites: an inline method that does not match
/// its trait is rejected at the impl rather than at every place it is spliced.
///
/// `applySubst` is `checkImpl`'s substitution of the implementor variable and
/// the associated types. It is passed in rather than rebuilt, because it closes
/// over bindings that only `checkImpl` has.
and private checkImplMethod
    (regEnv: Env)
    (traitInfo: TraitInfo)
    (implTarget: ImplTarget)
    (implConstraints: TraitConstraint list)
    (targetType: HMType)
    (traitName: Name)
    (applySubst: HMType -> HMType)
    (substitutions: Map<Name, HMType>)
    (r: Range)
    (methodDecl: Decl)
    : TDecl =
    match methodDecl with
    | DDefun(name, args, body, colour, methodRange) ->
        // The definition-site check. Checking each body against the
        // trait's own signature, instantiated at *this* impl, is what
        // keeps errors out of the instantiation sites: an inline
        // method that does not match its trait is rejected here,
        // once, rather than at every place it is later spliced.
        let expectedSignature =
            match traitInfo.Kind with
            | InlineTrait ->
                match Map.tryFind name traitInfo.Templates with
                | Some tpl -> instantiateTemplate implTarget tpl
                | None ->
                    failwithf
                        $"Method '%s{Name.text name}' is not a member of trait '%s{Name.text traitName}' at %s{Lexer.formatPos methodRange}"
            | InterfaceTrait ->
                match Map.tryFind name traitInfo.Signatures with
                | Some sigType ->
                    // The method's own type variables are spelled in the
                    // trait's namespace, and the impl's target may use the
                    // same letters: `map`'s `%b` and the `%b` of
                    // `(Pair %a %b)`. Substituted as they stand, the two
                    // would be one variable, and the method would no longer
                    // be generic in its own `%b`. So a method variable that
                    // the target also uses is renamed first.
                    let classVars = freeTVars regEnv.Registry targetType |> Set.ofList

                    let traitVars =
                        (Name.ofString("'" + Name.text traitInfo.ImplementorVar))
                        :: (traitInfo.AssociatedTypes |> List.map (fun a -> Name.ofString("'" + Name.text a)))
                        |> Set.ofList

                    let clashing =
                        typeVarsOf sigType
                        |> List.distinct
                        |> List.filter (fun v -> Set.contains v classVars && not (Set.contains v traitVars))

                    let renamed =
                        if clashing.IsEmpty then
                            sigType
                        else
                            let taken = Set.union classVars (typeVarsOf sigType |> Set.ofList)

                            let fresh (v: Name) =
                                Seq.initInfinite (fun i -> Name.ofString $"%s{Name.text v}_m%d{i}")
                                |> Seq.find (fun c -> not (Set.contains c taken))

                            substTypeVars (clashing |> List.map (fun v -> v, TVar(fresh v)) |> Map.ofList) sigType

                    applySubst renamed
                | None ->
                    failwithf
                        $"Method '%s{Name.text name}' is not a member of trait '%s{Name.text traitName}' at %s{Lexer.formatPos methodRange}"

        // A body is one colour or the other, never both, so the
        // `-?->` a *caller* reads is fixed here. This is the
        // ordinary half; the twin's was fixed suspending when the
        // trait derived it, and has no `EPoly` left to fix.
        let expectedSignature = ordinaryHalf expectedSignature

        // After substituting the implementor var and associated types,
        // the signature may still contain TVars from two sources:
        //   1. Class-level type params (from targetType, e.g. 'a in List %a)
        //      → These must stay as rigid TVars so they match the class params.
        //   2. Method-level generics (like 'acc in fold's signature)
        //      → These must be instantiated to fresh metas.
        //
        // An inline trait's class-level parameters are only the
        // impl's *fixed prefix*: the arguments the constructor
        // variable abstracts over belong to the method, and `bind`'s
        // own `'b` is a method-level generic that has to reach C# as
        // a generic method parameter.
        let classLevelVars =
            match traitInfo.Kind with
            | InlineTrait -> implTarget.FixedPrefix |> List.collect typeVarsOf |> Set.ofList
            | InterfaceTrait -> freeTVars regEnv.Registry targetType |> Set.ofList
        let remainingVars = freeTVars regEnv.Registry expectedSignature |> List.distinct

        // The member's own `(where ...)`, if the trait gave it one.
        // Its variables — the constrained one and any a pin
        // introduced — are method-level generics exactly like a
        // signature's own, so they join the same instantiation.
        //
        // A variable a *pin alone* introduced is renamed out of
        // the way first: the trait spelled `#:cursor %k` in its
        // own namespace, and nothing stops this impl's target
        // using the same letter — `(MapBuilder %k %v)` — which
        // would quietly weld the member's cursor to the class's
        // key. The constrained variable itself appears in the
        // signature and must stay spelled as the signature spells
        // it, or the pins would miss the parameter they are about.
        let memberCs =
            let raw = Map.tryFind name traitInfo.MemberWheres |> Option.defaultValue []

            // The signature's own method-level variables — not the
            // class's, which reach `remainingVars` through the
            // substituted implementor and are exactly the capture
            // being avoided.
            let sigVars =
                remainingVars
                |> List.filter (fun v -> not (Set.contains v classLevelVars))
                |> Set.ofList

            let rename =
                raw
                |> List.collect (fun c ->
                    freeTVars regEnv.Registry c.TargetType
                    @ (c.Pins |> List.collect (fun (_, t) -> freeTVars regEnv.Registry t)))
                |> List.distinct
                |> List.filter (fun v ->
                    not (Set.contains v sigVars) && not (Map.containsKey v substitutions))
                |> List.map (fun v -> v, TVar(Name.ofString (Name.text v + "__mw")))
                |> Map.ofList

            raw
            |> List.map (fun c ->
                { c with
                    TargetType = substTypeVars rename c.TargetType
                    Pins = c.Pins |> List.map (fun (pn, t) -> pn, substTypeVars rename t) })

        let memberCsVars =
            memberCs
            |> List.collect (fun c ->
                freeTVars regEnv.Registry c.TargetType
                @ (c.Pins |> List.collect (fun (_, t) -> freeTVars regEnv.Registry t)))
            |> List.distinct

        //
        // `freshMetaInner`: `checkDecl` below generalizes at this
        // level, so the method's own variables must lie one
        // level in to be included in the scheme again.
        let freshSubst =
            (remainingVars @ memberCsVars)
            |> List.distinct
            |> List.filter (fun v ->
                not (Set.contains v classLevelVars)
                && not (Map.containsKey v substitutions))
            |> List.map (fun v -> v, freshMetaInner ())
            |> Map.ofList
        let instantiatedSig = substTypeVars freshSubst expectedSignature

        // Trait-space → this impl's space: the implementor and its
        // associated types by `substitutions`, the member's own
        // variables by the same fresh metas the signature got.
        let substituteAll (t: HMType) =
            substTypeVars freshSubst (applySubst t)

        // The pins, granted as *given* equalities while this body
        // is checked: here, where the implementor is known, the
        // projection at the member's variable simply is the pinned
        // type — `(assoc Iterable elem %s)` is `%added`, which
        // this impl bound. `Unification.prune` reads these where
        // it would otherwise leave the projection standing.
        let givenPins =
            memberCs
            |> List.collect (fun c ->
                let target = substituteAll c.TargetType

                c.Pins
                |> List.map (fun (assocName, pinT) ->
                    c.TraitName, assocName, target, substituteAll pinT))

        let regEnv =
            if givenPins.IsEmpty then
                regEnv
            else
                { regEnv with
                    Registry =
                        { regEnv.Registry with
                            PinnedAssocs = givenPins @ regEnv.Registry.PinnedAssocs } }

        // The impl's definer against the trait's arrow.
        //
        // This is the only place the two can meet. An impl method
        // declares no signature of its own — it inherits the
        // trait's — so the top-level check for a `-bjo->` signature
        // over a `defun` cannot fire here: `checkDecl` is handed
        // `None` in the slot that check reads. And it must not be
        // left to unification either, because `recolour` repaints
        // the inherited signature's outermost arrow with the
        // definer's colour before anything is unified, so a
        // disagreement is erased rather than reported.
        //
        // All implementations of a trait must agree on whether a method
        // is synchronous or asynchronous. We enforce this because, at
        // runtime, dynamic dispatch needs to know whether to await the
        // method call before it even figures out which specific class's
        // method it's calling.
        (match instantiatedSig with
         | TFun(_, _, declared) when declared <> colourEffect colour ->
             match declared with
             | EAsync ->
                 failwithf
                     $"Type Error at %s{Lexer.formatPos methodRange}: trait '%s{Name.text traitName}' declares '%s{Name.text name}' with -bjo->, so calling it is a yield point wherever it is dispatched, and every implementation of it has to be able to suspend. Define this one with defbjo."
             | _ ->
                 failwithf
                     $"Type Error at %s{Lexer.formatPos methodRange}: trait '%s{Name.text traitName}' declares '%s{Name.text name}' with ->, so a call to it is not a yield point and this implementation may not suspend. Define it with defun.\n  Declaring the method -bjo-> in the trait is the alternative, and it is a claim about all of them: a dispatched call cannot know which implementation it reached before deciding whether to await."
         | _ -> ())

        // Pass instantiatedSig through 'sigs'.
        // This forces DDefun to unify the expected types into the arguments
        // BEFORE inference and generalization.
        //
        // The impl's constraints over .NET interfaces go with it, as if the
        // method had written them. A `(where (Num %a))` on the impl is what
        // lets a body use `+` or a literal at `%a`, and the class's C# `where`
        // clause is what makes that compile; there is no dictionary for the
        // body to take it from.
        let methodSigs =
            Map.add
                name
                { Type = instantiatedSig
                  Written = None
                  Constraints =
                    implConstraints
                    |> List.filter (fun c ->
                        isClrTrait regEnv.Registry c.TraitName
                        && (match c.TargetType with
                            | TVar _ -> true
                            | _ -> false))
                    |> List.map (fun c -> { c with Pins = [] }) }
                Map.empty

        // Which method this is, so that the `defun`'s own recursion
        // binding is not taken for a shadow of it.
        let regEnv = { regEnv with ImplMethod = Some name }

        // The body calls the method by the name the impl writes, which is the
        // bare one, and the call dispatches (see `checkDefun`). The trait's
        // own method is bound under its key, so the bare name is filed for
        // this body as a name of the same method, over a method of another
        // trait with that name.
        let regEnv =
            { regEnv with
                Registry =
                    { regEnv.Registry with
                        TraitMethods = Map.add name traitName regEnv.Registry.TraitMethods } }

        let _, _, tDecls = checkDecl regEnv methodSigs methodDecl
        let tDecl = List.head tDecls // The fully verified TDefun node

        // A member-level `(where ...)` becomes the method's own
        // leading dictionary parameters, mirrored on the interface
        // slot by `Codegen`. Injected here rather than in
        // `Lowering` — which looks constraints up under a
        // binding's name, and a trait method's binding carries
        // none — because here the pinned associated types are
        // known in this impl's own variable space: the dictionary
        // for `(Iterable %s #:elem %added)` is an
        // `Iterable<T_s, %added-as-bound-here, T_k>`.
        let tDecl =
            if memberCs.IsEmpty then
                tDecl
            else
                match tDecl with
                | TDefun(n, tyArgs, args, kwArgs, restArg, retType, effect, body, mr) ->
                    let dictParams =
                        memberCs
                        |> List.map (fun c ->
                            let target = prune regEnv.Registry (substituteAll c.TargetType)

                            let varName =
                                match target with
                                | TVar v -> v
                                | other -> Name.ofString(DotNetInterop.showType other)

                            let cInfo = Map.find c.TraitName regEnv.Registry.Traits

                            let assocArgs =
                                cInfo.AssociatedTypes
                                |> List.map (fun a ->
                                    match c.Pins |> List.tryFind (fun (pn, _) -> pn = a) with
                                    | Some(_, pinT) -> prune regEnv.Registry (substituteAll pinT)
                                    | None -> prune regEnv.Registry (TAssoc(c.TraitName, a, target)))

                            dictParamName c.TraitName varName, TCon(c.TraitName, target :: assocArgs))

                    // A pin to a fresh variable introduces a
                    // generic the method's own signature never
                    // mentions, so generalization cannot have
                    // reached it. Settle any meta still open in
                    // a dictionary's type as one more
                    // method-level generic; the body shares the
                    // cell, so every use follows.
                    let extraVars = ResizeArray<Name>()

                    let rec settle t =
                        match prune regEnv.Registry t with
                        | TMeta m ->
                            let v = Name.ofString $"'mw%d{m.Id}"
                            m.Value <- Some(TVar v)
                            extraVars.Add v
                            TVar v
                        | TCon(n2, args2) -> TCon(n2, List.map settle args2)
                        | TTuple args2 -> TTuple(List.map settle args2)
                        | TFun(args2, ret2, eff2) -> TFun(List.map settle args2, settle ret2, eff2)
                        | TAssoc(tn, an, inner) -> TAssoc(tn, an, settle inner)
                        | TNum(carrier, unit) -> TNum(settle carrier, unit)
                        | other -> other

                    let dictParams = dictParams |> List.map (fun (dn, t) -> dn, settle t)

                    TDefun(
                        n,
                        (tyArgs @ List.ofSeq extraVars) |> List.distinct,
                        dictParams @ args,
                        kwArgs,
                        restArg,
                        retType,
                        effect,
                        body,
                        mr
                    )
                | other -> other

        // What the body turned out to need of the impl's own type
        // variables, against what the impl declared. A method is not
        // a generic function: there are no dictionary parameters to
        // inject, only the fields the `(where ...)` put on the
        // class, so an undeclared need has nowhere to come from.
        //
        // Caught here rather than in `Lowering`, which would
        // otherwise report a missing `_dict_` — a name the program
        // never wrote and the author has no way to supply.
        match tDecl with
        | TDefun(_, _, _, _, _, _, _, typedBody, _) ->
            for c in collectTraitConstraints regEnv typedBody do
                let varName =
                    match prune regEnv.Registry c.TargetType with
                    | TVar v -> v
                    | other -> Name.ofString(DotNetInterop.showType other)

                let declared =
                    implConstraints
                    |> List.exists (fun d -> d.TraitName = c.TraitName && d.TargetType = TVar varName)

                // A member-level `(where ...)` also supplies a
                // dictionary — as the method's own leading
                // parameter rather than a field of the class.
                let memberDeclared =
                    memberCs |> List.exists (fun d -> d.TraitName = c.TraitName)

                if not (declared || memberDeclared) then
                    // Spelled as the source spells a type variable,
                    // because the message asks for a line to be
                    // typed and `'a` is not how one is written.
                    let written = "%" + (Name.text varName).TrimStart('\'')

                    failwithf
                        $"Type Error at %s{Lexer.formatPos methodRange}: '%s{Name.text name}' uses '%s{Name.text c.TraitName}' at '%s{written}', which this implementation does not require. Add (where (%s{Name.text c.TraitName} %s{written})) to the implementation, and every use of it will have to supply one."
        | _ -> ()

        tDecl

    | _ -> failwithf $"Only 'defun' declarations are allowed inside 'impl' at %s{Lexer.formatPos r}"

and private checkImplExtern (env: Env) (sigs: Sigs) (traitName: Name) (targetTypeExpr: FType) (assocBindings: (Name * FType) list) (whereClause: MemberConstraint list) (r: Range) : Env * Sigs * TDecl list =
    // A bodyless implementation, read back from a compiled module's
    // metadata. Only the registry needs to learn about it: the methods are
    // already compiled into the assembly that declared it, so there is
    // nothing to type-check and nothing to emit. Metadata names each trait
    // by its key.
    let targetType = resolveImplTarget env.Registry targetTypeExpr

    if (implCtorKey targetType).IsNone then
        failwithf $"Trait implementations require concrete target types at %s{Lexer.formatPos r}"

    let traitInfo =
        match Map.tryFind traitName env.Registry.Traits with
        | Some info -> info
        | None ->
            failwithf $"Unknown trait '%s{Name.text traitName}' in imported implementation at %s{Lexer.formatPos r}"

    checkAssocBindings traitName traitInfo (assocBindings |> List.map fst) r

    let hmAssocBindings =
        assocBindings
        |> List.map (fun (name, fType) -> name, resolveTypeAnnotation env.Registry fType)
        |> Map.ofList

    // The published `(where ...)`. An importing module builds the dictionary
    // for `(List int)` itself, so it has to know a `(->str int)` goes inside
    // — the impl class in the other assembly has no `Instance` to reach for.
    let implConstraints =
        signatureConstraints Keyed env.Registry (resolveTypeAnnotation env.Registry) $"the implementation of '%s{Name.text traitName}'" whereClause

    // A blanket publishes the superclasses it stands on, which no program
    // may write: see `blanketConstraints`.
    let implTarget =
        if implCtorKey targetType = Some (Name.ofString BlanketCtor) then
            { implTargetOf traitName traitInfo targetType [] r with
                Constraints = blanketConstraints env.Registry traitInfo targetType }
        else
            implTargetOf traitName traitInfo targetType implConstraints r

    addImplementation traitName targetType implTarget hmAssocBindings env, sigs, []

/// `(impl (Eq Banana) #:via int)`: the implementation for a newtype that is
/// the one for another type with its representation, usually the type it
/// wraps. It has no methods and no class: a dictionary for it is the via
/// type's, the same value at run time. What it requires and its associated
/// types are the via type's, over the newtype's variables.
and private checkImplVia
    (env: Env)
    (sigs: Sigs)
    (traitName: Name)
    (targetTypeExpr: FType)
    (viaTypeExpr: FType)
    (isExtern: bool)
    (r: Range)
    : Env * Sigs * TDecl list =
    // One read back from metadata names its trait by key.
    let traitName = traitKeyAt (if isExtern then Keyed else Spelled) env.Registry r traitName
    let targetType = resolveTypeAnnotation env.Registry targetTypeExpr
    let viaType = resolveTypeAnnotation env.Registry viaTypeExpr

    let refuse (why: string) =
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{Naming.showTraitName (Name.text traitName)}' cannot be implemented for %s{DotNetInterop.showType targetType} via %s{DotNetInterop.showType viaType}: %s{why}"

    let traitInfo =
        match Map.tryFind traitName env.Registry.Traits with
        | Some info -> info
        | None -> failwithf $"Type Error at %s{Lexer.formatPos r}: there is no trait named '%s{Name.text traitName}'."

    if traitInfo.HoleArity > 0 then
        refuse "the trait is inline-only, and only a first-order trait is implemented via another type."

    let newtypeKey, newtypeArgs =
        match targetType with
        | TCon(name, args) when Map.containsKey name env.Registry.Newtypes -> name, args
        | _ -> refuse "only a newtype is implemented via another type, because only a newtype is that type at run time."

    // The orphan rule, as for any implementation.
    if not isExtern then
        refuseOrphan env traitName newtypeKey r

    // The via type's dictionary is used as this one's, so the two have to be
    // one type at run time.
    let erase = eraseNewtypesIn env.Registry.Newtypes

    if viaType = targetType then
        refuse "a type is not implemented via itself."

    if erase targetType <> erase viaType then
        refuse
            $"the two are different at run time: %s{DotNetInterop.showType targetType} is %s{DotNetInterop.showType (erase targetType)}, and %s{DotNetInterop.showType viaType} is %s{DotNetInterop.showType (erase viaType)}."

    // What the via type's implementation requires, at the newtype's variables,
    // and its associated types.
    let constraints, assocBindings =
        match viaType, traitInfo.ClrConstraint with
        | TVar _, _ ->
            [ { TraitName = traitName; TargetType = viaType; Pins = [] } ],
            traitInfo.AssociatedTypes |> List.map (fun a -> a, TAssoc(traitName, a, viaType)) |> Map.ofList
        | _, Some clr ->
            if not (freeTVars env.Registry viaType).IsEmpty then
                refuse $"'%s{Naming.showTraitName (Name.text traitName)}' stands for a .NET interface, which is asked of a type with no type variables."

            Traits.checkClrConstraint env clr traitName viaType r $"for the implementation of '%s{Naming.showTraitName (Name.text traitName)}' via it"
            [], Map.empty
        | _, None ->
            match implFor env.Registry traitName viaType with
            | None -> refuse $"%s{DotNetInterop.showType viaType} has no implementation of '%s{Naming.showTraitName (Name.text traitName)}'."
            | Some _ ->
                leafConstraints env.Registry traitName viaType
                |> List.distinct
                |> List.map (fun (t, v) -> { TraitName = t; TargetType = TVar v; Pins = [] }),
                traitInfo.AssociatedTypes
                |> List.choose (fun a ->
                    match associatedTypeAt env.Registry traitName a viaType with
                    | Resolved t -> Some(a, t)
                    | Undecided
                    | NoImplementation -> None)
                |> Map.ofList

    let implTarget =
        { Ctor = newtypeKey
          Key = (implKey targetType).Value
          Via = Some viaType
          FixedPrefix = newtypeArgs
          HoleArity = 0
          Constraints = withSuperclasses env.Registry constraints }

    if not isExtern then
        refuseOverlap env traitName newtypeKey targetType r

    let added = addImplementation traitName targetType implTarget assocBindings env

    let added =
        if isExtern then
            added
        else
            { added with ImplSites = Map.add (env.CurrentModule, traitName, implTarget.Key) (targetType, r) added.ImplSites }

    added, sigs, []

and internal checkDeclGroup
    (env: Env)
    (sigs: Sigs)
    (decls: Decl list)
    : Env * Sigs * TDecl list =

    let decls = ColourTwins.expandPolymorphicDefuns decls

    /// Which of those are copies, so that a diagnostic about one can say so.
    let env =
        let generated =
            decls
            |> List.choose (function
                | DDefun(name, _, _, Suspending, _) when Naming.isSuspendingCopy (Name.text name) -> Some name
                | _ -> None)
            |> Set.ofList

        { env with
            Registry =
                { env.Registry with
                    GeneratedCopies = Set.union env.Registry.GeneratedCopies generated } }

    let decls, inferredPairs = ColourTwins.expandReachingDefuns env.Registry decls
    let decls = ColourTwins.resolveByColour decls

    /// Registered as doubles, so that the *existing* enclosing-colour selection
    /// in `EffectGraph.selectDoubles` picks them up with no case of its own.
    /// Unlike a `-?->`, both copies here have the same parameter types, so
    /// there is no argument to choose by and the caller's colour is the only
    /// thing that could decide.
    let env =
        { env with
            Registry =
                { env.Registry with
                    DoubleDefs = inferredPairs |> Map.fold (fun acc k v -> Map.add k v acc) env.Registry.DoubleDefs
                    GeneratedCopies =
                        inferredPairs
                        |> Map.toSeq
                        |> Seq.map snd
                        |> Set.ofSeq
                        |> Set.union env.Registry.GeneratedCopies
                    InferredCopies =
                        inferredPairs
                        |> Map.toSeq
                        |> Seq.map snd
                        |> Set.ofSeq
                        |> Set.union env.Registry.InferredCopies } }

    // Units first, in the order written: a signature, a type and a body may
    // all name one.
    let env =
        decls
        |> List.fold
            (fun (acc: Env) d ->
                match d with
                | DUnitDecl(unitDecl, r) -> registerUnitDecl acc unitDecl r
                | _ -> acc)
            env

    /// The registry a signature is *read* with: this one, plus the group's own
    /// type declarations.
    ///
    /// Signatures are resolved up front, before anything in the group is
    /// checked, and a `type` declared beside them had not been registered yet.
    /// For a union that is invisible — an unknown name resolves to a
    /// constructor of that name, which is exactly what the declaration
    /// registers — but an alias resolves to nothing at all, so
    /// `(: run/lines (-> ProcList (List string)))` took a `ProcList` that no
    /// later `(List ProcItem)` could unify with.
    ///
    /// The declarations are registered again below, before any body, into the
    /// environment the group really uses. This copy is thrown away after the
    /// signatures have been read off it.
    ///
    /// A module's own `import/class` aliases are folded in for the same reason
    /// — `Exception` is a type here as much as a `type` declaration is one —
    /// and only the alias, since a constructor signature is resolved later and
    /// names nothing a signature elsewhere can.
    ///
    /// Imports of other modules need no such treatment: `DImport` adds nothing
    /// here, because an imported module is a group of its own that has already
    /// been checked by the time this one starts.
    ///
    /// The spellings are folded in too. A type is registered under its key, so
    /// a signature written above the `type` it names — or above the import
    /// alias a `.dll`'s reader produced — resolves the bare name through the
    /// same table everything else does, and has to see it.
    let sigRegistry =
        decls
        |> List.fold
            (fun acc d ->
                match d with
                | DType(typeDefs, _) -> fst (registerTypeDefs false typeDefs acc)
                | DTypeRec(typeDefs, _) -> fst (registerTypeDefs true typeDefs acc)
                | DImportClass(specs, _) ->
                    specs
                    |> List.map classInfoOfSpec
                    |> List.fold
                        (fun (inner: Env) info ->
                            let registry =
                                dropImportedTypeSpelling inner.CurrentModule info.Alias inner.Registry

                            { inner with
                                Registry =
                                    { registry with
                                        Aliases =
                                            Map.add
                                                info.Alias
                                                (info.TypeParams, classAliasTarget info)
                                                inner.Registry.Aliases } })
                        acc
                | DImportAlias(visible, original, kind, _) ->
                    { acc with
                        Registry =
                            addSpelling
                                visible
                                { OriginModule = acc.CurrentModule
                                  OriginalName = original
                                  Kind = kind
                                  IsMethod = false
                                  IsMutable = false }
                                acc.Registry }
                // Provisionally register traits for associated types and dyn-safety:
                // signature annotations may reference `(dyn LocalTrait #:item int)`
                // declared later in the same file. `DTrait` performs full
                // processing when reached.
                //
                // Traits whose signatures cannot be parsed during this pre-pass
                // are skipped and reported later during `def/trait`.
                | DTrait(traitName, implementorVar, holeArity, assocTypes, signatures, _, clrSpec, supers, _) ->
                    try
                        let kind = if holeArity > 0 then InlineTrait else InterfaceTrait

                        let hmSignatures =
                            match kind with
                            | InterfaceTrait ->
                                signatures
                                |> List.map (fun (name, fType, _) -> name, resolveTypeAnnotation acc.Registry fType)
                                |> Map.ofList
                            | InlineTrait -> Map.empty

                        // Only the interface name is needed to determine boxability;
                        // detailed constraints are validated on declaration.
                        let clr =
                            clrSpec
                            |> Option.map (fun (ifaceName, _, _) ->
                                { InterfaceName = ifaceName
                                  Args = []
                                  Members = Map.empty })

                        // Read, not checked, so that a signature below
                        // expands to what its constraints imply.
                        let superclasses =
                            traitSuperclasses acc.Registry traitName implementorVar holeArity supers false

                        addTrait
                            traitName
                            { ImplementorVar = implementorVar
                              AssociatedTypes = assocTypes
                              Signatures = hmSignatures
                              Kind = kind
                              HoleArity = holeArity
                              Templates = Map.empty
                              Defaults = Map.empty
                              ClrConstraint = clr
                              // Member wheres are resolved by the full
                              // `DTrait` pass; this pre-registration only
                              // exists so signatures can be parsed.
                              MemberWheres = Map.empty
                              Superclasses = superclasses
                              DynSafe =
                                dynSafety traitName implementorVar kind clr hmSignatures Map.empty
                                |> Result.bind (fun () -> superclassesBoxable acc.Registry traitName superclasses) }
                            acc
                    with _ ->
                        acc
                | _ -> acc)
            env
        |> fun withTypes -> withTypes.Registry

    // One name, two signatures. Silently unanswerable before this: the map
    // below is built from a list, so whichever came last won and the other was
    // dropped without a word. It became reachable when a `defun` was allowed to
    // write its own — the two spellings say the same thing, and saying it twice
    // is a mistake rather than a refinement.
    //
    // Trait method signatures are deliberately not in this: two traits
    // declaring a method of one name is a different question, answered by its
    // own diagnostic.
    let duplicateSignature =
        decls
        |> List.choose (function
            | DSignature(name, _, _, r) -> Some(name, r)
            | _ -> None)
        |> List.groupBy fst
        |> List.tryFind (fun (_, group) -> group.Length > 1)

    match duplicateSignature with
    | Some(name, (_, r) :: _) ->
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' has more than one type signature. A (: %s{Name.text name} ...) and a `defun` that writes its own types both declare one, so write whichever of the two you meant and not both."
    | _ -> ()

    /// Resolves a type signature and attaches the given source location `r` to any errors.
    ///
    /// We resolve signatures before checking declarations so they can refer to each other
    /// in any order. Because this happens at the module level, errors would default to 
    /// reporting the entire file's location. This helper ensures errors in the signature 
    /// point specifically to the signature's location.
    let resolveSigAt (r: Range) (ftype: FType) =
        try
            resolveTypeAnnotation sigRegistry ftype
        with ex when Diagnostics.needsLocation ex ->
            raise (Diagnostics.withLocation r ex)

    let explicitSigs =
        decls
        |> List.collect (function
            | DSignature(name, ftype, constraints, r) ->
                [ name,
                  { Type = resolveSigAt r ftype
                    Written = Some ftype
                    Constraints = signatureConstraints Spelled sigRegistry (resolveSigAt r) $"'%s{Name.text name}'" constraints } ]
            // A trait's method signatures are not put here. The trait binds its
            // methods itself, and a signature here would also be the expected
            // type of a module-level `def` that binds over a method: in a
            // module that imports the trait, `(def count 0)` was checked
            // against `count`'s arrow.
            | _ -> [])
        |> Map.ofList

    /// A trait method's signature comes from its `def/trait`, whichever kind of
    /// trait that is, so exporting one is never missing a signature.
    ///
    /// The trait's own name is here too, and has to be: a trait standing for a
    /// .NET interface declares no methods, so there is no method name to
    /// publish it by, and `(export Num)` is the only way it can cross a module
    /// boundary at all.
    let traitMethodNames =
        decls
        |> List.collect (function
            | DTrait(traitName, _, _, _, signatures, _, _, _, _) ->
                traitName :: (signatures |> List.map (fun (n, _, _) -> n))
            | _ -> [])
        |> Set.ofList

    /// Aliases bound by `import/extern` in this group.
    ///
    /// One of these has no signature and cannot be given one: it names a .NET
    /// *overload set*, and which member of it a call means is decided from that
    /// call's argument types. So it is exported as the import itself rather than
    /// as a type — the importing module re-resolves the overloads against the
    /// same metadata, exactly as this one did.
    let externAliases =
        decls
        |> List.collect (function
            | DImportExtern(specs, _) -> specs |> List.map (fun s -> s.Alias)
            | _ -> [])
        |> Set.ofList

    /// Names that already carry a signature from somewhere else: a second
    /// spelling this group declares, and anything an import brought in under
    /// any spelling.
    ///
    /// Rule 9's facade is exactly this — `(export http-get)` where `http-get`
    /// is an alias. The local-signature rule cannot apply to one, for the same
    /// reason it does not apply to `re-export`: the name was given its type
    /// where it was defined, and writing a second one here would be a copy that
    /// could disagree.
    let aliasedNames =
        decls
        |> List.collect (function
            | DAlias(newName, _, _) -> [ newName ]
            | _ -> [])
        |> Set.ofList

    /// The type names this group declares, and the `import/class` aliases it
    /// binds.
    ///
    /// A type has to be named in an `(export ...)` to cross at all, and it has
    /// no signature to be missing: what it publishes is its declaration. So the
    /// rule below has to know a type name when it sees one, or exporting one
    /// would fail asking for a signature that cannot be written.
    let declaredTypeNames =
        decls
        |> List.collect (function
            | DType(typeDefs, _)
            | DTypeRec(typeDefs, _) -> typeDefs |> List.map (fun td -> td.Name)
            | DImportClass(specs, _) -> specs |> List.map (fun s -> s.Alias)
            | _ -> [])
        |> Set.ofList

    decls
    |> List.iter (function
        | DExport(names, exprRange) ->
            for name in names do
                if
                    not (
                        Map.containsKey name explicitSigs
                        || Set.contains name traitMethodNames
                        || Set.contains name externAliases
                        || Set.contains name aliasedNames
                        || Set.contains name declaredTypeNames
                        || Map.containsKey name env.Registry.ImportAliases
                        || Map.containsKey name env.Registry.TypeSpellings
                        || Map.containsKey name env.Registry.TraitSpellings
                    )
                then
                    // The other declarations are not checked yet, so the
                    // message cannot give the inferred type.
                    let definition =
                        decls
                        |> List.tryPick (fun d ->
                            match d with
                            | DDefun(n, _, _, _, _) when n = name -> Some(declRange d)
                            | _ -> None)
                        |> Option.map (fun r -> $" above its definition at %s{Lexer.formatPos r}")
                        |> Option.defaultValue ""

                    failwithf
                        $"Export Error at %s{Lexer.formatPos exprRange}: `%s{Name.text name}` is exported and has no type signature. The type of an exported name is part of the module's interface, so it is written down: add `(: %s{Name.text name} ...)`%s{definition}."
        | _ -> ())

    let combinedSigs = Map.fold (fun acc k v -> Map.add k v acc) sigs explicitSigs

    // The suspending copy of a `defbjouble` shares the written signature, and
    // has to have it here as well as in `checkDecl`: the forward-declaration
    // fold below reads `explicitSigs`, so without this the copy is in
    // `declaredFunctions` with nothing to bind it to and a forward call to it
    // finds nothing.
    let explicitSigs =
        decls
        |> List.fold
            (fun acc d ->
                match d with
                | DDefDouble(name, _, _, _, _) ->
                    match Map.tryFind name acc with
                    | Some signature -> Map.add (Name.ofString(Naming.suspendingCopy (Name.text name))) signature acc
                    | None -> acc
                | _ -> acc)
            explicitSigs

    // Bind every function with a signature before checking them, 
    // allowing out-of-order and mutually recursive calls within the group.
    let declaredFunctions =
        decls
        |> List.collect (function
            | DDefun(name, _, _, colour, _) -> [ name, colourEffect colour ]
            // Both halves, so that a forward call to either resolves. The
            // suspending copy is bound under the same signature it will be
            // checked against, repainted — which is the same thing `checkDecl`
            // does for it a moment later, and has to agree with.
            | DDefDouble(name, _, _, _, _) -> [ name, ESync; Name.ofString(Naming.suspendingCopy (Name.text name)), EAsync ]
            | _ -> None |> Option.toList)
        |> Map.ofList

    let envWithForwardDecls =
        explicitSigs
        |> Map.fold
            (fun (acc: Env) name (signature: Signature) ->
                match Map.tryFind name declaredFunctions with
                | None -> acc
                | Some effect ->

                    let (Scheme(vars, _, schemeType)) = generalize acc (recolour effect signature.Type)
                    let constraints = signature.Constraints
                    let vars = vars @ pinOnlyVars acc.Registry vars constraints

                    let bound =
                        addBinding
                            name
                            { Scheme = Scheme(vars, constraints, schemeType)
                              IsMutable = false }
                            acc

                    // Keyword and rest parameters need their metadata just as
                    // early: a forward call that passes a keyword argument, or
                    // omits an optional one, has nothing to resolve against
                    // without it.
                    match signature.Written with
                    | Some(TArrow(mandatory, keywords, restOpt, _, _, _)) ->
                        let funMeta =
                            { MandatoryCount = mandatory.Length
                              KeywordParams =
                                keywords |> List.map (fun (n, ft) -> n, resolveTypeAnnotationEarly acc.Registry ft)
                              RestParam = restOpt |> Option.map (resolveTypeAnnotationEarly acc.Registry) }

                        { bound with FunMetas = NameMap.add name funMeta bound.FunMetas }
                    | _ -> bound)
            env

    /// The names a declaration binds that something after it could call.
    ///
    /// `Ast.boundNames` answers a different question — it includes a `defun`'s
    /// parameters, which are bound inside the body and not at module level — so
    /// this is the module-level half of it. A type, a trait and an instance are
    /// deliberately absent: standing in for one means inventing a declaration
    /// rather than a binding, and `Diagnostics.poison` covers them at report
    /// time instead.
    let declaredNames (d: Decl) : Name list =
        match d with
        | DDef(name, _, _)
        | DDefMutable(name, _, _)
        | DDefun(name, _, _, _, _) -> [ name ]
        | DDefDouble(name, _, _, _, _) -> [ name; Naming.suspendingCopyOf name ]
        | DDefTuple(names, _, _) -> names
        | DDefPattern(pattern, _, _) -> patternBinders pattern
        | DExtern(visible, _, _, _, _) -> [ visible ]
        | DAlias(visible, _, _) -> [ visible ]
        | _ -> []

    /// The names a failed declaration puts beyond use, whether or not one can be
    /// bound in its place.
    ///
    /// Wider than `declaredNames` by a type's name and a trait's methods.
    /// Neither can be stood in for by a binding — a type that failed to register
    /// is not a value, and there is nothing to put in the registry that would
    /// satisfy the declarations naming it — so these are suppressed at report
    /// time instead of substituted for.
    let poisonableNames (d: Decl) : Name list =
        match d with
        | DType(typeDefs, _)
        | DTypeRec(typeDefs, _) -> typeDefs |> List.map (fun td -> td.Name)
        | DTrait(traitName, _, _, _, signatures, _, _, _, _) ->
            traitName :: (signatures |> List.map (fun (n, _, _) -> n))
        | _ -> declaredNames d

    /// The environment a failed declaration leaves behind.
    ///
    /// Its name is bound to `forall a. a`, which every use site instantiates to
    /// a fresh variable and so unifies with anything. Without it the
    /// declarations that call it each report an unknown name, which is the
    /// first failure told again once per caller.
    ///
    /// The hazard this carries: a caller checked against a placeholder can
    /// *succeed*, and the `TDecl` it produces is built on a type nobody wrote.
    /// That is safe only because the type-check gate in
    /// `Pipeline.runFullFrontendPipeline` stops the build before anything is
    /// emitted — an environment with a placeholder in it must never reach
    /// codegen, and `Diagnostics.hasPoison` is what asserts it did not.
    ///
    /// A name that already has a binding keeps it. A `defun` with a written
    /// signature was forward-declared from that signature before the group was
    /// checked, and the signature is better information than a placeholder.
    let poisonFailed (env: Env) (d: Decl) : Env =
        Diagnostics.poison (poisonableNames d |> List.map Name.text)
        Unification.recordBindings false

        declaredNames d
        |> List.fold
            (fun (acc: Env) name ->
                if NameMap.containsKey name acc.Bindings then
                    acc
                else
                    addBinding name { Scheme = Scheme([ (Name.ofString "a") ], [], TVar (Name.ofString "a")); IsMutable = false } acc)
            env

    /// The names a declaration gives the module a definition of: a value or a
    /// function that becomes a member of the module's class.
    let ownDefinitions (d: Decl) : Name list =
        match d with
        | DDef(name, _, _)
        | DDefMutable(name, _, _)
        | DDefun(name, _, _, _, _) -> [ name ]
        | DDefDouble(name, _, _, _, _) -> [ name; Naming.suspendingCopyOf name ]
        | DDefTuple(names, _, _) -> names
        | DDefPattern(pattern, _, _) -> patternBinders pattern
        | _ -> []

    /// A function with a signature is bound before anything in the group is
    /// checked, so every use of its name means it wherever the use stands.
    let forwardDeclared =
        declaredFunctions
        |> Map.toSeq
        |> Seq.map fst
        |> Seq.filter (fun n -> Map.containsKey n explicitSigs)
        |> Set.ofSeq

    /// For each declaration, the names the module defines further down, each
    /// with where its nearest definition is.
    let definedAfter: Map<Name, Range>[] =
        let arr = Array.ofList decls
        let result = Array.create arr.Length Map.empty
        let mutable later = Map.empty

        for i in arr.Length - 1 .. -1 .. 0 do
            result[i] <- later

            for n in ownDefinitions arr[i] do
                later <- Map.add n (declRange arr[i]) later

        result

    /// Every use a declaration's expressions make of a name in `relevant`
    /// that they do not bind, with the occurrence's range, in source order.
    /// Parameters bind in a body and in keyword defaults.
    ///
    /// Only the names asked about are recorded: a pair for every name a module
    /// read was allocated and then dropped.
    let rec usesOf (relevant: Map<Name, Range>) (d: Decl) : (Name * Range) list =
        let found = ResizeArray<Name * Range>()

        let walk bound e =
            Ast.freeNamesWith (fun n r _ -> if Map.containsKey n relevant then found.Add(n, r)) false bound e

        let walkFunction (args: DefunArg list) (bodies: Expr list) =
            let bound = Set.ofList (allArgNames args)

            for a in args do
                match a with
                | KeywordArg(_, defaultExpr) -> walk bound defaultExpr
                | _ -> ()

            for b in bodies do
                walk bound b

        match d with
        | DDef(_, e, _)
        | DDefMutable(_, e, _)
        | DDefTuple(_, e, _) -> walk Set.empty e
        | DDefPattern(pattern, e, _) ->
            patternSteps pattern |> List.iter (walk Set.empty)
            walk Set.empty e
        | DDefun(_, args, body, _, _) -> walkFunction args [ body ]
        | DDefDouble(_, args, syncBody, bjoBody, _) -> walkFunction args [ syncBody; bjoBody ]
        | DTrait(_, _, _, _, _, defaults, _, _, _) -> defaults |> List.iter (usesOf relevant >> found.AddRange)
        | DImpl(_, _, _, _, _, methods, _) -> methods |> List.iter (usesOf relevant >> found.AddRange)
        | DDerived inner -> found.AddRange(usesOf relevant inner)
        | _ -> ()

        List.ofSeq found

    /// Refuses a use of a name above the module's own definition of it.
    ///
    /// A function without a signature is in scope from its definition down,
    /// so such a use is refused with a message that says so. A function with
    /// one is in `forwardDeclared`, and in scope in the whole group.
    ///
    /// Module-level values are in scope from their definition down, so with
    /// nothing else of that name the use is an unbound variable. With an import
    /// or a builtin of the name, inference took the use to mean that one, but
    /// the module's own member is what the emitted C# then names, as it does
    /// everywhere else in the module: the use read the member, before the
    /// static constructor had set it. A module's definition takes the name for
    /// the whole module, as in Racket, so the use is refused rather than left
    /// to mean either. A value's own initialiser counts as above it.
    let refuseUsesAboveDefinitions (env: Env) (index: int) (d: Decl) =
        let ownValue =
            match d with
            | DDef _
            | DDefMutable _
            | DDefTuple _
            | DDefPattern _ -> ownDefinitions d |> List.map (fun n -> n, declRange d) |> Map.ofList
            | _ -> Map.empty

        let contested =
            Map.fold (fun acc n r -> Map.add n r acc) definedAfter[index] ownValue

        // A declaration with nothing defined below it, and no value of its
        // own, has no use to refuse.
        for (n, r) in (if contested.IsEmpty then [] else usesOf contested d) do
            match Map.tryFind n contested with
            // Without a signature, nothing binds the function above its
            // definition. This covers mutual recursion too.
            | Some defined when Map.containsKey n declaredFunctions && not (Set.contains n forwardDeclared) ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: `%s{Name.text n}` is used above its definition at %s{Lexer.formatPos defined}, and has no type signature. A function without one is in scope from its definition down: move the definition up, or give the function a signature."
            | Some defined when not (Set.contains n forwardDeclared) && NameMap.containsKey n env.Bindings ->
                let where =
                    if defined = declRange d then
                        "is read by its own definition"
                    else
                        $"is used here, above this module's own definition of it at %s{Lexer.formatPos defined}"

                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: `%s{Name.text n}` %s{where}. A module-level value is in scope from its definition down, and the definition takes the name from the imported or built-in `%s{Name.text n}` for the whole module, so neither can be meant here. Move the use below the definition, or rename one of the two."
            | _ -> ()

    // A declaration with a hole that fails before its holes are reported
    // reports them still: see `Traits.refuseHoles`.
    let reportingHoles (check: unit -> 'a) () : 'a =
        try
            check ()
        with ex when Diagnostics.isDiagnostic ex && Holes.pending.Count > 0 ->
            Traits.refuseHolesAfter ex

    // One declaration's failure costs that declaration. The group is checked
    // declaration by declaration and each step reads the environment the step
    // before it produced, so a failure keeps the previous one and contributes
    // no `TDecl`: what it could not check, it does not claim to have checked.
    let checkOne (currEnv: Env, currSigs: Sigs, accDecls: (int * TDecl list) list) (index: int, d: Decl) =
        let nextEnv, nextSigs, tDecls =
            Diagnostics.recoverWith
                "type check"
                (Some(declRange d))
                (fun () -> poisonFailed currEnv d, currSigs, [])
                (reportingHoles (fun () ->
                    Holes.declaring.Value <- Set.ofList (declaredNames d)
                    refuseUsesAboveDefinitions currEnv index d

                    match d with
                    // Which implementation a failure came from. A method body
                    // is short, and often nobody wrote it — `type/derive`
                    // writes one per field, and every node a macro builds
                    // carries the *call site's* range, so the line reported is
                    // the derive form rather than the field that asked for the
                    // comparison.
                    | DImpl(traitName, target, _, _, _, _, ir)
                    | DDerived(DImpl(traitName, target, _, _, _, _, ir)) ->
                        try
                            checkDecl currEnv currSigs d
                        with ex when Diagnostics.isDiagnostic ex ->
                            let targetName =
                                match target with
                                | TName(n, _) -> Name.text n
                                | TApp(n, _, _) -> Name.text n
                                | _ -> "this type"

                            let which =
                                match d with
                                | DDerived _ -> "the derived implementation"
                                | _ -> "the implementation"

                            failwithf
                                $"%s{ex.Message}\n  in %s{which} of '%s{Name.text traitName}' for '%s{targetName}' at %s{Lexer.formatPos ir}"
                    | _ -> checkDecl currEnv currSigs d))

        nextEnv, nextSigs, (index, tDecls) :: accDecls

    // What a declaration elsewhere in the group may use wherever it stands:
    // the types, the traits and the import/class aliases. These are checked
    // first, in the order they are written; none of them has a body.
    let declaresOnly (d: Decl) =
        match d with
        | DType _
        | DTypeRec _
        | DTrait _
        | DImportClass _
        | DImportAlias _ -> true
        | _ -> false

    let declarations, rest = decls |> List.indexed |> List.partition (snd >> declaresOnly)

    let afterDeclarations =
        declarations |> List.fold checkOne (envWithForwardDecls, combinedSigs, [])

    // Then the head of every implementation, in order, so that a call above
    // an implementation resolves to it. A head that does not check is left
    // out here: it is checked again where it stands, and reported there.
    let withImplHeads =
        let (env, sigs, acc) = afterDeclarations

        let env =
            rest
            |> List.fold
                (fun (env: Env) (_, d) ->
                    let registered =
                        match d with
                        | DImpl(traitName, target, assocBindings, whereClause, _, _, r) ->
                            Diagnostics.attempt (fun () ->
                                let e, _, _, _, _, _, _ =
                                    registerImplHead Spelled env traitName target assocBindings whereClause r

                                e)
                        | DImplVia(traitName, target, via, isExtern, r) ->
                            Diagnostics.attempt (fun () ->
                                let e, _, _ = checkImplVia env sigs traitName target via isExtern r
                                e)
                        | _ -> None

                    registered |> Option.defaultValue env)
                env

        env, sigs, acc

    // The trait and the head of every implementation the group writes, also
    // of one whose head did not check. A derived implementation gives way to
    // one of these, and to one the trait has at the head already.
    let writtenHeads =
        let (env, _, _) = withImplHeads

        rest
        |> List.choose (fun (_, d) ->
            match d with
            | DImpl(traitName, target, _, _, _, _, r)
            | DImplVia(traitName, target, _, false, r) ->
                Diagnostics.attempt (fun () ->
                    traitKeyAt Spelled env.Registry r traitName, implCtorKey (resolveImplTarget env.Registry target))
            | _ -> None)
        |> List.choose (fun (traitKey, head) -> head |> Option.map (fun h -> traitKey, h))
        |> Set.ofList

    let givesWay (env: Env) (d: Decl) =
        match d with
        | DDerived(DImpl(traitKey, target, _, _, _, _, _)) ->
            match Diagnostics.attempt (fun () -> implCtorKey (resolveImplTarget env.Registry target)) with
            | Some(Some head) -> Set.contains (traitKey, head) writtenHeads || hasImplAtHead env.Registry traitKey head
            | _ -> false
        | _ -> false

    // The derived implementations that stay, with their heads registered as
    // the written ones are.
    let withImplHeads, rest =
        let (env, sigs, acc) = withImplHeads

        let rest = rest |> List.filter (fun (_, d) -> not (givesWay env d))

        let env =
            rest
            |> List.fold
                (fun (env: Env) (_, d) ->
                    match d with
                    | DDerived(DImpl(traitName, target, assocBindings, whereClause, _, _, r)) ->
                        Diagnostics.attempt (fun () ->
                            let e, _, _, _, _, _, _ =
                                registerImplHead Keyed env traitName target assocBindings whereClause r

                            e)
                        |> Option.defaultValue env
                    | _ -> env)
                env

        (env, sigs, acc), rest

    let finalEnv, finalSigs, typedDeclsByIndex = rest |> List.fold checkOne withImplHeads

    // In the order the group is written.
    let typedDecls = typedDeclsByIndex |> List.sortBy fst |> List.collect snd

    // A `(:deprecated ...)` holds once the group's bindings are made, so it
    // may stand anywhere in the group: before its definition, binding the
    // name would take it out of `DeprecatedNames` again. The group's own
    // uses do not warn, so a module may go on using what it deprecates. Its
    // importers' uses warn.
    let finalEnv =
        decls
        |> List.fold
            (fun (acc: Env) d ->
                match d with
                | DDeprecated(name, instead, r) ->
                    if not (NameMap.containsKey name acc.Bindings) then
                        failwithf
                            $"Type Error at %s{Lexer.formatPos r}: (:deprecated %s{Name.text name} ...) names nothing this module binds."

                    { acc with DeprecatedNames = Map.add name instead acc.DeprecatedNames }
                | _ -> acc)
            finalEnv

    // An implementation of a trait with superclasses holds only where they
    // hold too: `(impl (Ord T))` needs `Eq` at `T`. Checked once the whole
    // group is, so the `Eq` may come after the `Ord`. The implementation's
    // own where clause is what may be assumed, and it already holds what its
    // constraints imply: `(where (Ord %a))` gives `(Eq %a)` as well.
    let registry = finalEnv.Registry

    let rec holds (givens: TraitConstraint list) (traitName: Name) (t: HMType) (r: Range) (describe: string) : bool =
        match prune registry t with
        // At a variable only a given answers, unless the trait has a blanket:
        // then every type has an implementation of it, its own or that one.
        | TVar _ as v ->
            Map.containsKey traitName registry.BlanketImpls
            || givens |> List.exists (fun g -> g.TraitName = traitName && g.TargetType = v)
        | ground when isClrTrait registry traitName ->
            match Map.tryFind traitName registry.Traits with
            | Some { ClrConstraint = Some clr } -> Traits.checkClrConstraint finalEnv clr traitName ground r describe
            | _ -> ()

            true
        | (TCon _ | TTuple _ | TFun _) as ground ->
            match implFor registry traitName ground with
            | Some(target, subst) ->
                target.Constraints
                |> List.forall (fun c -> holds givens c.TraitName (substTypeVars subst c.TargetType) r describe)
            | None -> false
        | _ -> false

    // Every implementation written in the module, a `#:via` one included,
    // which has no declaration of its own.
    for traitName, targetType, r in
        finalEnv.ImplSites
        |> Map.toList
        |> List.choose (fun ((m, traitName, target), (targetType, r)) ->
            if m = finalEnv.CurrentModule then Some((Name.text traitName, target), (traitName, targetType, r)) else None)
        |> List.sortBy fst
        |> List.map snd do
        match Map.tryFind traitName registry.Traits with
        | Some info when not info.Superclasses.IsEmpty ->
            let givens =
                match implKey targetType |> Option.bind (fun k -> ChampMap.tryFind (RegistryKey.impl traitName k) registry.ImplTargets) with
                | Some target -> target.Constraints
                | None -> []

            let implementor = Map.ofList [ Name.ofString("'" + Name.text info.ImplementorVar), targetType ]

            for s in info.Superclasses do
                let shown = DotNetInterop.showType targetType
                let describe = $"by '%s{Naming.showTraitName (Name.text traitName)}', which requires it of every implementor"

                if not (holds givens s.TraitName (substTypeVars implementor s.TargetType) r describe) then
                    let fix =
                        match targetType with
                        | TCon(_, args) when args |> List.exists (function TVar _ -> true | _ -> false) ->
                            $"Write an implementation of '%s{Naming.showTraitName (Name.text s.TraitName)}' for %s{shown}, and give this implementation's where clause what that one needs."
                        | _ -> $"Write an implementation of '%s{Naming.showTraitName (Name.text s.TraitName)}' for %s{shown}."

                    failwithf
                        $"Type Error at %s{Lexer.formatPos r}: '%s{Naming.showTraitName (Name.text traitName)}' requires '%s{Naming.showTraitName (Name.text s.TraitName)}' of every implementor, and '%s{Naming.showTraitName (Name.text s.TraitName)}' does not hold for %s{shown} here. %s{fix}"
        | _ -> ()

    finalEnv, finalSigs, typedDecls

