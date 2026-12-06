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

module Bjolang.Inference

open Bjolang.Lexer
open Bjolang.Ast
open Bjolang.TypedAST
open Bjolang.Unification
open Bjolang.TypeEnv
open Bjolang.Annotations
open Bjolang.Traits
open Bjolang.ForeignTyping
open Bjolang.InferExpr
open Bjolang.CheckDecl

// --- PIPELINE COORDINATION ---
/// Runs Hindley-Milner inference over a parsed program.
///
/// The result still contains high-level `TMatch` nodes: pattern matching is
/// translated straight to C# patterns by the code generator, and trait dispatch
/// is resolved afterwards by `Bjolang.Lowering`.
///
/// `Pipeline.loadModuleGraph` runs every file through `wrapInModule`, so in
/// practice `program` is a list of `DModule`s and the real work happens one
/// level down. The declarations are still handed to `checkDeclGroup` directly
/// rather than assumed to be wrapped, so a bare list type-checks the same way.
/// A module-level value has to have a type C# can write down.
///
/// It compiles to a static field of the module's class, and a static field
/// cannot be generic: there is no class for the type parameter to belong to. So
/// a value whose type is still open once the whole program has been checked has
/// nowhere to live. `(def bleh '())` is the honest example — perfectly sound,
/// `Nil` is a value and generalizing it is fine, it simply cannot be emitted.
///
/// A `defun` is exempt. A generic *method* is ordinary C#, and that is what a
/// polymorphic top-level function becomes.
///
/// Run at the very end rather than at each declaration, because a type left open
/// by its own initializer may still be pinned down by a later one — a
/// `(def/mutable pending Nil)` written to further down the module is settled by
/// the time this looks.
let private checkModuleValuesAreConcrete (registry: TraitRegistry) (decls: TDecl list) : unit =
    let check (form: string) (name: string) (t: HMType) (r: Range) =
        // Both halves of "open": a variable generalization quantified, and a
        // metavariable nothing ever resolved. Either one leaves the code
        // generator with a type it cannot name.
        let isOpen =
            not (List.isEmpty (freeTVars registry t)) || not (List.isEmpty (freeVars registry t))

        if isOpen then
            failwithf
                $"Type Error at %s{Lexer.formatPos r}: the type of '%s{name}' is still open, and a module-level %s{form} compiles to a static field — which cannot be generic, because there is no class for the type parameter to belong to. Give it a signature that pins it down, like (: %s{name} (List int)), or make it a function, whose type parameters do have somewhere to live."

    let rec go (ds: TDecl list) =
        for d in ds do
            match d with
            | TModule(_, inner, _) -> go inner
            | TDef(name, _, t, r) -> check "def" (Name.text name) t r
            | TDefMutable(name, _, t, r) -> check "def/mutable" (Name.text name) t r
            | TDefTuple(names, _, t, r) -> check "def" (names |> List.map Name.text |> String.concat ", ") t r
            // Per binder rather than over the scrutinee: each one is a field of
            // its own, and it is the one whose type is still open that the
            // reader has to pin down.
            | TDefPattern(_, _, binders, r) -> for name, t in binders do check "def" (Name.text name) t r
            | _ -> ()

    go decls

/// Reports a top-level definition that binds over a trait method.
///
/// Legal, and since a method name became an ordinary binding it is also silent:
/// the definition wins for the whole module and nothing says so. What it almost
/// always means is `impl` — somebody writing `(defun (= a b) ...)` is
/// implementing equality rather than defining a function called `=`. The case
/// that prompted this was `sign`, a `Num` method by `#:clr-member`: a program's
/// own `(defun (sign n) ...)` used to be silently dead, and its call sites
/// reported an arity error against the programmer's own line.
///
/// Top level only. A parameter or a `let` is a local decision in a scope its
/// reader can see the whole of — `lib/std/fmt.bjo` binds a `start` — and warning
/// about one would be noise. A module-level binding is visible from everywhere
/// in the file, which is what makes it worth a word.
///
/// A `impl`'s methods are not reached: they sit inside `TImpl`, and this
/// descends through `TModule` and nothing else.
let private warnAboutShadowedMethods (registry: TraitRegistry) (decls: TDecl list) : unit =
    // Only warn the user if they are shadowing a method and *exporting* it. Shadowing a method privately is fine, and warning about it would be unhelpful.
    let exported =
        let names = System.Collections.Generic.HashSet<Name>()

        let rec scan (ds: TDecl list) =
            for d in ds do
                match d with
                | TModule(_, inner, _) -> scan inner
                | TExport(ns, _) -> for n in ns do names.Add n |> ignore
                | _ -> ()

        scan decls
        names

    // Map each scoped trait method's bare name to its display trait name once
    // rather than filtering `registry.TraitMethods` for every definition.
    let scopedMethodTrait = System.Collections.Generic.Dictionary<Name, string>()

    for kv in registry.TraitMethods do
        if isScopedTraitMethod registry kv.Key then
            match traitMethodOf registry kv.Key with
            | Some(traitName, m) ->
                if not (scopedMethodTrait.ContainsKey m) then
                    scopedMethodTrait[m] <- Naming.showTraitName (Name.text traitName)
            | None -> ()

    let methodNamed (name: Name) =
        match scopedMethodTrait.TryGetValue name with
        | true, traitName -> Some traitName
        | false, _ -> None

    let check (form: string) (name: Name) (r: Range) =
        match methodNamed name with
        | Some traitName ->
            let reach =
                if exported.Contains name then
                    ", and so does one in any module that imports it"
                else
                    ". It is not exported, so no other module is affected"

            Diagnostics.warn
                $"'%s{Name.text name}' is a method of the trait '%s{traitName}', and this %s{form} binds over it at %s{Lexer.formatPos r}. A call to '%s{Name.text name}' written in this module reaches the definition rather than dispatching%s{reach}. To implement the method for a type of your own, write (impl (%s{traitName} YourType) (defun (%s{Name.text name} ...) ...))."
        | None -> ()

    let rec go (ds: TDecl list) =
        for d in ds do
            match d with
            | TModule(_, inner, _) -> go inner
            | TDefun(name, _, _, _, _, _, _, _, r) -> check "definition" name r
            | TDef(name, _, _, r) -> check "definition" name r
            | TDefMutable(name, _, _, r) -> check "mutable definition" name r
            | _ -> ()

    go decls

/// A variable is compared with its quote stripped, because the two spellings
/// are both in use: `Prelude` writes `Scheme(["a"], …, TVar "a")` and a
/// signature's `%a` arrives as `'a`.
let private bareTypeVar (v: Name) : Name = Name.ofString((Name.text v).TrimStart '\'')

let rec private typeVarsOf (t: HMType) : Set<Name> =
    match t with
    | TVar name -> Set.singleton (bareTypeVar name)
    | TFun(args, ret, _) -> Set.unionMany (typeVarsOf ret :: List.map typeVarsOf args)
    | TCon(_, args)
    | TTuple args -> args |> List.fold (fun acc a -> Set.union acc (typeVarsOf a)) Set.empty
    | TMeta m ->
        match m.Value with
        | Some inner -> typeVarsOf inner
        | None -> Set.empty
    | TAssoc(_, _, implementor) -> typeVarsOf implementor
    | TNum(carrier, _) -> typeVarsOf carrier

/// The type variables C# can infer from an argument of type `t`. A newtype is
/// its representation in C#, so a variable that only a newtype's type
/// arguments mention, and its representation does not, is not one: the tag
/// `%a` of an `(Id %a)` that is an `int`.
let rec private inferableTypeVarsOf (registry: TraitRegistry) (t: HMType) : Set<Name> =
    let recur = inferableTypeVarsOf registry

    match t with
    | TCon(name, args) when Map.containsKey name registry.Newtypes ->
        let parameters, representation = registry.Newtypes[name]

        if parameters.Length = args.Length then
            recur (substTypeVars (List.zip parameters args |> Map.ofList) representation)
        else
            typeVarsOf t
    | TVar name -> Set.singleton (bareTypeVar name)
    | TFun(args, ret, _) -> Set.unionMany (recur ret :: List.map recur args)
    | TCon(_, args)
    | TTuple args -> args |> List.fold (fun acc a -> Set.union acc (recur a)) Set.empty
    | TMeta m ->
        match m.Value with
        | Some inner -> recur inner
        | None -> Set.empty
    | TAssoc(_, _, implementor) -> recur implementor
    | TNum(carrier, _) -> recur carrier

/// Whether the binding `name` quantifies a variable that none of the
/// parameters `inferableFrom` picks out of the flat parameter list mentions.
/// Returns false for a name with no binding, and for a binding that
/// `inferableFrom` returns `None` for.
let private notInferableFrom
    (env: Env)
    (inferableFrom: Name -> HMType list -> HMType list option)
    (name: Name)
    : bool =
    match NameMap.tryFind name env.Bindings with
    | None -> false
    // Nothing quantified, so no variable for a parameter to miss: most
    // bindings, and this returns before any set is built for them.
    | Some { Scheme = Scheme([], _, _) } -> false
    | Some binding ->
        let (Scheme(_, constraints, scheme)) = binding.Scheme
        // Unit variables are no type arguments: C# infers nothing of them.
        let vars = schemeTypeVars binding.Scheme

        // A pin is in the type of a dictionary parameter, and C# infers a
        // variable from that argument as from any other: the `%k` and `%v`
        // of `(Iterable %s #:elem (Tuple %k %v))`. A .NET interface's
        // constraint has no dictionary.
        let pinned =
            constraints
            |> List.filter (fun c ->
                match Map.tryFind c.TraitName env.Registry.Traits with
                | Some info -> info.ClrConstraint.IsNone
                | None -> false)
            |> List.collect (fun c -> c.Pins |> List.map snd)

        match Unification.prune env.Registry scheme with
        | TFun(args, _, _) ->
            match inferableFrom name args with
            | None -> false
            | Some parameters ->
                let inferable =
                    parameters @ pinned
                    |> List.fold (fun acc a -> Set.union acc (inferableTypeVarsOf env.Registry a)) Set.empty

                vars |> List.exists (fun v -> not (Set.contains (bareTypeVar v) inferable))
        | _ -> false

/// Every binding whose scheme quantifies a type variable that no *parameter*
/// mentions. See `TraitRegistry.ReturnOnlyGenerics` for what reads it.
let private returnOnlyGenerics (env: Env) : NameTest =
    NameTest(notInferableFrom env (fun _ args -> Some args))

/// Every binding with a type variable that only a keyword parameter mentions,
/// among its parameters. See `TraitRegistry.KeywordOnlyGenerics` for what
/// reads it.
///
/// The flat parameter list is laid out mandatory, then keyword, then the rest
/// array.
let private keywordOnlyGenerics (env: Env) (returnOnly: NameTest) : NameTest =
    NameTest(notInferableFrom env (fun name args ->
        match NameMap.tryFind name env.FunMetas with
        | Some meta when not meta.KeywordParams.IsEmpty && not (returnOnly.Contains name) ->
            let mandatory = args |> List.truncate meta.MandatoryCount
            let rest = if meta.RestParam.IsSome && not args.IsEmpty then [ List.last args ] else []
            Some(mandatory @ rest)
        | _ -> None))

/// Every binding with a type variable that only the parameters of its
/// function-typed parameters mention, among its parameters, and no constraint
/// that costs a dictionary. See `TraitRegistry.LambdaOnlyGenerics` for what
/// reads it.
///
/// A function-typed parameter counts by its result: C# infers from a lambda's
/// return type, not from its parameters.
let private lambdaOnlyGenerics (env: Env) (returnOnly: NameTest) : NameTest =
    NameTest(notInferableFrom env (fun name args ->
        let takesDictionary =
            match NameMap.tryFind name env.Bindings with
            | Some binding ->
                let (Scheme(_, constraints, _)) = binding.Scheme

                constraints
                |> List.exists (fun c ->
                    match Map.tryFind c.TraitName env.Registry.Traits with
                    | Some info -> info.ClrConstraint.IsNone
                    | None -> true)
            | None -> true

        if takesDictionary || returnOnly.Contains name then
            None
        else
            let rec lambdaView (t: HMType) =
                match t with
                | TMeta { Value = Some inner } -> lambdaView inner
                | TFun(_, ret, _) -> lambdaView ret
                | other -> other

            Some(args |> List.map lambdaView)))

/// Checks declarations that were generated *after* `checkProgram` returned.
///
/// `Monomorphise` builds a specialised copy of a constrained function as source
/// and hands it back here to be checked, because a copy made by substituting
/// into the checked tree would have to rewrite every `HMType` on every node and
/// re-decide `TraitRef.Resolved` at every trait call. Re-checking source cannot
/// miss one, which is the same argument `expandPolymorphicDefuns` makes.
///
/// The whole-program checks `checkProgram` runs afterwards are deliberately not
/// repeated. `checkModuleValuesAreConcrete` and `warnAboutShadowedMethods` are
/// about what was written, and a generated copy would report the same thing
/// twice under a name nobody wrote; `ReturnOnlyGenerics` is already settled for
/// every name a copy could mention.
///
/// A failure raises rather than being collected, through `Diagnostics.speculate`.
/// `checkDeclGroup` collects each declaration's failure and poisons its name, so
/// that a program's errors are reported together. A generated declaration that
/// fails is not the program's error, and its caller falls back to the code the
/// copy was made from, which it can only do if it sees the failure.
let checkAddendum (initialEnv: Env) (decls: Decl list) : Env * TDecl list =
    Diagnostics.speculate (fun () ->
        let env, _, typedDecls = checkDeclGroup initialEnv Map.empty decls
        solvePending env
        env, List.map resolveOpenCaseNamesInDecl typedDecls)

/// Called with every program `checkProgram` checked and the environment it
/// left, for a tool that reads the types, such as the language server. A
/// declaration that failed to check is not among them. Called before the
/// whole-module checks after it, which can still fail the program.
let observe = Compilation.Per<(Env -> TDecl list -> unit) option>((fun () -> None))

// ---------------------------------------------------------------------------
// The modules a REPL session imports, checked once
// ---------------------------------------------------------------------------

/// Whether `checkProgram` keeps what it found for each module, for the next
/// compilation in this process to take instead of checking the module again.
///
/// On for a REPL and for `--batch`, as `Pipeline.cacheLoadedModules` is,
/// which it builds on. Every entry imports the prelude and what the session
/// imported, and checking their declarations again (each `import/extern`
/// resolved against .NET, each signature, trait and impl) was about half of
/// what an entry cost, and more the more it imports. A batch file pays the
/// same.
let cacheCheckedModules = Compilation.Per((fun () -> false), true)

/// One module as `checkProgram` checked it: its declarations, and the
/// environment, the signatures and the typed module after it.
type private CheckedModule =
    { Module: Decl
      Env: Env
      Sigs: Sigs
      Typed: TDecl list
      /// The names checking it reserved, reserved again when it is taken. See
      /// `Gensym.startRecording`.
      Reserved: Name list }

/// What the start environment has of the compilation's imports. The rest of
/// it is the prelude's, which is the same in each compilation.
/// - Each registry field that `Pipeline.runFrontend` sets in the start
///   environment must be here. A field left out is taken from the
///   compilation that checked the kept modules.
type private StartKey =
    Map<Name, Name> * Set<Name> * Set<Name> * Map<Name, string list> * Map<string * Name, (int * Name) list> * Map<string * Name, int list>

let private startKey (env: Env) : StartKey =
    env.Registry.DoubleDefs,
    env.Registry.BlockingNames,
    env.Registry.WaitingNames,
    env.Registry.RaisingNames,
    env.Registry.RunTimeTypeParams,
    env.Registry.ElsewhereParams

/// One module of a kept path, and the modules that some compilation checked
/// after it.
type private KeptNode =
    { Kept: CheckedModule
      Next: ResizeArray<KeptNode> }

/// The modules earlier compilations checked, as far as each could be kept, by
/// the start they checked them from.
/// - Each path from a root is the modules of one compilation, from the first.
///   Compilations that import different modules share the path as far as
///   their modules agree, and take each module on it.
/// - A batch of files that import different things would make one path
///   thrash: each file would throw away the modules after the first one it
///   does not import, and the next file that imports them would check them
///   again.
/// - A setting, so that a compilation in a context of its own reads the
///   table of the context it was started from. Each compile of a server
///   (`Serve`) runs in such a context and takes the modules the compiles
///   before it kept. Only `cacheCheckedModules` turns the table on, and no
///   two compilations that run at the same time do.
let private keptPaths =
    Compilation.Per<System.Collections.Generic.Dictionary<StartKey, ResizeArray<KeptNode>>>(
        (fun () -> System.Collections.Generic.Dictionary<StartKey, ResizeArray<KeptNode>>(HashIdentity.Structural)),
        true
    )

/// How many modules `keptPaths` holds. A cell, and a setting, for the same
/// reason as `keptPaths`.
let private keptCount = Compilation.Per<int ref>((fun () -> ref 0), true)

/// How many modules are kept at most. When one more would be kept, all are
/// forgotten.
/// - A `--check` batch of the 634 numbered tests keeps about 4,300, and its
///   peak memory goes from about 250 MB to about 630 MB.
let private keptLimit = 8192

/// How many modules are kept after one module at most. When one more would be
/// kept, the oldest is forgotten.
/// - A REPL keeps a module for each entry that checks clean, all after the
///   same imports, and each entry looks through them.
/// - In the numbered tests, more than 32 follow some modules.
let private keptAfterLimit = 64

/// A module checked in one environment, for `EnvDelta` to apply its change
/// in another.
type private DeltaEntry =
    { Checked: CheckedModule
      /// The change checking it made. None when the change cannot be listed.
      Delta: EnvDelta.Delta option
      /// Each trait whose registration the check tested without changing it
      /// (`traitTests`), and whether it was registered.
      TraitTests: (Name * bool) array }

/// The traits that checking `m` asks the registry for, and whose answer
/// decides what the check does: a linked trait that is registered already is
/// left as it is, and an imported implementation of a trait that is not
/// registered waits for it (`CheckDecl.checkDeclNode`). A delta does not see
/// these tests, because the first changes nothing.
let rec private traitTests (m: Decl) : Name list =
    match m with
    | DModule(_, decls, _) -> List.collect traitTests decls
    | DLinked(DTrait(key, _, _, _, _, _, _, _, _)) -> [ key ]
    | DImplExtern(traitName, _, _, _, _)
    | DImplVia(traitName, _, _, true, _) -> [ traitName ]
    | _ -> []

let private testTraits (names: Name list) (env: Env) : (Name * bool) array =
    names |> List.map (fun name -> name, Map.containsKey name env.Registry.Traits) |> Array.ofList

/// The modules earlier compilations checked, by module key, for a compilation
/// that imports one of them after modules other than those it was checked
/// after (see `checkModulesKept`). A cell and a setting, as `keptPaths` is.
let private keptDeltas =
    Compilation.Per<System.Collections.Generic.Dictionary<Name, ResizeArray<DeltaEntry>>>(
        (fun () -> System.Collections.Generic.Dictionary<Name, ResizeArray<DeltaEntry>>()),
        true
    )

/// How many modules `keptDeltas` holds. When one more would be kept, all are
/// forgotten.
let private keptDeltaCount = Compilation.Per<int ref>((fun () -> ref 0), true)

let private keptDeltaLimit = 4096

/// How many checks of one module `keptDeltas` holds at most: a module that
/// different import edges rename is a different module each time. When one
/// more would be kept, the oldest is forgotten.
let private keptDeltasPerModule = 8

/// Forgets the checked modules: for a session that loads its modules again.
let forgetCheckedModules () =
    keptPaths.Value.Clear()
    keptCount.Value.Value <- 0
    keptDeltas.Value.Clear()
    keptDeltaCount.Value.Value <- 0

/// Whether two declarations are equal, comparing by reference first at each
/// module and each declaration in it.
///
/// - Structural `=` on the prelude's module costs about 1 ms. Its `DModule`
///   is made again in each compilation, but with `Ast.keepPassOutput` on, the
///   declarations in it are the objects the kept module holds.
/// - An inline template is compared by everything but its body. Checking does
///   not read the body, and a batch makes it again for each compilation (see
///   `Pipeline.reuseParsedBodies`), so it is never the same object. A module
///   that is taken gets the current bodies: see `withCurrentBodies`.
let rec private sameDecl (a: Decl) (b: Decl) : bool =
    LanguagePrimitives.PhysicalEquality a b
    || match a, b with
       | DModule(n1, ds1, r1), DModule(n2, ds2, r2) -> n1 = n2 && r1 = r2 && sameDecls ds1 ds2
       | DInlineImpl(t1, m1, k1, o1, p1, _, q1, r1), DInlineImpl(t2, m2, k2, o2, p2, _, q2, r2) ->
           t1 = t2 && m1 = m2 && k1 = k2 && o1 = o2 && p1 = p2 && q1 = q2 && r1 = r2
       | _ -> a = b

and private sameDecls (xs: Decl list) (ys: Decl list) : bool =
    LanguagePrimitives.PhysicalEquality xs ys
    || match xs, ys with
       | x :: xs, y :: ys -> sameDecl x y && sameDecls xs ys
       | _ -> false

/// Adds to `pairs` the body of each inline template in `kept`, with the body
/// of the same template in `current`. The two are equal by `sameDecl`.
let rec private pairBodies (pairs: System.Collections.Generic.Dictionary<Lazy<Expr>, Lazy<Expr>>) (kept: Decl) (current: Decl) =
    if not (LanguagePrimitives.PhysicalEquality kept current) then
        match kept, current with
        | DModule(_, ks, _), DModule(_, cs, _) -> List.iter2 (pairBodies pairs) ks cs
        | DInlineImpl(_, _, _, _, _, k, _, _), DInlineImpl(_, _, _, _, _, c, _, _) when
            not (LanguagePrimitives.PhysicalEquality k c)
            ->
            pairs[k] <- c
        | _ -> ()

/// `env` with each inline template whose body is a key of `pairs` given the
/// body it is paired with.
///
/// - A kept environment holds the bodies of the compilation that checked the
///   module. One of those may have been parsed since, and a parse makes fresh
///   names: a compilation that spliced it would not make them, and its output
///   would differ from that of a compilation of the same file alone.
let private withCurrentBodies (pairs: System.Collections.Generic.Dictionary<Lazy<Expr>, Lazy<Expr>>) (env: Env) : Env =
    if pairs.Count = 0 then
        env
    else
        let swap (t: InlineTemplate) =
            match pairs.TryGetValue t.Body with
            | true, body -> { t with Body = body }
            | _ -> t

        { env with
            Registry =
                { env.Registry with
                    InlineMethods = env.Registry.InlineMethods |> ChampMap.map (fun _ t -> swap t) } }

/// Whether an applied change is checked against a check of the module:
/// `BJOLANG_DELTA_VERIFY=1`. A difference raises.
let private verifyDeltas =
    lazy (System.Environment.GetEnvironmentVariable "BJOLANG_DELTA_VERIFY" = "1")

/// `env` with each inline template that a change kept from checking `recorded`
/// gave it, made from the same template in `current` instead.
///
/// - The two modules are equal by `sameDecl`, and `recordedEnv` is the
///   environment checking `recorded` left.
/// - A body is a `Lazy` that reads it when forced, and fresh names are made
///   then. Forced in the compilation that checked `recorded`, it holds that
///   compilation's names, and the output of this one would depend on which
///   compilation checked it first.
/// - The body is made as checking the module makes it
///   (`ColourTwins.resolveByColour`).
let rec private withBodiesOf (recorded: Decl) (current: Decl) (recordedEnv: Env) (env: Env) : Env =
    match recorded, current with
    | DModule(_, rs, _), DModule(_, cs, _) -> List.fold2 (fun env r c -> withBodiesOf r c recordedEnv env) env rs cs
    | DInlineImpl(t, methodName, key, _, _, _, _, _), DInlineImpl _ ->
        let registryKey = RegistryKey.inlined t methodName key

        match recordedEnv.Registry.InlineMethods.TryGetValue registryKey, env.Registry.InlineMethods.TryGetValue registryKey with
        | (true, made), (true, template) when LanguagePrimitives.PhysicalEquality made.Body template.Body ->
            match mapDeclExprs (ColourTwins.resolveIn false) current with
            | DInlineImpl(_, _, _, _, _, body, _, _) -> addInlineTemplate t methodName key { template with Body = body } env
            | _ -> env
        | _ -> env
    | _ -> env

/// Applies the change of an earlier check of `m` to `env`. Returns the entry
/// and the environment, or None when no kept check of `m` has a change that
/// holds in `env`.
let private tryDelta (m: Decl) (env: Env) : (DeltaEntry * Env) option =
    match m with
    | DModule(name, _, _) ->
        match keptDeltas.Value.TryGetValue name with
        | true, entries ->
            entries
            |> Seq.tryPick (fun entry ->
                if
                    sameDecl entry.Checked.Module m
                    && entry.TraitTests |> Array.forall (fun (name, registered) -> Map.containsKey name env.Registry.Traits = registered)
                then
                    match entry.Delta with
                    | Some delta ->
                        EnvDelta.apply delta env
                        |> Option.map (fun applied -> entry, withBodiesOf entry.Checked.Module m entry.Checked.Env applied)
                    | None -> None
                else
                    None)
        | _ -> None
    | _ -> None

/// Keeps `kept`, a clean check of an import in `before`, for `tryDelta`.
let private keepDelta (before: Env) (kept: CheckedModule) =
    match kept.Module with
    | DModule(name, _, _) ->
        if keptDeltaCount.Value.Value >= keptDeltaLimit then
            keptDeltas.Value.Clear()
            keptDeltaCount.Value.Value <- 0

        let entries =
            match keptDeltas.Value.TryGetValue name with
            | true, entries -> entries
            | _ ->
                let entries = ResizeArray()
                keptDeltas.Value[name] <- entries
                entries

        if entries.Count >= keptDeltasPerModule then
            entries.RemoveAt 0

        entries.Add
            { Checked = kept
              Delta = EnvDelta.diff before kept.Env
              TraitTests = testTraits (traitTests kept.Module) before }

        keptDeltaCount.Value.Value <- keptDeltaCount.Value.Value + 1
    | _ -> ()

/// The top-level modules, checked one at a time, in order, as
/// `checkDeclGroup` checks a group of modules: none of its passes before or
/// after the fold reads a `DModule`, and the fold gives each module the
/// environment and the signatures the one before it left.
///
/// Module k is taken when the start is the same, each module before it was
/// taken, and its declarations are equal to those of a module kept after them:
/// then the environment before it is the one it was checked in, and what
/// checking it gave is a function of that and of its declarations.
///
/// After the first module that is not taken:
/// - An import is given the change an earlier check of it made, when that
///   change holds in the environment (`tryDelta`, `EnvDelta`). The change of
///   each clean check of an import is kept for this (`keepDelta`).
/// - Every other module is checked.
/// - `BJOLANG_DELTA_VERIFY=1` checks an import that is given a change as
///   well, and raises when the two differ.
///
/// A module is kept only when checking it made no type or effect variable,
/// reported nothing and queued nothing for `solvePending`. The ids of those
/// variables start from 0 in each REPL entry, so a kept one could be taken
/// for a new one; a module that reported something has to report it again;
/// and what it queued would not be asked again of a module that is taken.
///
/// For a batch, where each file must compile as it does alone:
/// - A module is kept only when checking it made no fresh name, and left the
///   literal, case and pin tables and the recorded bindings as they were.
/// - The names checking it reserved are reserved again when it is taken.
/// - A module that is taken gets the current inline template bodies (see
///   `withCurrentBodies`).
let private checkModulesKept (initialEnv: Env) (program: Decl list) : Env * TDecl list =
    let start = startKey initialEnv

    let roots =
        match keptPaths.Value.TryGetValue start with
        | true, roots -> roots
        | _ ->
            let roots = ResizeArray()
            keptPaths.Value[start] <- roots
            roots

    let pairs =
        System.Collections.Generic.Dictionary<Lazy<Expr>, Lazy<Expr>>(HashIdentity.Reference)

    /// Keeps `kept` after the modules that lead to `after`, and returns
    /// the modules after it. None when it is not kept: the modules after it
    /// are not kept either, because a compilation takes a module only after
    /// the ones before it.
    let keep (after: ResizeArray<KeptNode>) (kept: CheckedModule) =
        if keptCount.Value.Value >= keptLimit then
            forgetCheckedModules ()
            None
        else
            if after.Count >= keptAfterLimit then
                after.RemoveAt 0

            let node = { Kept = kept; Next = ResizeArray() }
            after.Add node
            keptCount.Value.Value <- keptCount.Value.Value + 1
            Some node.Next

    // `after` is the kept modules after the ones before `rest`, while those
    // are all kept.
    let rec go (after: ResizeArray<KeptNode> option) (taking: bool) (env: Env) (sigs: Sigs) (acc: TDecl list list) (rest: Decl list) =
        match rest with
        | [] -> (if taking then withCurrentBodies pairs env else env), List.concat (List.rev acc)
        | m :: rest ->
            let kept =
                match after with
                | Some after when taking -> after |> Seq.tryFind (fun n -> sameDecl n.Kept.Module m)
                | _ -> None

            match kept with
            | Some n ->
                let k = n.Kept
                Timing.note "Kept modules taken" 0.0
                pairBodies pairs k.Module m

                for name in k.Reserved do
                    Gensym.reserve name

                go (Some n.Next) true k.Env k.Sigs (k.Typed :: acc) rest
            | None ->
                let start = if taking then withCurrentBodies pairs env else env

                let check () =
                    let metas = snapshotMetaCounter ()
                    let effects = snapshotEffectCounter ()
                    let reported = Diagnostics.collectedCount ()
                    let pending = Traits.pendingCount ()
                    let literals = TypeEnv.literalStateCount ()
                    let recorded = recordedCount ()

                    let (env, newSigs, typed), names =
                        Gensym.recording (fun () -> checkDeclGroup start sigs [ m ])

                    let clean =
                        snapshotMetaCounter () = metas
                        && snapshotEffectCounter () = effects
                        && Diagnostics.collectedCount () = reported
                        && Traits.pendingCount () = pending
                        && TypeEnv.literalStateCount () = literals
                        && recordedCount () = recorded
                        && not names.MadeNames

                    { Module = m
                      Env = env
                      Sigs = newSigs
                      Typed = typed
                      Reserved = names.Reserved },
                    clean

                // Only an import: the module being compiled is not checked
                // again by another compilation.
                match (if rest.IsEmpty then None else tryDelta m start) with
                | Some(entry, applied) ->
                    Timing.note "Kept modules applied" 0.0

                    for name in entry.Checked.Reserved do
                        Gensym.reserve name

                    if verifyDeltas.Value then
                        let found, _ = check ()

                        // Forced, so that a body made in another
                        // compilation shows: its names are that one's.
                        let bodiesDiffer =
                            found.Env.Registry.InlineMethods
                            |> Seq.exists (fun (KeyValue(key, t)) ->
                                match applied.Registry.InlineMethods.TryGetValue key with
                                | true, a -> not (Unchecked.equals a.Body.Value t.Body.Value)
                                | _ -> false)

                        let differences =
                            EnvDelta.differences applied found.Env
                            @ (if Unchecked.equals found.Typed entry.Checked.Typed then [] else [ "typed module" ])
                            @ (if bodiesDiffer then [ "inline template bodies" ] else [])

                        if not differences.IsEmpty then
                            let name =
                                match m with
                                | DModule(n, _, _) -> Name.text n
                                | _ -> "?"

                            let fields = String.concat ", " differences
                            failwithf $"internal: applying the change of %s{name} differs from checking it, in %s{fields}."

                    let kept =
                        { entry.Checked with
                            Module = m
                            Env = applied
                            Sigs = sigs }

                    let after =
                        match after with
                        | Some after -> keep after kept
                        | None -> None

                    go after false applied sigs (kept.Typed :: acc) rest
                | None ->
                    Timing.note "Kept modules checked" 0.0
                    let kept, clean = check ()

                    // A change to the signatures is not kept: an import's
                    // check leaves them as they are.
                    if clean && not rest.IsEmpty && LanguagePrimitives.PhysicalEquality sigs kept.Sigs then
                        keepDelta start kept

                    let after =
                        match after with
                        | Some after when clean -> keep after kept
                        | _ -> None

                    go after false kept.Env kept.Sigs (kept.Typed :: acc) rest

    go (Some roots) true initialEnv Map.empty [] program

let checkProgram (initialEnv: Env) (program: Decl list) : Env * TDecl list =
    let finalEnv, typedDecls =
        if cacheCheckedModules.Value then
            checkModulesKept initialEnv program
        else
            let env, _, typed = checkDeclGroup initialEnv Map.empty program
            env, typed
    // Anything raised outside a declaration that generalizes still has to be
    // answered for.
    solvePending finalEnv
    // Every case a placeholder stood for is chosen by now.
    let typedDecls = List.map resolveOpenCaseNamesInDecl typedDecls
    observe.Value |> Option.iter (fun f -> f finalEnv typedDecls)
    checkModuleValuesAreConcrete finalEnv.Registry typedDecls
    warnAboutShadowedMethods finalEnv.Registry typedDecls

    // After everything, because it reads the bindings as they finally are: a
    // definition's scheme is not settled until its group has generalized.
    let returnOnly = returnOnlyGenerics finalEnv

    let finalEnv =
        { finalEnv with
            Registry =
                { finalEnv.Registry with
                    ReturnOnlyGenerics = returnOnly
                    KeywordOnlyGenerics = keywordOnlyGenerics finalEnv returnOnly
                    LambdaOnlyGenerics = lambdaOnlyGenerics finalEnv returnOnly } }

    finalEnv, typedDecls
