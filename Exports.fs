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

/// Filling in what a compiled module publishes about itself.
///
/// The shape of it, and the reading and writing, are `ModuleMetadata`. This is
/// where a module's typed AST and inference environment are turned into one:
/// the *types* of exported bindings, the traits and impls those bindings
/// dispatch through, the foreign imports they resolve overloads against, the
/// bodies that may be inlined at a call site, and the names that are macros
/// rather than functions.
///
/// Only a library publishes any of it. An executable has no importer.
module Bjolang.Exports

open Bjolang

/// The type of a checked binding, as the source a `(: name ...)` would be
/// written in.
///
/// A function's flat type says how many arguments it takes, not which of them
/// are keyword arguments — and a keyword name is part of the calling
/// convention. Flattening it meant an importer could not pass one at all: the
/// shorter argument list it wrote would not unify.
///
/// At module level rather than inside `metadata`, because the REPL needs it
/// too: an exported name has to carry a signature, `Inference` refuses to
/// publish one without, and at a prompt there is no author to have written one.
/// The REPL writes back exactly what was inferred, which is what makes an entry
/// mean what the same lines in a file would.
let signatureText (env: TypedAST.Env) (name: Name) (t: TypedAST.HMType) : string =
    match NameMap.tryFind name env.FunMetas, t with
    | Some meta, TypedAST.TFun(argTypes, ret, eff) when
        not meta.KeywordParams.IsEmpty || meta.RestParam.IsSome
        ->
        let mandatory =
            argTypes |> List.truncate meta.MandatoryCount |> List.map Codegen.serializeHMType

        let keywords =
            meta.KeywordParams
            |> List.map (fun (n, kt) -> $"(#:%s{Name.text n} {Codegen.serializeHMType kt})")

        let rest =
            match meta.RestParam with
            | Some rt -> [ $"#:rest {Codegen.serializeHMType rt}" ]
            | None -> []

        // The head carries the colour, exactly as it does in the flat case
        // below and in `Codegen.serializeFType`. It used to be written `->`
        // outright, and the effect dropped on the floor: a `defbjo` with a
        // keyword or a rest parameter was published as an ordinary function, so
        // an importer's `callSuspends` said no and the call was emitted without
        // its `await`. That is not a type error anywhere — the C# compiler is
        // what eventually refuses it, with "cannot implicitly convert
        // ValueTask<T> to T" in a file nobody wrote.
        "(" + TypedAST.arrowHead eff + " "
        + String.concat " " (mandatory @ keywords @ rest @ [ Codegen.serializeHMType ret ])
        + ")"
    | _ -> Codegen.serializeHMType t

/// One constraint of a published `(where ...)`, with the associated types it
/// pins: `(Iterable 's #:elem (Tuple 'k 'v))`.
let private constraintText (c: TypedAST.TraitConstraint) : string =
    let pins =
        c.Pins
        |> List.map (fun (pn, t) -> $" #:%s{Name.text pn} %s{Codegen.serializeHMType t}")
        |> String.concat ""

    $"(%s{Name.text c.TraitName} %s{Codegen.serializeHMType c.TargetType}%s{pins})"

/// The whole `(: name type (where ...))` form for a checked binding, or nothing
/// if there is no binding of that name to read a type off.
let signatureForm (env: TypedAST.Env) (name: Name) : string option =
    NameMap.tryFind name env.Bindings
    |> Option.map (fun b ->
        let (TypedAST.Scheme(_, constraints, t)) = b.Scheme

        let constraintsText =
            if constraints.IsEmpty then
                ""
            else
                let parts = constraints |> List.map constraintText

                " (where " + String.concat " " parts + ")"

        $"(: %s{Name.text name} %s{signatureText env name t}%s{constraintsText})")

/// Everything but `Deps`, which is the driver's to fill in: it knows what was
/// linked, and this knows what was declared.
/// `#:raises (T ...)` or `#:no-raise` as an import writes it, with a space
/// before it, or nothing.
let private raisesText (r: Ast.RaisesDecl) : string =
    match r with
    | Ast.Undeclared -> ""
    | Ast.NoRaise -> " #:no-raise"
    | Ast.Raises names -> " #:raises (" + String.concat " " names + ")"

let metadata
    (env: TypedAST.Env)
    (typedAst: TypedAST.TDecl list)
    (declaredMacros: string list)
    (declaredPatternMacros: string list)
    (declaredHashMacros: string list)
    (declaredClauseMacros: string list)
    (declaredAccMacros: string list)
    (inputFilePath: string)
    (isLibrary: bool)
    : ModuleMetadata.Published =
    // The values this module imports and its macros' templates name: a
    // template's name is a quoted symbol in the transformer's code. Each is
    // published as an implicit export below, with the module that defines it,
    // so rule 2 resolves the name to that binding wherever a macro of this
    // module is used: also where its module is not imported, and where the
    // using module binds the name itself. The prelude's are left to rule 3:
    // every module sees the prelude.
    let macroScope =
        let publishesMacros =
            not (
                declaredMacros.IsEmpty
                && declaredPatternMacros.IsEmpty
                && declaredHashMacros.IsEmpty
                && declaredClauseMacros.IsEmpty
                && declaredAccMacros.IsEmpty
            )

        if not (isLibrary && publishesMacros) then
            []
        else
            let written =
                typedAst
                |> List.fold
                    (TypeVisitor.foldDecl (fun acc (e: TypedAST.TypedExpr) ->
                        match e.Node with
                        | TypedAST.TSymbol s -> Set.add s acc
                        | _ -> acc))
                    Set.empty

            let prelude = Naming.moduleKeyOfPath (System.IO.Path.Combine(Paths.libDir, "std", "prelude.bjo"))

            // (std prelude) re-exports all of its core, so every module sees
            // the core's names too.
            let preludeCore =
                Naming.moduleKeyOfPath (System.IO.Path.Combine(Paths.libDir, "std", "prelude", "core.bjo"))

            env.Registry.ImportAliases
            |> Name.entriesByText
            |> List.choose (fun (visible, alias) ->
                if alias.Kind = Bjolang.Ast.AliasDef
                   && alias.OriginModule <> ""
                   && alias.OriginModule <> prelude
                   && alias.OriginModule <> preludeCore
                   && Set.contains visible written then
                    Some(visible, alias.OriginModule, alias.OriginalName)
                else
                    None)

    let exports =
        typedAst
        |> TypedAST.collectDecls (function
            | TypedAST.TExport(names, _)
            | TypedAST.TReExport(names, _) -> names
            | _ -> [])

    /// The names a `(re-export ...)` wrote, on their own.
    ///
    /// The one place the two forms have to be told apart. `export` publishes
    /// what this module declared and `re-export` publishes what it imported,
    /// and for a *type* that difference is the whole of it: one is a
    /// declaration of this module's, the other is somebody else's declaration
    /// passed on under their key.
    let reExports =
        typedAst
        |> TypedAST.collectDecls (function
            | TypedAST.TReExport(names, _) -> names
            | _ -> [])

    /// Every type declaration in the compilation, with the module that made
    /// it.
    ///
    /// `collectDecls` would gather the declarations in one line and lose the
    /// module, which is exactly what a re-exported one has to carry: it is
    /// published under its owner's key, the importer registers it as its
    /// owner's, and the bare spelling of each of a union's cases is derived
    /// from that same module name on the far side.
    let rec typeDeclarations (moduleName: string) (ds: TypedAST.TDecl list) =
        ds
        |> List.collect (function
            | TypedAST.TModule(name, inner, _) -> typeDeclarations (Name.text name) inner
            | TypedAST.TType(defs, _) -> defs |> List.map (fun d -> moduleName, d, false)
            | TypedAST.TTypeRec(defs, _) -> defs |> List.map (fun d -> moduleName, d, true)
            | _ -> [])

    let allTypeDeclarations =
        typeDeclarations (Naming.moduleKeyOfPath inputFilePath) typedAst

    // The types *this* module declares, and not a dependency's.
    //
    // A declaration is published under the key it was given, and a key names
    // the module that declared it — so republishing a dependency's would offer
    // an importer a second copy of something that is already reachable, under a
    // name that says where the first one lives. What an importer needs from a
    // type it never imported is that the signatures mentioning it resolve, and
    // a key resolves to itself.
    let ownModuleDecls =
        let ownName = Naming.moduleKeyOfPath inputFilePath

        typedAst
        |> List.collect (function
            | TypedAST.TModule(name, inner, _) -> if Name.text name = ownName then inner else []
            | other -> [ other ])

    /// A declaration's key back to the name source wrote, which is the name an
    /// `(export ...)` list holds: `registerTypeDefs` re-keyed every declaration
    /// in this module before it reached here.
    let bare = Naming.bareTypeNameOf (Naming.moduleKeyOfPath inputFilePath)

    /// Every type this module declares, exported or not, under its source name.
    /// The gate below needs the whole set to tell "not exported" from "not
    /// mine": a type belonging to a dependency is reachable through that
    /// dependency and is nobody's leak.
    let ownTypeNames =
        ownModuleDecls
        |> TypedAST.collectDecls (function
            | TypedAST.TType(defs, _)
            | TypedAST.TTypeRec(defs, _) -> defs |> List.map (fun d -> bare d.Name)
            | _ -> [])
        |> Set.ofList

    /// The types that cross.
    ///
    /// A type is published only if it is named in an `(export ...)`, so the
    /// export list is the whole truth about a module's surface. One marked
    /// `#:opaque` is published whole, marker included: the bodies this module
    /// publishes have to check where they are spliced, and the importer is what
    /// keeps the representation to this module's code.
    /// This module's grammars that cross: those with a production named in an
    /// `(export ...)`. A grammar crosses whole, with every production's type,
    /// because a literal of one production is read through the others.
    /// By grammar name, each with its productions by key, the first one the
    /// grammar's own.
    let grammarsToExport: (Name * (Name * TypedAST.GrammarProduction) list) list =
        let own = Naming.moduleKeyOfPath inputFilePath

        env.Registry.Grammars
        |> Name.entriesByText
        |> List.filter (fun (key, p) -> Naming.typeKeyOf own p.Name = key)
        |> List.groupBy (fun (_, p) -> p.Grammar)
        |> List.filter (fun (_, productions) -> productions |> List.exists (fun (_, p) -> List.contains p.Name exports))
        |> List.map (fun (grammar, productions) ->
            let first, rest = productions |> List.partition (fun (_, p) -> p.Name = grammar)
            grammar, first @ rest)

    let grammarTypeKeys =
        grammarsToExport |> List.collect (fun (_, productions) -> List.map fst productions) |> Set.ofList

    let typesToExport =
        ownModuleDecls
        |> TypedAST.collectDecls (function
            | TypedAST.TType(defs, _) -> defs |> List.map (fun d -> d, false)
            | TypedAST.TTypeRec(defs, _) -> defs |> List.map (fun d -> d, true)
            | _ -> [])
        |> List.filter (fun ((td: Ast.TypeDef), _) ->
            List.contains (bare td.Name) exports || grammarTypeKeys.Contains td.Name)

    /// The types that crossed under their own name.
    ///
    /// What the leak check below tests against, and it deliberately includes
    /// the opaque ones: naming an opaque type in a signature is fine, since the
    /// importer can resolve the name. What it cannot resolve is a type that was
    /// not published at all.
    let exportedTypeNames =
        typesToExport |> List.map (fun ((td: Ast.TypeDef), _) -> bare td.Name) |> Set.ofList

    /// The types this module declares and does not export, as (key, name).
    let withheld =
        Set.difference ownTypeNames exportedTypeNames
        |> Name.sortByText
        |> List.map (fun n -> Naming.typeKeyOf (Naming.moduleKeyOfPath inputFilePath) n, n)

    let isDelimiter (c: char) =
        System.Char.IsWhiteSpace c || c = '(' || c = ')' || c = '"'

    /// Does `text` hold `token` with a delimiter at both ends?
    let mentionsToken (text: string) (token: string) =
        let rec scan (from: int) =
            match text.IndexOf(token, from, System.StringComparison.Ordinal) with
            | -1 -> false
            | i ->
                let before = i = 0 || isDelimiter text[i - 1]
                let after = i + token.Length >= text.Length || isDelimiter text[i + token.Length]
                if before && after then true else scan (i + 1)

        scan 0

    /// Every name source may write for a withheld type: its key, its name, and
    /// the names of its cases. A record's constructor is its name.
    let withheldSpellings =
        let withheldNames = withheld |> List.map snd |> Set.ofList

        ownModuleDecls
        |> TypedAST.collectDecls (function
            | TypedAST.TType(defs, _)
            | TypedAST.TTypeRec(defs, _) -> defs
            | _ -> [])
        |> List.filter (fun (td: Ast.TypeDef) -> Set.contains (bare td.Name) withheldNames)
        |> List.collect (fun td ->
            let cases =
                match td.Kind with
                | Ast.Union cases ->
                    cases
                    |> List.map (function
                        | Ast.SimpleCase(n, _) -> n
                        | Ast.DataCase(n, _, _) -> n)
                | _ -> []

            td.Name :: bare td.Name :: cases)
        |> List.distinct

    /// The first withheld type that `text` names. A key is one token, so a hit
    /// with a delimiter at both ends is a reference and nothing else.
    let withheldIn (text: string) : Name option =
        withheld |> List.tryPick (fun (key, name) -> if mentionsToken text (Name.text key) then Some name else None)

    /// Can a published body name `n`? Not when `n` is a binding of this module
    /// whose type names a withheld type: `n` would be exported with the body,
    /// and an importer could not resolve its type. Such a body is not
    /// published, because an importer that does not have it makes a call.
    let reachableFromBody (n: Name) =
        List.contains n exports
        || match NameMap.tryFind n env.Bindings with
           | Some b ->
               let (TypedAST.Scheme(_, constraints, t)) = b.Scheme

               let text =
                   Codegen.serializeHMType t
                   :: (constraints |> List.map (fun c -> Codegen.serializeHMType c.TargetType))
                   |> String.concat " "

               (withheldIn text).IsNone
           | None -> true

    /// A body is published when it can be written out, every name it reaches
    /// can be exported, and it does not name a withheld type or a constructor
    /// of one: an importer cannot resolve such a name, so the splice would
    /// fail and fall back to a call, with a warning.
    let publishableBody (tpl: TypedAST.InlineTemplate) =
        let parts = tpl.Body.Value :: tpl.Defaults.Value

        parts |> List.forall Codegen.isSerializableTemplate
        && tpl.Qualification |> Map.forall (fun n _ -> reachableFromBody n)
        && parts
           |> List.forall (fun part ->
               let text = Codegen.serializeExpr part
               withheldSpellings |> List.forall (fun s -> not (mentionsToken text (Name.text s))))

    
    /// The traits declared *in this module*, exported or not.
    ///
    /// The gate on publishing implementations needs the whole set to tell "a
    /// trait of mine that stayed behind" from "a trait I imported": the first
    /// is unreachable from an importing module and the second is the very case
    /// that makes publishing an impl necessary. The registry cannot answer it,
    /// since it holds every trait in scope, a dependency's included.
    let ownTraitNames =
        ownModuleDecls
        |> TypedAST.collectDecls (function
            | TypedAST.TTrait(traitName, _, _, _, _, _, _) -> [ traitName ]
            | _ -> [])
        |> Set.ofList

    /// The implementations written *in this module*, keyed as the registry keys
    /// them.
    ///
    /// The registry holds every impl in scope, imported ones included, so it
    /// cannot answer "which are mine" on its own — and republishing an imported
    /// impl would have every module in a chain claim the same one.
    let ownImplKeys =
        ownModuleDecls
        |> TypedAST.collectDecls (function
            | TypedAST.TImpl(traitName, _, _, targetType, _, _, _, _) ->
                match TypedAST.implCtorKey targetType, TypedAST.implKey targetType with
                | Some ctor, Some key when Name.text ctor <> TypedAST.BlanketCtor -> [ TypedAST.RegistryKey.impl traitName key ]
                | _ -> []
            | _ -> [])
        |> Set.ofList
        // A `#:via` implementation has no declaration of its own to collect,
        // only its record of where it was written.
        |> Set.union (
            env.ImplSites
            |> Map.toList
            |> List.choose (fun ((m, traitName, key), _) ->
                match ChampMap.tryFind (TypedAST.RegistryKey.impl traitName key) env.Registry.ImplTargets with
                | Some { Via = Some _ } when m = Naming.moduleKeyOfPath inputFilePath -> Some(TypedAST.RegistryKey.impl traitName key)
                | _ -> None)
            |> Set.ofList
        )

    // A trait travels with its methods. Whichever module publishes a
    // trait method has to publish the trait itself and every
    // implementation of it, or the importer sees a plain function whose
    // associated types cannot be resolved and whose calls cannot be
    // dispatched to an impl class.
    let traitMethodNames (info: TypedAST.TraitInfo) =
        (info.Signatures |> Map.toList |> List.map fst)
        @ (info.Templates |> Map.toList |> List.map fst)

    // A trait is published when one of its methods is, which is how a trait has
    // always crossed — or when the trait's own *name* is exported, which is the
    // only way a trait with no methods can. A CLR constraint is exactly that: it
    // declares no members, so there is no method name to publish it by.
    //
    // `TraitMethodNames` is what makes "one of its methods" mean the method
    // rather than the spelling. A module that binds over `sign` and exports that
    // used to publish `Num` as though it had declared it, and to drop the
    // binding it actually meant to export — the name was read as the method on
    // both counts.
    //
    // A method is bound under its key, and the export list holds the name
    // source wrote, which is the bare one.
    let stillTheMethod (traitName: Name) (m: Name) =
        Set.contains (Naming.traitMethodKeyOf traitName m) env.TraitMethodNames

    let exportedTraits =
        env.Registry.Traits
        |> Map.filter (fun traitName info ->
            List.contains traitName exports
            || List.contains (Naming.bareTraitNameOf traitName) exports
            || traitMethodNames info
               |> List.exists (fun m -> List.contains m exports && stillTheMethod traitName m))

    // Both spellings of each: a body names a method by the name it wrote, and
    // what is bound is the key.
    let exportedTraitMethods =
        exportedTraits
        |> Map.toList
        |> List.collect (fun (traitName, info) ->
            traitMethodNames info
            |> List.filter (stillTheMethod traitName)
            |> List.collect (fun m -> [ m; Naming.traitMethodKeyOf traitName m ]))
        |> Set.ofList

    // Every inline template belonging to a trait this module publishes.
    //
    // A template that will not serialize is simply left out: whoever
    // imports it then calls the landing pad, which is always correct and
    // is emitted for every impl method regardless.
    //
    // An impl of this module for a trait of another module publishes its
    // templates too, so that an importer splices its methods as it splices
    // those of an impl in its own module. Otherwise a call reached it through
    // its dictionary: a loop over a collector of a library built a conditional
    // impl's dictionary at each step, and called each step through an
    // interface. A splice of a method that does nothing, such as the default
    // `iterable-end`, also lets `Simplify` remove the loop guard that calls it.
    let inlineTemplatesToExport =
        env.Registry.InlineMethods
        |> ChampMap.toList
        |> List.map (fun (key: TypedAST.RegistryKey.Inline, tpl) -> (key.Trait, key.Method, key.Key), tpl)
        |> List.sortBy (fun ((traitName, m, implKey), _) -> Name.text traitName, Name.text m, implKey)
        |> List.filter (fun ((traitName, _, implKey), (tpl: TypedAST.InlineTemplate)) ->
            (Map.containsKey traitName exportedTraits
             || Set.contains (TypedAST.RegistryKey.impl traitName implKey) ownImplKeys)
            && publishableBody tpl)

    // The body of every exported constrained generic, so that an importer can
    // copy it at a ground instantiation instead of passing a dictionary.
    //
    // Filtered to the exports for the reason `blockingDefs` is: a private
    // helper is nothing anyone outside can call; but see the `#:inline`
    // helpers below. A body read back from a
    // dependency is here too when this module re-exports the name — it carries
    // its own `OriginModule`, so it goes on pointing at where it was written.
    //
    // A body that will not serialize is left out. Whoever imports it then calls
    // the generic function, which is always correct.
    //
    // A function that a published body names is published too, exported or
    // not, and so is one that it names in turn, when its own module would
    // inline it: one written `#:inline`, whatever its size, and one that
    // `TraitInline.publishBodies` took for a call given a function, which is
    // within the size budget. The splice of the body in an importer meets
    // the call, and copies it by the rules it would meet at home, only if
    // the body is there. A collector's step that called a private helper
    // written `#:inline` was otherwise a call in the importer's loop, which
    // .NET inlined only with its dynamic profile. A helper with a
    // `(where ...)` is not published. The helper is then an implicit export
    // below, as any name a published body names is.
    let constrainedBodiesToExport =
        let publishable =
            // In the order of the names' text: an imported body is parsed
            // when it is first read, and parsing draws fresh names.
            env.Registry.ConstrainedBodies
            |> Name.entriesByText
            |> List.filter (fun (_, tpl: TypedAST.InlineTemplate) -> publishableBody tpl)
            |> Map.ofList

        let exported =
            publishable |> Map.filter (fun name _ -> List.contains name exports)

        let unconstrainedHere (name: Name) =
            match NameMap.tryFind name env.Bindings with
            | Some { Scheme = TypedAST.Scheme(_, [], _) } -> true
            | _ -> false

        let namedBy (tpls: TypedAST.InlineTemplate list) =
            tpls |> List.collect (fun tpl -> tpl.Qualification |> Map.toList |> List.map fst) |> List.distinct

        let rec grow (published: Map<Name, TypedAST.InlineTemplate>) (frontier: TypedAST.InlineTemplate list) =
            let found =
                namedBy frontier
                |> List.choose (fun name ->
                    match Map.tryFind name publishable with
                    | Some tpl when (tpl.Inline || unconstrainedHere name) && not (Map.containsKey name published) ->
                        Some(name, tpl)
                    | _ -> None)

            if found.IsEmpty then
                published
            else
                grow (found |> List.fold (fun acc (n, t) -> Map.add n t acc) published) (List.map snd found)

        grow exported ((exported |> Map.toList |> List.map snd) @ (inlineTemplatesToExport |> List.map snd))
        |> Name.entriesByText

    // A body's free variables have to be reachable from the
    // importing module, or re-inference at the splice fails and the call
    // falls back to one. Anything an exported template names is
    // therefore exported too — including a helper this module itself
    // imported from a third one, which is where the qualification points.
    //
    // Published as *implicit*: an importer binds such a name only under its
    // qualified reference, which source cannot write, so a private helper does
    // not become callable by whoever imports the body, and two libraries'
    // helpers of one name do not meet in the importer's scope.
    //
    // Each is the name the body writes, and the key its binding is found under
    // here. They differ for a body this module republishes, a facade's: the
    // helper it names may be bound here under its qualified reference alone,
    // because it reached this module implicitly too, and it is passed on the
    // same way.
    // What the templates of a re-exported macro may name, where this module
    // binds it: under its qualified reference, or under its own name when it
    // was imported from that module.
    let reExportScope =
        if not isLibrary then
            []
        else
            ModuleMetadata.reExportedMacroScope.Value
            |> List.choose (fun (home, original) ->
                let original = Name.ofString original
                let qualified = Naming.qualifiedBindingOf home original

                if NameMap.containsKey qualified env.Bindings then
                    Some(original, qualified)
                else
                    match Map.tryFind original env.Registry.ImportAliases with
                    | Some alias when alias.OriginModule = home && alias.OriginalName = original ->
                        Some(original, original)
                    | _ -> None)

    let autoExportKeys =
        (inlineTemplatesToExport
         |> List.collect (fun (_, (tpl: TypedAST.InlineTemplate)) -> Name.entriesByText tpl.Qualification))
        @ (constrainedBodiesToExport
           |> List.collect (fun (_, (tpl: TypedAST.InlineTemplate)) -> Name.entriesByText tpl.Qualification))
        @ (macroScope |> List.map (fun (visible, home, original) -> visible, Naming.qualifiedBindingOf home original))
        @ reExportScope
        |> List.filter (fun (n, _) ->
            not (List.contains n exports) && not (Set.contains n exportedTraitMethods))
        |> List.choose (fun (n, qualified) ->
            if NameMap.containsKey n env.Bindings then Some(n, n)
            elif NameMap.containsKey qualified env.Bindings then Some(n, qualified)
            else None)
        |> List.distinctBy fst

    let autoExports = autoExportKeys |> List.map fst

    /// The suspending copies of implicit exports, which are published beside
    /// them and are no more callable than they are.
    let implicitTwins =
        autoExportKeys
        |> List.choose (fun (n, key) ->
            if n = key then Map.tryFind n env.Registry.DoubleDefs else None)
        |> List.filter (fun twin -> not (List.contains twin exports))
        |> Set.ofList

    if isLibrary && not autoExports.IsEmpty then
        Diagnostics.progress (
            sprintf
                "Auto-exporting %d name(s) reachable only through an exported body: %s"
                autoExports.Length
                (autoExports |> List.map Name.text |> String.concat ", "))

    // The `import/extern` aliases this module has to publish.
    //
    // An alias is not a binding and has no signature, so neither
    // `exportedDef` nor `autoExports` can carry one: what an
    // importer needs is the *import*, so that it resolves the overload
    // set against the same .NET metadata this module did.
    //
    // Two ways in. An alias may be exported outright, which is the only
    // way to publish an overloaded foreign method under one name. Or an
    // exported inline template may name one — `(defun (abs x) (clr-abs
    // x))` as a trait default, say — in which case the alias travels
    // whether or not anybody meant to export it, for the same reason
    // `autoExports` exists: an unreachable free name makes re-inference
    // at the splice fail, and the call silently falls back to the
    // landing pad.
    // An alias a *body* names is published under a name that source code
    // will not collide with, and the body is rewritten to use it.
    //
    // Publishing it under its own name would be a capture bug rather
    // than a convenience. A spliced template is re-inferred in the
    // importing module's scope, so a module that happened to define
    // `clr-abs` would have its definition silently become the meaning of
    // the library's `abs` — a wrong answer, with nothing said about it.
    // The mangled name means the body still refers to what it referred
    // to where it was written, whatever the importer calls things.
    let publishedAliasPrefix = "clr_import__"

    let publishedAliasOf (alias: Name) : Name =
        if (Name.text alias).StartsWith publishedAliasPrefix then
            alias
        else
            let modTag = Naming.moduleNameOfPath inputFilePath

            Name.ofString $"%s{publishedAliasPrefix}%s{modTag}__%s{Name.text alias}"

    /// The `import/class` alias whose constructor `n` names, as `MutableHeap`
    /// for `MutableHeap.`.
    let constructedClass (name: Name) =
        let n = Name.text name

        if n.Length > 1 && n.EndsWith "." then
            Map.tryFind (Name.ofString(n.Substring(0, n.Length - 1))) env.Registry.ClrClasses
        else
            None

    /// The aliases a body names, and what each is published as. A constructor
    /// of an `import/class` alias, `(MutableHeap. ...)`, is published as an
    /// `import/class` of its own under the same kind of name.
    let bodyExternSubst (bound: Set<Name>) (body: Ast.Expr) =
        AlphaRename.freeNames bound body
        |> Name.sortByText
        |> List.choose (fun n ->
            if Map.containsKey n env.Registry.ClrExterns then
                Some(n, publishedAliasOf n)
            else
                constructedClass n
                |> Option.map (fun info -> n, Name.ofString(Name.text (publishedAliasOf info.Alias) + ".")))
        |> Map.ofList

    let caseOfSeveral (n: Name) =
        match Map.tryFind n env.Registry.CaseSpellings with
        | Some(_ :: _ :: _) -> true
        | _ -> false

    /// The key a spelling of a declared constructor stands for here.
    ///
    /// And of a trait method: a default body calls the trait's methods, and an
    /// importer that prefixed the trait's module has no bare name for them.
    let valueKeyOf (n: Name) =
        match Map.tryFind n env.Registry.ImportAliases with
        // A name cases of several unions have is a spelling of none of them:
        // each use was keyed by `keyChosenCases`, and one inference chose
        // nothing for is left as written.
        | Some a when a.Kind = Ast.AliasConstructor && caseOfSeveral n -> None
        | Some a when a.Kind = Ast.AliasConstructor && (Name.text a.OriginalName).Contains "." -> Some a.OriginalName
        | Some a when a.Kind = Ast.AliasMethod && Naming.bareTraitNameOf a.OriginalName <> a.OriginalName ->
            Some a.OriginalName
        | _ -> None

    /// The key a spelling of a declared type stands for here.
    ///
    /// An `import/class` alias is keyed to the .NET type it stands for, which
    /// is a name that resolves to the same type in every module. The name is
    /// the one the alias resolves to, so a nested type such as
    /// ``PriorityQueue`2+UnorderedItemsCollection`` is keyed as the
    /// signatures of the published externs spell it.
    let typeKeyOf (n: Name) =
        match Map.tryFind n env.Registry.TypeSpellings with
        | Some a when (Name.text a.OriginalName).Contains "." -> Some a.OriginalName
        | Some _ -> None
        | None ->
            let variable (p: Name) =
                TypedAST.TVar(if (Name.text p).StartsWith "'" then p else Name.ofString("'" + Name.text p))

            match Map.tryFind n env.Registry.ClrClasses, Map.tryFind n env.Registry.Aliases with
            | Some _, Some(parameters, TypedAST.TCon(clrName, args)) when
                (Name.text clrName).Contains "." && args = List.map variable parameters
                ->
                Some clrName
            | _ -> None

    /// The key a spelling of a trait stands for here.
    let traitKeyOf (n: Name) =
        match Map.tryFind n env.Registry.TraitSpellings with
        | Some a when Naming.bareTraitNameOf a.OriginalName <> a.OriginalName -> Some a.OriginalName
        | _ -> None

    /// A body as it is published: the foreign aliases it names under the
    /// names they are published as, and its types and constructors as their
    /// keys (see `AlphaRename.keyTypeSpellings`), so that where it is spliced
    /// it does not depend on what the importer calls them.
    let publishBody (parameters: Name list) (body: Ast.Expr) =
        let chosen (r: Lexer.Range) (n: Name) =
            match TypeEnv.chosenCases.TryGetValue((r, n)) with
            | true, key -> Some key
            | _ -> None

        let body = AlphaRename.keyChosenCases chosen body
        let body = AlphaRename.renameFree (bodyExternSubst (Set.ofList parameters) body) body
        AlphaRename.keyTypeSpellings valueKeyOf typeKeyOf traitKeyOf (fun n -> NameMap.containsKey n env.Bindings) parameters body

    // A trait's defaults are published with it, and are spliced into an
    // importing module's own implementations, so they are bodies in
    // exactly the same sense as a template.
    let exportedTraitDefaults =
        exportedTraits
        |> Name.entriesByText
        |> List.collect (fun (_, (info: TypedAST.TraitInfo)) -> info.Defaults |> Name.entriesByText)

    let externsNamedByBodies =
        (inlineTemplatesToExport
         |> List.collect (fun (_, (tpl: TypedAST.InlineTemplate)) ->
             bodyExternSubst (Set.ofList tpl.Params) tpl.Body.Value |> Name.entriesByText))
        @ (constrainedBodiesToExport
           |> List.collect (fun (_, (tpl: TypedAST.InlineTemplate)) ->
               let inBody = bodyExternSubst (Set.ofList (tpl.Params @ tpl.Keywords)) tpl.Body.Value

               let inDefaults =
                   tpl.Defaults.Value
                   |> List.mapi (fun i d -> bodyExternSubst (Set.ofList (tpl.Params @ List.truncate i tpl.Keywords)) d)

               (inBody :: inDefaults) |> List.collect Name.entriesByText))
        @ (exportedTraitDefaults
           |> List.collect (fun (_, decl) ->
               match decl with
               | Ast.DDefun(_, args, body, _, _) ->
                   let params' = Ast.mandatoryNames args
                   bodyExternSubst (Set.ofList params') body |> Name.entriesByText
               | _ -> []))
        |> List.distinct

    let externsToExport =
        // Exported by name — published as itself, because that name is
        // the one the importing module is meant to write.
        (exports
         |> List.choose (fun n -> Map.tryFind n env.Registry.ClrExterns))
        @ (externsNamedByBodies
           |> List.choose (fun (alias, published) ->
               env.Registry.ClrExterns
               |> Map.tryFind alias
               |> Option.map (fun i -> { i with Alias = published })))
        |> List.distinctBy (fun i -> i.Alias)

    // The classes a body constructs, under the names they are published as.
    let classesToPublish =
        externsNamedByBodies
        |> List.choose (fun (written, published) ->
            constructedClass written
            |> Option.map (fun info ->
                let published = Name.text published
                { info with Alias = Name.ofString(published.Substring(0, published.Length - 1)) }))
        |> List.distinctBy (fun info -> info.Alias)

    let exportedExternAliases =
        exports
        |> List.filter (fun n -> Map.containsKey n env.Registry.ClrExterns)
        |> Set.ofList

    /// An exported `import/class` alias, as the type declaration it is.
    ///
    /// The alias is a *type* and nothing else — there is no binding to read a
    /// signature off — so it travels as a `(type ...)` alias pointing straight
    /// at the .NET name. Pointing it at the alias instead would export a name
    /// the importing module cannot resolve, which is the same reason
    /// `std/prelude` publishes `InputPort` as `Bjolang.Runtime.BjoInputPort`.
    ///
    /// A generic import keeps its parameters, so `(Set %a)` arrives as a type
    /// constructor of arity one rather than as a type.
    let exportedClassAliases =
        exports
        |> List.filter (fun n -> Map.containsKey n env.Registry.ClrClasses)
        |> Set.ofList

    let classTypeDecls =
        ownModuleDecls
        |> TypedAST.collectDecls (function
            | TypedAST.TImportClass(infos, _) -> infos
            | _ -> [])
        |> List.distinctBy (fun info -> info.Alias)
        // An `import/class` alias is a type, and a type crosses only when it is
        // named in an `(export ...)`. It was the one kind that used to travel
        // unasked, which is how a signature could mention a `(Map %k %v)` the
        // importer had never been offered.
        |> List.filter (fun info -> List.contains info.Alias exports)
        |> List.map (fun info ->
            let quotedArgs = info.TypeParams |> List.map (fun p -> "'" + (Name.text p).TrimStart('\''))

            if quotedArgs.IsEmpty then
                $"(type (: %s{Name.text info.Alias} %s{info.ClrName}))"
            else
                let args = String.concat " " quotedArgs
                $"(type (: (%s{Name.text info.Alias} %s{args}) (%s{info.ClrName} %s{args})))")

    /// A class that a published body constructs, as an `import/class` under
    /// its published name. The importer has a constructor to call.
    let serializeClassImport (info: TypedAST.ClrClassInfo) =
        let head =
            match info.TypeParams with
            | [] -> Name.text info.Alias
            | ps -> "(" + String.concat " " (Name.text info.Alias :: (ps |> List.map (fun p -> "'" + (Name.text p).TrimStart '\''))) + ")"

        let ctor =
            match info.CtorType with
            | Some t -> " " + Codegen.serializeHMType t
            | None -> ""

        let exceptions =
            match info.CtorExceptions with
            | [] -> ""
            | es -> " #:exceptions (" + String.concat " " es + ")"

        let defect = if info.IsDefect then " #:defect" else ""

        $"(import/class (%s{head} (: %s{info.ClrName}%s{ctor}%s{exceptions}%s{defect}%s{raisesText info.Raises})))"

    if isLibrary && not externsNamedByBodies.IsEmpty then
        Diagnostics.progress (
            sprintf
                "Publishing %d foreign import(s) named by an exported body: %s"
                externsNamedByBodies.Length
                (externsNamedByBodies |> List.map (fst >> Name.text) |> String.concat ", "))

    let declMetadata =
        if isLibrary && (not exports.IsEmpty || not typesToExport.IsEmpty || not autoExports.IsEmpty) then
            let quoted (name: Name) =
                let text = Name.text name
                if text.StartsWith("'") then text else "'" + text

            let serializeTrait (traitName: Name) (info: TypedAST.TraitInfo) =
                let assocStrs =
                    info.AssociatedTypes |> List.map (fun a -> $"(type %s{quoted a})")

                // The implementor is written applied for an inline
                // trait, which is what tells the reader it is one. The
                // names of the arguments carry no information — only how
                // many there are — so they are generated.
                let implementorStr =
                    if info.HoleArity = 0 then
                        quoted info.ImplementorVar
                    else
                        let holeArgs =
                            [ for i in 0 .. info.HoleArity - 1 -> $"'h%d{i}" ] |> String.concat " "
                        $"(%s{quoted info.ImplementorVar} %s{holeArgs})"

                // The twin of a `-?->` method is left out. It is derived from
                // the `-?->` wherever the trait is read, so publishing it would
                // be the same claim written twice — and an inline trait's twin
                // cannot be spelled at all: its own arrow is `-bjo->`, which
                // `resolveTemplate` refuses for a method someone wrote.
                let published (methods: Map<Name, 'a>) =
                    methods
                    |> Name.entriesByText
                    |> List.filter (fun (mName, _) -> not (Naming.isSuspendingCopy (Name.text mName)))

                let methodStrs =
                    match info.Kind with
                    | TypedAST.InlineTrait ->
                        published info.Templates
                        |> List.map (fun (mName, tpl) ->
                            $"(: %s{Name.text mName} %s{Codegen.serializeTplType (Name.text info.ImplementorVar) tpl})")
                    | TypedAST.InterfaceTrait ->
                        published info.Signatures
                        |> List.map (fun (mName, mType) ->
                            // A method of a CLR-constraint trait is nothing but
                            // the member it names, so the binding has to travel
                            // with the signature or the importing module has a
                            // method it cannot emit.
                            let clrMember =
                                info.ClrConstraint
                                |> Option.bind (fun clr -> Map.tryFind mName clr.Members)
                                |> Option.map (fun b -> $" #:clr-member %s{b.MemberName}")
                                |> Option.defaultValue ""

                            // A member-level `(where ...)` travels with the
                            // signature, pins and all: the importing module
                            // re-derives the constraint the way it re-derives
                            // everything else about the trait, by parsing
                            // this. Left out, the member would check
                            // unconstrained there and fail at codegen.
                            let whereStr =
                                match Map.tryFind mName info.MemberWheres with
                                | Some cs when not cs.IsEmpty ->
                                    let parts =
                                        cs
                                        |> List.map (fun c ->
                                            let pins =
                                                c.Pins
                                                |> List.map (fun (pn, t) ->
                                                    $"#:%s{Name.text pn} %s{Codegen.serializeHMType t}")
                                                |> String.concat " "

                                            $"(%s{Name.text c.TraitName} %s{Codegen.serializeHMType c.TargetType} %s{pins})")
                                        |> String.concat " "

                                    $" (where %s{parts})"
                                | _ -> ""

                            $"(: %s{Name.text mName} %s{Codegen.serializeHMType mType}%s{clrMember}%s{whereStr})")

                // Default bodies travel with the trait, so that an
                // importing module can write an implementation of it and
                // inherit them — which is the only way it ever gets
                // them. The impls compiled *here* already have theirs
                // spliced in and published as ordinary methods.
                //
                // A body that will not serialize is left out rather than
                // mangled. The consequence is only that an importer has
                // to write that method itself, and it is told so at its
                // own `impl`.
                let defaultStrs =
                    info.Defaults
                    |> Name.entriesByText
                    |> List.choose (fun (mName, decl) ->
                        match decl with
                        | Ast.DDefun(_, args, body, _, _) when Codegen.isSerializableTemplate body ->
                            let paramNames = Ast.mandatoryNames args

                            // Keyword and rest parameters are a calling
                            // convention, and the reader on the far side
                            // rebuilds a plain `defun` from this.
                            if paramNames.Length <> args.Length then
                                None
                            else
                                let paramsStr = paramNames |> List.map Name.text |> String.concat " "

                                let body = publishBody paramNames body

                                // Read back as this module's code, by
                                // `Ast.readOrigins`, whatever module the trait
                                // itself came from.
                                let home = Naming.moduleKeyOfPath inputFilePath

                                Some
                                    $"(defun (%s{Name.text mName} %s{paramsStr}) %s{Codegen.serializeExprFrom home body})"
                        | _ -> None)

                // The .NET interface the trait stands for, if it does. It has
                // to cross: an importing module writing `(where (Num %a))` is
                // where the `where` clause gets emitted, and it cannot emit one
                // without knowing which interface to name.
                let clrStrs =
                    match info.ClrConstraint with
                    | Some clr ->
                        let argsStr =
                            clr.Args |> List.map Codegen.serializeHMType |> String.concat " "

                        if clr.Args.IsEmpty then
                            [ $"(#:clr-constraint %s{clr.InterfaceName})" ]
                        else
                            [ $"(#:clr-constraint (%s{clr.InterfaceName} %s{argsStr}))" ]
                    | None -> []

                // The superclasses, at the implementor variable that
                // `implementorStr` names.
                let superStrs =
                    match info.Superclasses with
                    | [] -> []
                    | supers -> [ "(where " + (supers |> List.map constraintText |> String.concat " ") + ")" ]

                let parts = superStrs @ clrStrs @ assocStrs @ methodStrs @ defaultStrs |> String.concat " "
                $"(def/trait (%s{Name.text traitName} %s{implementorStr}) %s{parts})"

            // The `(where ...)` travels with the impl, and it is not
            // decoration: the importing module is where the dictionary
            // for `(List int)` gets built, and it cannot build one
            // without knowing that a `(->str int)` goes inside. The
            // order is the constructor's, so it is preserved as read.
            let serializeImpl
                (traitName: Name)
                (implKey: string)
                (targetType: TypedAST.HMType)
                (assocMap: Map<Name, TypedAST.HMType>)
                =
                let assocStrs =
                    assocMap
                    |> Name.entriesByText
                    |> List.map (fun (n, t) -> $"(type %s{quoted n} %s{Codegen.serializeHMType t})")
                    |> String.concat " "

                let whereStr =
                    match ChampMap.tryFind (TypedAST.RegistryKey.impl traitName implKey) env.Registry.ImplTargets with
                    | Some target when not target.Constraints.IsEmpty ->
                        let parts =
                                                    target.Constraints |> List.map constraintText |> String.concat " "

                        " (where " + parts + ")"
                    | _ -> ""

                match ChampMap.tryFind (TypedAST.RegistryKey.impl traitName implKey) env.Registry.ImplTargets with
                // Everything else about one is the via type's, and is worked
                // out again where it is read.
                | Some { Via = Some via } ->
                    $"(impl/extern (%s{Name.text traitName} %s{Codegen.serializeHMType targetType}) #:via %s{Codegen.serializeHMType via})"
                | _ -> $"(impl/extern (%s{Name.text traitName} %s{Codegen.serializeHMType targetType}) %s{assocStrs}%s{whereStr})"

            let serializeSignature (name: Name) (t: TypedAST.HMType) = signatureText env name t

            // `(import/extern (alias (: System.Math.Abs)))`, the same
            // form the source was written in — the reader on the far
            // side is the ordinary one, and an alias read back is
            // registered exactly as a hand-written import would be.
            //
            // The declared type is emitted only if there was one. Adding
            // one here would be actively wrong: it is what *narrows* an
            // import to a single overload, so inventing it would publish
            // whichever member of the set this module happened to use.
            let serializeExtern (info: TypedAST.ClrExternInfo) =
                let typeStr =
                    match info.DeclaredType, info.Outs with
                    // The binding's type has no outs, so they are put back
                    // where the method has them: after the receiver, at
                    // their C# positions.
                    | Some(TypedAST.TFun(bindingParams, result, _)), Some outs ->
                        let receiver, inParams =
                            if info.IsInstance then
                                [ List.head bindingParams ], List.tail bindingParams
                            else
                                [], bindingParams

                        let count = inParams.Length + outs.Positions.Length

                        let rec place i ins (outList: (int * TypedAST.HMType) list) =
                            if i = count then
                                []
                            else
                                match outList with
                                | (pos, t) :: rest when pos = i ->
                                    $"(out %s{Codegen.serializeHMType t})" :: place (i + 1) ins rest
                                | _ ->
                                    match ins with
                                    | t :: rest -> Codegen.serializeHMType t :: place (i + 1) rest outList
                                    | [] -> []

                        let methodParams = place 0 inParams (List.zip outs.Positions outs.Types)
                        let parts = (receiver |> List.map Codegen.serializeHMType) @ methodParams @ [ Codegen.serializeHMType result ]
                        " (-> " + String.concat " " parts + ")"
                    | Some t, _ -> " " + Codegen.serializeHMType t
                    | None, _ -> ""

                let exceptionStr =
                    if info.Exceptions.IsEmpty then ""
                    else " #:exceptions (" + String.concat " " info.Exceptions + ")"

                // Republished, not re-derived. An importing module must
                // register this alias exactly as the hand-written clause
                // did — an `#:async` import read back without its flag
                // is a call that silently stops being a yield point,
                // and the Bjolang type it then has is the mangled name
                // of a `Task`.
                let asyncStr = if info.IsAsync then " #:async" else ""
                let uncancellableStr = if info.Uncancellable then " #:uncancellable" else ""
                let cancellableStr = if info.Cancellable then " #:cancellable" else ""

                // Republished for the same reason `#:async` is, one step
                // weaker: dropping it emits the same code, but the importing
                // module's blocking lint then cannot see through this alias and
                // reports nothing where it should report a parked thread.
                let blockingStr = if info.IsBlocking then " #:blocking" else ""

                // Without it, the importer's check of undecided types does
                // not see that the member acts on its type arguments.
                let usesTypeStr = if info.UsesType then " #:uses-type" else ""

                // Without it, the importing module sees a span answer where
                // the declared type says array, and refuses the clause.
                let copyStr = if info.IsCopy then " #:copy" else ""

                // Whether the member is static or an instance one is
                // deliberately *not* written here: the reader on the far
                // side asks the same metadata and gets the same answer,
                // and a flag would be a second copy of a fact that
                // already has one.
                let accessorStr =
                    match info.Kind with
                    | TypedAST.ExternGet -> " #:get"
                    | TypedAST.ExternSet -> " #:set"
                    | TypedAST.ExternEvent true -> " #:event"
                    | TypedAST.ExternEvent false -> " #:event-remove"
                    | TypedAST.ExternMethod -> ""

                // Republished, so that the importer's sets see what the
                // member raises through this alias.
                let raisesStr = raisesText info.Raises

                $"(import/extern (%s{Name.text info.Alias} (: %s{info.ClrType}.%s{info.MemberName}%s{typeStr}%s{exceptionStr}%s{asyncStr}%s{blockingStr}%s{usesTypeStr}%s{copyStr}%s{uncancellableStr}%s{cancellableStr}%s{accessorStr}%s{raisesStr})))"

            /// The module and the name of each qualified reference this
            /// module binds (`CheckDecl` binds each module's definitions
            /// under one): an import's, and this module's own. A body that
            /// a macro expansion wrote names a binding so, and the importer
            /// declares it under the same reference only with this origin.
            let qualifiedOrigins: Map<Name, string * Name> =
                let own = Naming.moduleKeyOfPath inputFilePath

                let imported =
                    env.Registry.ImportAliases
                    |> Name.entriesByText
                    |> Seq.filter (fun (_, alias) -> alias.Kind = Ast.AliasDef)
                    |> Seq.map (fun (_, alias) ->
                        let m = if alias.OriginModule = "" then own else alias.OriginModule
                        Naming.qualifiedBindingOf m alias.OriginalName, (m, alias.OriginalName))

                let defined =
                    ownModuleDecls
                    |> Seq.choose (function
                        | TypedAST.TDefun(n, _, _, _, _, _, _, _, _)
                        | TypedAST.TDef(n, _, _, _)
                        | TypedAST.TDefMutable(n, _, _, _) -> Some(Naming.qualifiedBindingOf own n, (own, n))
                        | _ -> None)

                Seq.append imported defined |> Map.ofSeq

            /// `None` for a name with no binding to read a type off, so
            /// that a name which cannot be described is dropped rather
            /// than published as something the reader would have to
            /// interpret.
            /// Where an exported name really lives, when it is not here.
            ///
            /// Resolved through the import table, which already holds the
            /// *ultimate* origin: an alias of an alias, or a facade in front of
            /// a facade, was flattened when this module read its own imports.
            /// So a chain of any length costs the consumer one qualified
            /// reference and no forwarding method anywhere along it.
            let originOf (name: Name) : (string * Name) option =
                match Map.tryFind name env.Registry.ImportAliases with
                | Some alias ->
                    // An alias of one of this module's own definitions has no
                    // module recorded, because inference could not name one
                    // while the module was still being checked.
                    let originModule =
                        if alias.OriginModule = "" then
                            Naming.moduleKeyOfPath inputFilePath
                        else
                            alias.OriginModule

                    if originModule = Naming.moduleKeyOfPath inputFilePath && alias.OriginalName = name then
                        None
                    else
                        Some(originModule, alias.OriginalName)
                | None when Naming.isQualifiedBinding (Name.text name) -> Map.tryFind name qualifiedOrigins
                | None -> None

            let ownDefuns =
                ownModuleDecls
                |> List.choose (function
                    | TypedAST.TDefun(n, _, _, _, _, _, _, _, _) -> Some n
                    | _ -> None)
                |> Set.ofList

            // Read where `originOf` reads, so that the flag describes the
            // member the published origin names.
            let isMethod (name: Name) =
                match Map.tryFind name env.Registry.ImportAliases with
                | Some alias when alias.OriginModule <> "" && alias.OriginModule <> Naming.moduleKeyOfPath inputFilePath ->
                    alias.IsMethod
                | Some alias -> Set.contains alias.OriginalName ownDefuns
                | None -> Set.contains name ownDefuns

            /// `name` published as itself, or, for an implicit export, as the
            /// name its body writes while its binding is read under `key`.
            let rec exportedDef name : ModuleMetadata.ExportedDef<string> option =
                match List.tryFind (fun (n, _) -> n = name) autoExportKeys with
                | Some(_, key) when not (List.contains name exports) ->
                    exportedDefAs name key true
                // The suspending copy of an implicit one is as implicit.
                | _ when Set.contains name implicitTwins -> exportedDefAs name name true
                | _ -> exportedDefAs name name false

            and exportedDefAs (name: Name) (key: Name) (implicit: bool) : ModuleMetadata.ExportedDef<string> option =
                NameMap.tryFind key env.Bindings
                |> Option.map (fun b ->
                    let (TypedAST.Scheme(_, constraints, t)) = b.Scheme

                    let constraintsText =
                        if constraints.IsEmpty then
                            ""
                        else
                            let constraintStrs = constraints |> List.map constraintText

                            "(where " + String.concat " " constraintStrs + ")"

                    ({ Name = Name.text name
                       Signature = ModuleMetadata.signatureText (Name.text name) (serializeSignature key t) constraintsText
                       Origin = originOf key |> Option.map (fun (m, n) -> m, Name.text n)
                       IsMethod = isMethod key
                       // This module's own `def/mutable`. An imported one is
                       // bound immutable outside a REPL entry, and a facade
                       // republishing it says no more than it was given.
                       IsMutable = b.IsMutable
                       IsImplicit = implicit
                       // A facade passes on what it was told.
                       Deprecated = Map.tryFind key env.DeprecatedNames |> Option.defaultValue "" }
                    : ModuleMetadata.ExportedDef<string>))
                
            // A field or payload type is written as the type it resolves to,
            // as a signature is. Written as source had it, an `import/class`
            // alias is a name only this module has, and a record holding a
            // `ClrDate` would hold something else wherever it is read.
            let serializeFType (ft: Ast.FType) =
                try
                    Codegen.serializeHMType (Annotations.resolveTypeAnnotation env.Registry ft)
                with _ ->
                    Codegen.serializeFType ft

            let serializeTypeDef (td: Ast.TypeDef, isRec: bool) : string =
                let quotedArgs = td.TypeArgs |> List.map quoted
                let typeArgsStr = if td.TypeArgs.IsEmpty then "" else " " + String.concat " " quotedArgs
                let headStr = if td.TypeArgs.IsEmpty then Name.text td.Name else $"({Name.text td.Name}{typeArgsStr})"
                let head = if isRec then "type-rec" else "type"
                // An alias cannot be opaque, so only the others write it.
                let opaqueStr = if td.IsOpaque then " #:opaque" else ""
                // `#:carries` goes with the markers, so an importer's
                // `raise-err` of the type raises what it holds.
                let opaqueStr =
                    if td.Carries.IsEmpty then
                        opaqueStr
                    else
                        let types = String.concat " " td.Carries
                        $"%s{opaqueStr} #:carries (%s{types})"
                match td.Kind with
                | Ast.Alias(ft) -> $"({head} (: {headStr} {serializeFType ft}))"
                | Ast.Newtype(ft) -> $"({head} (: {headStr}{opaqueStr} (Newtype {serializeFType ft})))"
                | Ast.Union(cases) ->
                    let serializeCase c =
                        match c with
                        | Ast.SimpleCase(n, _) -> Name.text n
                        | Ast.DataCase(n, args, _) ->
                            $"(: {Name.text n} " + String.concat " " (List.map serializeFType args) + ")"
                    $"({head} (: {headStr}{opaqueStr} (Union\n  " + String.concat "\n  " (List.map serializeCase cases) + ")))"
                // A record's *fields* are the part worth publishing.
                // Without them an importer knows the name and nothing
                // else: `record-ref` on the type fails with "unknown
                // record field", and an inline template that reads one
                // cannot be re-inferred at the splice, so it falls back
                // to an interface call. Both were silent — the type name
                // still resolved, because an unrecognized one passes
                // through to C# verbatim.
                | Ast.Record(fields, isStruct) ->
                    // `#:mutable` survives for soundness rather than for
                    // diagnostics. An importer never writes a foreign field —
                    // that is refused — but it does *construct* the record, and
                    // constructing one that holds a cell is not a syntactic
                    // value. An importer that could not see the marker would
                    // generalize the construction and hand out one cell at two
                    // types.
                    let serializeField (f: Ast.RecordField) =
                        let marker = if f.Mutable then " #:mutable" else ""
                        $"(: %s{Name.text f.Name} {serializeFType f.Type}{marker})"

                    // `Struct` and `Record` are different types on the
                    // far side, so the spelling has to survive: an
                    // importer that read a value type back as a
                    // reference one would emit the wrong C#.
                    let tag = if isStruct then "Struct" else "Record"

                    $"({head} (: {headStr}{opaqueStr} ({tag}\n  "
                    + String.concat "\n  " (List.map serializeField fields)
                    + ")))"

            // The types this module re-exports: declared elsewhere, published
            // here under the key their own module gave them.
            //
            // Deliberately not joined to `typesToExport`. That list is what
            // this module *declares*, the leak check below reads it as such,
            // and a declaration published under this module's key would be the
            // second copy the whole design is against. What goes out is the
            // origin's declaration exactly as the origin wrote it, `#:opaque`
            // included, and the importer registers it as the origin's, so its
            // representation stays the origin module's code and not this one's.
            //
            // A binding of the same name wins. `re-export` was a binding's form
            // first, so a module that has both meant the binding.
            //
            // So does a method of a trait this module publishes. A keyed
            // trait's method is bound under its key, so its spelling is no
            // binding here, and it crosses with its `def/trait`
            // (`traitDecls`), not as a type.
            let reExportedTypes =
                reExports
                |> List.filter (fun n ->
                    not (NameMap.containsKey n env.Bindings)
                    && not (Set.contains n exportedTraitMethods)
                    // An extern alias crosses as its import (`externDecls`).
                    && not (Set.contains n exportedExternAliases))
                |> List.distinct
                |> List.map (fun n ->
                    let key = TypeEnv.originalTypeName env.Registry n

                    match allTypeDeclarations |> List.tryFind (fun (_, (td: Ast.TypeDef), _) -> td.Name = key) with
                    | Some(originModule, td, isRec) ->
                        ({ Name = Name.text n
                           Key = Name.text key
                           OriginModule = originModule
                           Decl = serializeTypeDef (td, isRec) }
                        : ModuleMetadata.ReExportedType<string>)
                    | None ->
                        // Reached only if the name resolved as a type and no
                        // declaration answers to its key, which means the type
                        // came from a dependency that published a spelling and
                        // withheld the declaration. Refused here rather than
                        // published, so that the failure is in the module doing
                        // the re-exporting instead of in somebody else's build.
                        failwith
                            $"Export Error: '%s{Name.text n}' is re-exported as a type, and the declaration it names did not cross into this module. A type is published as its declaration, so there has to be one here to pass on.")

            // A trait method is published by its `def/trait`, which
            // gives it the associated types a bare signature cannot
            // express. Emitting a signature for it too would shadow
            // that binding with a weaker one on the importing side.
            let defs =
                (exports @ autoExports)
                |> List.filter (fun name ->
                    not (Set.contains name exportedTraitMethods)
                    // An alias is published as its import instead. It has
                    // no binding to read a type off, so describing it here
                    // would export nothing under a name that claims
                    // otherwise.
                    && not (Set.contains name exportedExternAliases)
                    // Nor is a class alias: it names a type, and a type has no
                    // binding to describe.
                    && not (Set.contains name exportedClassAliases))
                |> List.distinct
                // The suspending copy of an exported `defbjouble`, beside the
                // written name.
                //
                // Published as an ordinary definition, under the name it is
                // emitted with, so that an importing module binds and calls it
                // through the machinery every other import already uses —
                // including the qualification that sends the call to the class
                // it really lives in. What makes the pair a pair is the
                // `DoubleDefs` list below; this is only the second binding.
                //
                // It is not in `exports`, and deliberately so: nothing writes
                // it, and a name in an export list is a name someone may write.
                |> List.collect (fun name ->
                    match Map.tryFind name env.Registry.DoubleDefs with
                    | Some twin -> [ name; twin ]
                    | None -> [ name ])
                |> List.choose exportedDef
                // The checks of the grammars that cross. A literal in an
                // importer calls one, and it is published implicitly for that,
                // as a name an inlined body calls is: also when the module
                // exports it, because an importer may rename or leave out what
                // it imports.
                |> fun published ->
                    let checks =
                        grammarsToExport
                        |> List.collect (fun (_, productions) ->
                            productions
                            |> List.choose (fun (_, p) ->
                                match p.Shape with
                                | TypedAST.GsChecked(_, check, _) -> Some check
                                | _ -> None))
                        |> List.distinct
                        |> List.filter (fun n -> not (autoExportKeys |> List.exists (fun (a, _) -> a = n)))
                        |> List.choose (fun n -> exportedDefAs n n true)

                    published @ checks

            let externDecls = externsToExport |> List.map serializeExtern

            // A grammar's rules, after its types. Written with every name as a
            // key and every type as it resolved, as a type declaration is, and
            // marked `#:rules-only`: the types travel as their own declarations.
            let serializeGrammar (grammar: Name, productions: (Name * TypedAST.GrammarProduction) list) =
                let rep (r: Ast.GRep) =
                    match r with
                    | Ast.GOne -> ""
                    | Ast.GStar -> " ..."
                    | Ast.GPlus -> " ...+"

                let rec item (i: TypedAST.GrammarItem) : string =
                    match i with
                    | TypedAST.GrType t -> Codegen.serializeHMType t
                    | TypedAST.GrSpliceOnly t -> ", " + Codegen.serializeHMType t
                    | TypedAST.GrKeyword kw -> $"(:keyword %s{Name.text kw})"
                    | TypedAST.GrList(Some kw, elements) -> $"(:keyword-list %s{Name.text kw}%s{elementsText elements})"
                    | TypedAST.GrList(None, elements) -> $"(:list%s{elementsText elements})"
                    | TypedAST.GrVec elements -> $"[%s{(elementsText elements).TrimStart()}]"
                    | TypedAST.GrOpt inner -> $"(:? %s{item inner})"
                    | TypedAST.GrOr alternatives ->
                        let alts = alternatives |> List.map (fun (case, i) -> $"(: %s{Name.text case} %s{item i})")
                        "(:or " + String.concat " " alts + ")"
                    | TypedAST.GrEach fields ->
                        let fs = fields |> List.map (fun (name, i) -> $"(: %s{Name.text name} %s{item i})")
                        "(:each " + String.concat " " fs + ")"

                and element (e: TypedAST.GrammarElement) : string =
                    match e.Label with
                    | Some label -> $"(: %s{Name.text label} %s{item e.Item}%s{rep e.Rep})"
                    | None -> item e.Item + rep e.Rep

                and elementsText (elements: TypedAST.GrammarElement list) =
                    elements |> List.map (fun e -> " " + element e) |> String.concat ""

                let body (p: TypedAST.GrammarProduction) =
                    match p.Shape with
                    | TypedAST.GsUnion alternatives -> " " + item (TypedAST.GrOr alternatives)
                    | TypedAST.GsAlias i
                    | TypedAST.GsNested i -> " " + item i
                    | TypedAST.GsSequence elements -> elementsText elements
                    | TypedAST.GsChecked(t, check, home) ->
                        $" (%s{Codegen.serializeHMType t} #:check %s{Name.text check} #:module %s{home})"

                let own = Naming.moduleKeyOfPath inputFilePath
                let typeParams = (snd productions.Head).TypeParams
                let grammarKey = Naming.typeKey own (Name.text grammar)

                let head =
                    if typeParams.IsEmpty then
                        grammarKey
                    else
                        $"""(%s{grammarKey} %s{typeParams |> List.map Name.text |> String.concat " "})"""

                let rules = productions |> List.map (fun (key, p) -> $"(%s{Name.text key}%s{body p})")
                $"(def/grammar #:rules-only %s{head}\n  " + String.concat "\n  " rules + ")"

            // The class aliases first: an extern's declared signature may
            // mention one, and a declaration is read in the order it is written.
            let typeDecls =
                classTypeDecls
                @ (classesToPublish |> List.map serializeClassImport)
                @ (typesToExport |> List.map serializeTypeDef)
                @ (grammarsToExport |> List.map serializeGrammar)

            // Dependency order, not map order. A member-level `(where ...)`
            // and a trait's superclasses name other traits, and the reader
            // resolves them when it registers the declaration — so the named trait has to be read
            // first. The map hands traits back alphabetically, which is how
            // `Addable!` would arrive ahead of the `Iterable` its `add-all!`
            // constrains over. A dependency published by another module is
            // already registered by the time these are read, so only the
            // traits in this very list order each other.
            let traitDecls =
                let dependsOn (info: TypedAST.TraitInfo) =
                    info.MemberWheres
                    |> Name.entriesByText
                    |> List.collect (fun (_, cs) -> cs |> List.map (fun c -> c.TraitName))
                    |> List.append (info.Superclasses |> List.map (fun c -> c.TraitName))
                    |> Set.ofList

                let rec order pending placed acc =
                    match pending with
                    | [] -> List.rev acc
                    | _ ->
                        let ready, blocked =
                            pending
                            |> List.partition (fun (_, info) ->
                                dependsOn info
                                |> Set.forall (fun d ->
                                    Set.contains d placed
                                    || not (pending |> List.exists (fun (n, _) -> n = d))))

                        match ready with
                        // A cycle, which two member clauses would have to form
                        // between them. Emit what is left as it came and let
                        // the reader's own diagnostic name the problem.
                        | [] -> List.rev acc @ blocked
                        | _ ->
                            order
                                blocked
                                (ready |> List.fold (fun s (n, _) -> Set.add n s) placed)
                                (List.rev ready @ acc)

                // A deprecated method is published after its trait, as a
                // `(:deprecated ...)` comes after what it names: a method is
                // published by its trait and not as a definition, so this is
                // the only place its deprecation can go.
                let deprecations (traitName: Name) (info: TypedAST.TraitInfo) =
                    traitMethodNames info
                    |> List.choose (fun m ->
                        let key = Naming.traitMethodKeyOf traitName m

                        Map.tryFind key env.DeprecatedNames
                        |> Option.map (fun instead ->
                            let quotedText = instead.Replace("\\", "\\\\").Replace("\"", "\\\"")
                            $" (:deprecated %s{Name.text key} \"%s{quotedText}\")"))
                    |> String.concat ""

                order (exportedTraits |> Name.entriesByText) Set.empty []
                |> List.map (fun (traitName, info) -> serializeTrait traitName info + deprecations traitName info)

            // Implementations follow the traits they belong to: reading
            // one back needs the trait already registered.
            //
            // Two kinds are published. One is an impl of a trait this
            // module publishes, which travels with it. The other is an
            // impl *this module wrote* for a trait it imported —
            // `(std set)` implementing `Collection` for a `Set` — which
            // has no other way to reach an importer, and without which a
            // library can define a type and a trait's meaning for it and
            // then not be able to say so. The orphan rule is what keeps
            // the second from being a hazard: only the module owning the
            // trait or the type may write one, so there is no second
            // claimant for the importer to have to choose between.
            //
            // A trait this module declares and does not export is neither.
            // An importer cannot name it, so it cannot call a method of it
            // and nothing can dispatch to the impl: publishing one writes a
            // record with no reader. It used to be published anyway, on the
            // strength of being ours, and then the leak check below would
            // fail the build over a private type named in it — an error
            // about the export list, raised for a thing that was never
            // going to be exported.
            let implEntries =
                env.Registry.Implementations
                |> ChampMap.toList
                |> List.map (fun (key: TypedAST.RegistryKey.Impl, entry) -> (key.Trait, key.Key), entry)
                |> List.sortBy (fun ((traitName, implKey), _) -> Name.text traitName, implKey)
                // Auto-generated trait implementations for dynamic types (`DynImpl`)
                // are omitted from exported metadata. They are derived directly
                // from the trait definition, and importing modules re-register
                // them automatically when reading back the trait.
                |> List.filter (fun ((traitName, implKey), _) ->
                    match ChampMap.tryFind (TypedAST.RegistryKey.impl traitName implKey) env.Registry.ImplTargets with
                    | Some target -> not (Naming.isDynType (Name.text target.Ctor))
                    | None -> true)
                |> List.filter (fun ((traitName, implKey), _) ->
                    Map.containsKey traitName exportedTraits
                    || (Set.contains (TypedAST.RegistryKey.impl traitName implKey) ownImplKeys && not (Set.contains traitName ownTraitNames)))
                // An implementation for a type this module keeps is one no
                // importer can reach: it has no value of the type to call it
                // at. Every type has a `Written` one, so this is common.
                |> List.filter (fun (_, (targetType, _)) ->
                    let withheldKeys = withheld |> List.map fst |> Set.ofList

                    let rec names (t: TypedAST.HMType) =
                        match t with
                        | TypedAST.TCon(name, args) -> Set.contains name withheldKeys || List.exists names args
                        | TypedAST.TTuple args -> List.exists names args
                        | TypedAST.TFun(args, ret, _) -> List.exists names args || names ret
                        | _ -> false

                    not (names targetType))
                // A `#:via` implementation is read back against the via type's,
                // so that one comes first: each after the one it is via.
                |> List.sortBy (fun ((traitName, implKey), _) ->
                    let rec steps (key: string) (seen: Set<string>) =
                        match ChampMap.tryFind (TypedAST.RegistryKey.impl traitName key) env.Registry.ImplTargets with
                        | Some { Via = Some via } when not (Set.contains key seen) ->
                            match Unification.implFor env.Registry traitName via with
                            | Some(target, _) -> 1 + steps target.Key (Set.add key seen)
                            | None -> 1
                        | _ -> 0

                    steps implKey Set.empty)
                |> List.map (fun ((traitName, implKey), (targetType, assocMap)) ->
                    (traitName, targetType), serializeImpl traitName implKey targetType assocMap)

            let implDecls = implEntries |> List.map snd

            // Nothing published may name a type of this module's that stayed
            // behind. Without this a private type escapes as an unresolvable
            // token in somebody else's signature — the failure lands in the
            // importing module, at a call whose author never saw the type.
            //
            // Checked over the serialized text rather than over each shape's
            // own structure, because the question *is* about the text: this is
            // everything that crosses, and a walker per shape would be a second
            // list to keep in step with the first. A key is an unambiguous
            // token, so a substring hit at both ends of a delimiter is a
            // reference and nothing else.
            //
            // Inline template bodies are deliberately not scanned. A body that
            // will not re-infer where it lands falls back to the landing pad,
            // which is always correct and is emitted for every impl method
            // anyway — so a type it cannot reach costs a call, not a program.
            // A body that would auto-export a binding whose type names a
            // withheld type is not published at all (see `publishableBody`),
            // so the names a body reaches never fail this check.
            if not withheld.IsEmpty then
                let check (what: string) (text: string) =
                    match withheldIn text with
                    | Some name ->
                        let name = Name.text name

                        failwithf
                            "Export Error: %s names the type '%s', which this module declares and does not export. A type crosses a module boundary only when it is named in an (export ...), so an importer has no way to resolve this. Write (export %s), or (export %s) with the declaration marked #:opaque to keep its representation to this module's code."
                            what
                            name
                            name
                            name
                    | None -> ()

                for d in defs do
                    check $"the exported binding '%s{d.Name}'" (ModuleMetadata.signatureTypes d.Name d.Signature)

                // An opaque type's representation may name types this module
                // keeps: only this module's code may use it, and a type name
                // in metadata is a key, which resolves to itself.
                for (td: Ast.TypeDef), _ in typesToExport do
                    if not td.IsOpaque then
                        check $"the exported type '%s{Name.text (bare td.Name)}'" (serializeTypeDef (td, false))

                for info in externsToExport do
                    check $"the exported foreign import '%s{Name.text info.Alias}'" (serializeExtern info)

                for text in traitDecls do
                    check "an exported trait" text

                // This module's own types by the names its source wrote.
                let rec ownBare (t: TypedAST.HMType) =
                    match t with
                    | TypedAST.TCon(name, args) -> TypedAST.TCon(bare name, List.map ownBare args)
                    | TypedAST.TTuple args -> TypedAST.TTuple(List.map ownBare args)
                    | TypedAST.TFun(args, ret, eff) -> TypedAST.TFun(List.map ownBare args, ownBare ret, eff)
                    | other -> other

                for (traitName, targetType), text in implEntries do
                    check $"the implementation of '%s{Name.text traitName}' for '%s{DotNetInterop.showType (ownBare targetType)}'" text

            // Other modules' types that what crosses names, with their own
            // declarations, until nothing new is named. Read off the text for
            // the reason the check above is: the text is what crosses.
            let carriedTypes =
                let own = Naming.moduleKeyOfPath inputFilePath
                let reExportedKeys = reExportedTypes |> List.map (fun t -> t.Key) |> Set.ofList

                let foreign =
                    allTypeDeclarations
                    |> List.filter (fun (m, (td: Ast.TypeDef), _) -> m <> own && not (reExportedKeys.Contains(Name.text td.Name)))
                    |> List.distinctBy (fun (_, td, _) -> td.Name)

                let tokens (texts: string list) =
                    texts
                    |> List.collect (fun t ->
                        t.Split([| ' '; '\t'; '\n'; '\r'; '('; ')'; '"' |], System.StringSplitOptions.RemoveEmptyEntries)
                        |> List.ofArray)
                    |> Set.ofList

                let rec grow (named: Set<string>) (carried: Set<string>) (acc: ModuleMetadata.ReExportedType<string> list) =
                    let found =
                        foreign
                        |> List.filter (fun (_, td, _) -> named.Contains(Name.text td.Name) && not (carried.Contains(Name.text td.Name)))

                    if found.IsEmpty then
                        List.rev acc
                    else
                        let entries =
                            found
                            |> List.map (fun (m, td, isRec) ->
                                ({ Name = ""
                                   Key = Name.text td.Name
                                   OriginModule = m
                                   Decl = serializeTypeDef (td, isRec) }
                                : ModuleMetadata.ReExportedType<string>))

                        grow
                            (tokens (entries |> List.map (fun e -> e.Decl)))
                            (entries |> List.fold (fun c e -> Set.add e.Key c) carried)
                            (List.rev entries @ acc)

                let published =
                    typeDecls
                    @ (reExportedTypes |> List.map (fun t -> t.Decl))
                    @ externDecls
                    @ traitDecls
                    @ implDecls
                    @ (defs |> List.map (fun d -> ModuleMetadata.signatureTypes d.Name d.Signature))

                grow (tokens published) Set.empty []

            typeDecls, reExportedTypes, carriedTypes, externDecls, traitDecls, implDecls, defs
        else [], [], [], [], [], [], []

    /// A template's qualification, as the text the metadata holds.
    let qualificationText (tpl: TypedAST.InlineTemplate) =
        tpl.Qualification |> Name.entriesByText |> List.map (fun (n, q) -> Name.text n, Name.text q)

    let inlineTemplates =
        if isLibrary then
            inlineTemplatesToExport
            |> List.map (fun ((traitName, methodName, implKey), tpl) ->
                // Foreign aliases the body names are rewritten to the
                // names they were published under, so that the splice
                // resolves them where they were written rather than
                // wherever it lands.
                let body = publishBody tpl.Params tpl.Body.Value

                ({ TraitName = Name.text traitName
                   MethodName = Name.text methodName
                   ImplKey = implKey
                   OriginModule = tpl.OriginModule
                   Params = List.map Name.text tpl.Params
                   Body = Codegen.serializeExprFrom tpl.OriginModule body
                   Qualification = qualificationText tpl }
                : ModuleMetadata.InlineTemplateEntry<string>))
        else []

    let constrainedBodies =
        if isLibrary then
            constrainedBodiesToExport
            |> List.map (fun (name, (tpl: TypedAST.InlineTemplate)) ->
                // A keyword parameter is bound in the body and in the
                // defaults after it, as a mandatory one is.
                let body = publishBody (tpl.Params @ tpl.Keywords) tpl.Body.Value

                let keywords =
                    List.zip tpl.Keywords tpl.Defaults.Value
                    |> List.mapi (fun i (k, d) ->
                        let bound = tpl.Params @ List.truncate i tpl.Keywords
                        Name.text k, Codegen.serializeExprFrom tpl.OriginModule (publishBody bound d))

                ({ Name = Name.text name
                   OriginModule = tpl.OriginModule
                   Params = List.map Name.text tpl.Params
                   Keywords = keywords
                   Body = Codegen.serializeExprFrom tpl.OriginModule body
                   Qualification = qualificationText tpl
                   Inline = tpl.Inline }
                : ModuleMetadata.ConstrainedBodyEntry<string>))
        else []

    if isLibrary && not constrainedBodies.IsEmpty then
        Diagnostics.progress (
            sprintf
                "Publishing %d constrained body(s) an importer may specialise: %s"
                constrainedBodies.Length
                (constrainedBodies |> List.map (fun b -> b.Name) |> String.concat ", "))

    // The macros this assembly publishes, and the class holding them.
    //
    // A separate field from the exported defs deliberately: those are
    // signatures, and a macro is not a binding an importer may call. An
    // importer needs one thing from this — that the name is a macro and
    // where the transformer lives — and reads it before it parses a
    // line of its own source.
    //
    // Every macro is published. There is no `(export ...)` for them,
    // because a macro that cannot be used from anywhere is the one thing
    // a macro cannot be: it is unusable in its own module by
    // construction. An imported macro is published only when the module
    // exports it (`ModuleMetadata.reExportedMacros`).
    let publish (names: string list) =
        if isLibrary then
            // The Bjolang module name, not the C# class. The reader
            // needs both — the class to reflect on, and the module to
            // spell `Module_Module::helper` for a template that names
            // one of this module's own bindings — and `Naming` already
            // derives the second from the first.
            let moduleName = Naming.moduleKeyOfPath inputFilePath

            names
            |> List.map (fun name ->
                ({ Name = name
                   ModuleName = moduleName
                   Transformer = name }
                : ModuleMetadata.MacroEntry))
        else []

    let macros =
        publish declaredMacros @ (if isLibrary then ModuleMetadata.reExportedMacros.Value else [])
    let reExported (entries: ModuleMetadata.MacroEntry list) = if isLibrary then entries else []
    let patternMacros = publish declaredPatternMacros @ reExported ModuleMetadata.reExportedPatternMacros.Value
    let hashMacros = publish declaredHashMacros @ reExported ModuleMetadata.reExportedHashMacros.Value
    let clauseMacros = publish declaredClauseMacros @ reExported ModuleMetadata.reExportedClauseMacros.Value
    let accMacros = publish declaredAccMacros @ reExported ModuleMetadata.reExportedAccMacros.Value

    if isLibrary && not declaredClauseMacros.IsEmpty then
        Diagnostics.progress (
            sprintf
                "Publishing %d clause macro(s): %s"
                declaredClauseMacros.Length
                (String.concat ", " declaredClauseMacros))

    if isLibrary && not declaredAccMacros.IsEmpty then
        Diagnostics.progress (
            sprintf
                "Publishing %d collector macro(s): %s"
                declaredAccMacros.Length
                (String.concat ", " declaredAccMacros))

    if isLibrary && not declaredMacros.IsEmpty then
        Diagnostics.progress (
            sprintf "Publishing %d macro(s): %s" declaredMacros.Length (String.concat ", " declaredMacros))

    if isLibrary && not declaredPatternMacros.IsEmpty then
        Diagnostics.progress (
            sprintf
                "Publishing %d pattern macro(s): %s"
                declaredPatternMacros.Length
                (String.concat ", " declaredPatternMacros))

    if isLibrary && not declaredHashMacros.IsEmpty then
        Diagnostics.progress (
            sprintf
                "Publishing %d hash macro(s): %s"
                declaredHashMacros.Length
                (declaredHashMacros |> List.map (fun n -> "#" + n) |> String.concat ", "))

    let typeDecls, reExportedTypes, carriedTypes, externDecls, traitDecls, implDecls, defs = declMetadata

    // Only the exported ones. A private helper that parks is this module's own
    // business — nothing outside can call it, so nothing outside can be told
    // about it — and the names here are read back as a claim about a *binding*
    // the importer will have.
    let exportedNames = defs |> List.map (fun d -> Name.ofString d.Name) |> Set.ofList

    let blockingDefs =
        EffectGraph.blockingDefinitions env.Registry typedAst
        |> Set.filter (fun n -> Set.contains n exportedNames)
        |> Name.sortByText
        |> List.map Name.text

    // The conditions each exported name can raise, for the importer's sets.
    let raisingDefs =
        RaiseGraph.publishedSets env.Registry RaiseGraph.checkedDecls.Value exportedNames
        |> List.map (fun (n, types) ->
            let types = String.concat "," types
            $"%s{Name.text n}|%s{types}")

    // The exported names whose call waits for another thread, for the check of
    // an importer's initialisers.
    let waitingDefs =
        EffectGraph.waitingDefinitions env.Registry typedAst
        |> Set.filter (fun n -> Set.contains n exportedNames)
        |> Name.sortByText
        |> List.map Name.text

    // The type parameters each exported generic function uses at run time,
    // for the importer's check of calls that leave them undecided.
    let runTimeTypeParams =
        let used = ClrConstraints.runTimeParams env.Registry typedAst

        let rec tyArgsOf (decls: TypedAST.TDecl list) =
            decls
            |> List.collect (function
                | TypedAST.TModule(_, inner, _) -> tyArgsOf inner
                | TypedAST.TDefun(n, tyArgs, _, _, _, _, _, _, _) -> [ n, tyArgs |> List.map (Name.text >> Naming.typeParamKey) ]
                | _ -> [])

        tyArgsOf typedAst
        |> List.choose (fun (n, keys) ->
            match Map.tryFind n used with
            | Some ks when Set.contains n exportedNames ->
                let entries =
                    keys
                    |> List.indexed
                    |> List.filter (fun (_, k) -> ks.Contains k)
                    |> List.map (fun (i, k) -> $"%d{i}=%s{k}")

                if entries.IsEmpty then None else Some(Name.text n + "|" + String.concat "," entries)
            | _ -> None)

    // The parameters that each exported function runs on another thread,
    // for the importer's lint of a call that parks.
    let elsewhereParams =
        env.Registry.ElsewhereParams
        |> Map.toList
        |> List.sortBy (fun ((origin, n), _) -> origin, Name.text n)
        |> List.choose (fun ((origin, n), positions) ->
            if origin = "" && Set.contains n exportedNames then
                Some(Name.text n + "|" + (positions |> List.map string |> String.concat ","))
            else
                None)

    // Which of the exported names have a suspending copy. The copy's own name
    // is derived by the same mangling on the far side rather than published,
    // so this is a list of written names and nothing else.
    let doubleDefs =
        env.Registry.DoubleDefs
        |> Name.entriesByText
        |> List.map fst
        |> List.filter (fun n -> Set.contains n exportedNames)
        |> List.map Name.text

    // The exception types this module marks `#:defect`, whether or not their
    // aliases are exported: an exported function can raise one.
    let defectTypes =
        ownModuleDecls
        |> TypedAST.collectDecls (function
            | TypedAST.TImportClass(infos, _) -> infos
            | _ -> [])
        |> List.filter (fun info -> info.IsDefect)
        |> List.map (fun info -> info.ClrName)
        |> List.distinct
        |> List.sort

    { Version = ModuleMetadata.currentVersion
      Deps = []
      TypeDecls = typeDecls
      ReExportedTypes = reExportedTypes
      CarriedTypes = carriedTypes
      ExternDecls = externDecls
      TraitDecls = traitDecls
      TraitOrigins =
        if traitDecls.IsEmpty then
            []
        else
            let own = Naming.moduleKeyOfPath inputFilePath

            exportedTraits
            |> Name.entriesByText
            |> List.choose (fun (traitName, _) ->
                match Map.tryFind traitName env.Registry.TraitOrigins with
                | Some origin when origin <> own -> Some(Name.text traitName, origin)
                | _ -> None)
      ImplDecls = implDecls
      Defs = defs
      InlineTemplates = inlineTemplates
      Macros = macros
      PatternMacros = patternMacros
      HashMacros = hashMacros
      ClauseMacros = clauseMacros
      AccMacros = accMacros
      MacroTraitMethods =
        if macros.IsEmpty && patternMacros.IsEmpty && hashMacros.IsEmpty && clauseMacros.IsEmpty && accMacros.IsEmpty then []
        // The key a method is bound under, and the bare name a template
        // writes.
        else
            env.TraitMethodNames
            |> Name.sortByText
            |> List.collect (fun m ->
                match TypedAST.traitMethodOf env.Registry m with
                | Some(_, bare) when bare <> m -> [ Name.text m; Name.text bare ]
                | _ -> [ Name.text m ])
      BlockingDefs = blockingDefs
      WaitingDefs = waitingDefs
      RunTimeTypeParams = runTimeTypeParams
      ElsewhereParams = elsewhereParams
      DoubleDefs = doubleDefs
      ConstrainedBodies = constrainedBodies
      // The driver's to fill in, like `Deps`: which shared frameworks were
      // resolved from is a fact about the compilation rather than about the
      // declarations this module exports.
      Frameworks = []
      UnitDecls = UnitTable.sourcesOf env.Registry.UnitTable (Naming.moduleKeyOfPath inputFilePath)
      DefectTypes = defectTypes
      RaisingDefs = raisingDefs }
