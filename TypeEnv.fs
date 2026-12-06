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

module Bjolang.TypeEnv

open Bjolang.Lexer
open Bjolang.Ast
open Bjolang.TypedAST
open Bjolang.Unification

/// The value a visible spelling stands for, where the spelling is only that:
/// a constructor or a trait method.
///
/// A def is deliberately left alone: it is *bound* under the name the import
/// gave it, and codegen resolves that to the origin's member through
/// `GlobalBindings` — which is what keeps a renamed import from being taken
/// over by a same-named binding elsewhere in the program. Everything else is
/// resolved away before any registry is consulted, because `Implementations`,
/// `InlineMethods`, `Unions`, `Records` and `Aliases` are all keyed on the name
/// the declaring module wrote.
let originalName (registry: TraitRegistry) (name: Name) : Name =
    match Map.tryFind name registry.ImportAliases with
    | Some alias when alias.Kind <> AliasDef && alias.Kind <> AliasMacro -> alias.OriginalName
    | _ -> name

/// The type a visible spelling stands for. Only `TypeSpellings` is read: a
/// case of an imported union may have the name of an imported type.
let originalTypeName (registry: TraitRegistry) (name: Name) : Name =
    match Map.tryFind name registry.TypeSpellings with
    | Some alias -> alias.OriginalName
    | None -> name

/// The trait a visible spelling stands for. Only `TraitSpellings` is read: a
/// case of an imported union may have a trait's name, as `Eq` in a grammar
/// does, and that does not make it the trait.
let originalTraitName (registry: TraitRegistry) (name: Name) : Name =
    match Map.tryFind name registry.TraitSpellings with
    | Some alias -> alias.OriginalName
    | None -> name
    
    /// Walk a typed expression body for the trait constraints its enclosing function
/// must carry. Returns a list of TraitConstraints (TraitName, TargetType as TVar).
/// Constraints arise from trait method calls on type variables, or from calling 
/// constrained functions with type variables.
let collectTraitConstraints (env: Env) (body: TypedExpr) : TraitConstraint list =
    let registry = env.Registry

    let step (acc: Set<Name * Name>) (expr: TypedExpr) =
        match expr.Node with
        // A numeric literal that settled at one of this function's own type
        // variables. It is emitted as `T_a.CreateChecked(1)`, which is a member
        // of `INumberBase` — so the function has to carry the constraint that
        // puts it there, and the operators around the literal need not have
        // asked for it: `(if (< x 3) 3 x)` is `IComparisonOperators` and
        // nothing else.
        | TInt _ ->
            match prune registry expr.Type with
            | TVar v -> Set.add (Name.ofString "Num", v) acc
            | _ -> acc

        // A trait call, whether or not the solver pinned it down. The node says
        // which trait it belongs to, so there is nothing to guess: looking the
        // method name up across every trait picked an arbitrary one whenever two
        // traits shared a method.
        //
        // An unresolved call needs a dictionary for the variable it dispatches
        // on. A *resolved* one usually needs nothing — but a conditional impl
        // was selected on the strength of its `(where ...)`, and that clause has
        // to be paid for by whoever instantiates this function: `(->str xs)` at
        // `(List %a)` resolves here and still owes a `(->str %a)`.
        | TTraitCall(tref, _, _) ->
            let acc =
                tref.Holes
                |> List.fold
                    (fun acc hole ->
                        leafConstraints registry tref.Trait hole
                        |> List.fold (fun acc c -> Set.add c acc) acc)
                    acc

            // A member-level `(where ...)`: the constraints the member's own
            // clause raised at this call — discharged here if the target is
            // concrete, owed by the enclosing function if it is not.
            tref.MemberConstraints
            |> List.fold
                (fun acc c ->
                    leafConstraints registry c.TraitName c.TargetType
                    |> List.fold (fun acc leaf -> Set.add leaf acc) acc)
                acc

        // Packing a value into a trait box requires constructing the same
        // dictionary evidence as calling a method on it, for the trait and for
        // each superclass the box holds too. For type variables, dictionary
        // evidence must be provided via a parameter on the enclosing function.
        | TDynPack(traitName, hole, _) ->
            let superclasses =
                match Map.tryFind traitName registry.Traits with
                | Some info -> dynSuperclasses registry info
                | None -> []

            (traitName :: superclasses)
            |> List.collect (fun t -> leafConstraints registry t hole)
            |> List.fold (fun acc c -> Set.add c acc) acc

        | TApply({ Node = TIdent(calleeName, tArgs) }, _, _) ->
            // `tArgs` is positionally aligned with the callee's scheme
            // variables, so it says what each of them was instantiated to
            // at this call site.
            match tryFindBinding calleeName env with
            | Some binding ->
                let (Scheme(_, constraints, _)) = binding.Scheme
                let schemeVars = schemeTypeVars binding.Scheme

                if constraints.IsEmpty || schemeVars.Length <> tArgs.Length then
                    acc
                else
                    let varSubst = List.zip schemeVars tArgs |> Map.ofList

                    constraints
                    |> List.fold
                        (fun acc c ->
                            let instantiated =
                                match c.TargetType with
                                | TVar v -> Map.tryFind v varSubst |> Option.defaultValue c.TargetType
                                | t -> t

                            // A concrete instantiation usually resolves to a
                            // real impl at this call site and needs nothing
                            // from our caller — unless that impl is itself
                            // conditional, in which case what it demands is
                            // asked of us in turn.
                            leafConstraints registry c.TraitName instantiated
                            |> List.fold (fun acc leaf -> Set.add leaf acc) acc)
                        acc
            | None -> acc
        | _ -> acc

    TypeVisitor.foldExpr step Set.empty body
    |> Set.toList
    |> List.sortBy (fun (traitName, varName) -> Name.text traitName, Name.text varName)
    |> List.map (fun (traitName, varName) ->
        { TraitName = traitName; TargetType = TVar varName; Pins = [] })

// --- INFERENCE ENGINE ---

/// What a numeric literal's spelling says it is, with `int` where it says
/// nothing.
///
/// The total answer, for the two places that need one whatever the literal
/// looks like: a pattern, which is emitted as a C# constant and so has to have
/// its type settled where it is written, and literal *elaboration*, which reads
/// a shape rather than a type. Every other use goes through
/// `numericLiteralType` below and leaves a bare integer open.
let inferNumericType (value: string) : HMType =
    NumericLiteral.spelledType value
    |> Option.defaultWith (fun () -> NumericLiteral.defaultType value)

/// The numeric literals whose type is still open, and where each was written.
///
/// A literal with no suffix does not say what it is, so it is inferred as a
/// metavariable and whatever it meets decides. That is the whole of numeric
/// literal polymorphism: without it the `1` in `(bitwise-and x 1)` pinned `%a`
/// to `int` before the body could say otherwise, and a generic numeric
/// function could not be written however well the constraints worked.
///
/// Nothing may *stay* open. `defaultNumericLiterals` settles the survivors at
/// `int`, or `double` for a real literal, before the enclosing declaration
/// generalizes, and is also where a
/// literal that met a type no number can have is refused.
///
/// Per compilation, and emptied by every defaulting pass — which leaves the
/// next one nothing to walk.
let internal openLiterals = Compilation.PerList<HMType * string * Range>()

/// The types that an implementation's `(where (Num %a))` asks for and that are
/// still open, such as the count of a `(counting x)`.
///
/// Such a type is settled as a literal is: at `int`, if nothing else in the
/// declaration says what it is. There is no text to check against the type it
/// ends up at, so a type that is not a number is left to the check of the
/// constraint itself, which names the constraint.
let internal openNumbers = Compilation.PerList<HMType>()

/// The open carriers of quantity literals, each with the type it settles at
/// when nothing says otherwise: its dimensions' `#:carrier`, or `double`.
/// Each carrier is in `openLiterals` too.
let internal quantityDefaults = Compilation.PerList<HMType * HMType>()

/// What to say when an open literal with a fraction settles at a whole-number
/// type, for the literals the compiler wrote: the factor of a `number-in`.
let internal fractionNotes = Compilation.PerDictionary<Range * string, unit -> string>()

/// A module-level function without a type signature, as `unsignedFunctions`
/// holds it.
type UnsignedFunction =
    { /// The scheme that `CheckDecl.checkDefun` bound the name to.
      Scheme: Scheme
      /// The inferred signature, as source writes it.
      Signature: string
      /// Each parameter in the order of the function's type (positional,
      /// keyword, rest): its name as a message shows it, and where its type
      /// was decided.
      Parameters: (string * Decision) list }

/// The module-level functions without a type signature, by name. A mismatch
/// at a call to one names the inferred signature, and where the parameter's
/// type was decided, since the types the call is checked against come from
/// the body.
///
/// - A name is the function only where its binding is that scheme. A local
///   of the same name is not.
let unsignedFunctions = Compilation.PerDictionary<Name, UnsignedFunction>()

/// The lines to add when an open literal meets a type no number can have, by
/// the literal's range, from the type it met. Set for a literal that is an
/// argument to a function in `unsignedFunctions`, or an element of a literal
/// that is one. Made only when the error is raised.
let internal literalNotes = Compilation.PerDictionary<Range, HMType -> string>()

/// A use of a case name that cases of several unions in scope have, where the
/// type does not yet say which union it is.
///
/// The use is typed as `Type`, and its node names `Placeholder` instead of a
/// case. `Traits.settleOpenCases` chooses the candidate of the union `Type`
/// turns out to have, unifies `Type` with that case's constructor type, and
/// records the choice in `settledCases`; `resolveOpenCaseNames` then puts the
/// case's key where the placeholder is.
type OpenCase =
    { Placeholder: Name
      Written: Name
      /// The keys of the cases the name may mean.
      Candidates: Name list
      /// For an expression, the type of the reference; for a pattern, the
      /// constructor type its payloads and the scrutinee make.
      Type: HMType
      Range: Range
      /// The module whose code the use is, for an `#:opaque` union's check.
      CodeModule: string
      InPattern: bool }

let internal openCases = Compilation.PerList<OpenCase>()

/// Placeholder -> the key of the case chosen for it and the type arguments its
/// constructor was instantiated at. Never cleared: a body spliced after
/// checking is settled and rewritten through it too, and every placeholder of
/// the process is a new name (`openCaseCounter`).
let internal settledCases = Compilation.PerDictionary<Name, Name * HMType list>()

/// (where a case name was written, the name) -> the key of the case chosen
/// for it, however it was chosen. A body published for an importer to splice
/// names each of these by its key (`AlphaRename.keyChosenCases`), since the
/// importer's spellings need not choose the same case.
let internal chosenCases = Compilation.PerDictionary<Range * Name, Name>()

let internal chooseCase (r: Range) (written: Name) (key: Name) : unit = chosenCases[(r, written)] <- key

let private openCasePrefix = "#case:"
let private openCaseCounter = Compilation.Per((fun () -> 0))

let isOpenCaseName (name: Name) = (Name.text name).StartsWith openCasePrefix

/// Whether `name` is bound in scope to something other than its module-level
/// binding: a local, or nothing where module level has a binding.
///
/// Compared by reference. A local of the module-level binding's type is a
/// `Binding` equal to it by value, and it is still a local.
let internal shadowsModuleLevel (env: Env) (name: Name) : bool =
    if env.LocalBindings.IsEmpty && obj.ReferenceEquals(env.Bindings, env.Resolved) then
        false
    elif obj.ReferenceEquals(env.Bindings, env.Resolved) then
        match Map.tryFind name env.LocalBindings with
        | None -> false
        | Some(Some here) ->
            match NameMap.tryFind name env.Resolved with
            | Some atModule -> not (obj.ReferenceEquals(here, atModule))
            | None -> true
        | Some None -> NameMap.containsKey name env.Resolved
    else
        match tryFindBinding name env, NameMap.tryFind name env.Resolved with
        | Some here, Some atModule -> not (obj.ReferenceEquals(here, atModule))
        | here, atModule -> here.IsSome <> atModule.IsSome

/// The keys of the union cases a name written at module level may mean, when
/// there are two or more; otherwise empty. A binding of the name in scope is
/// not a spelling of anything, and wins.
let internal caseCandidates (env: Env) (name: Name) : Name list =
    if shadowsModuleLevel env name then
        []
    else
        match Map.tryFind name env.Registry.CaseSpellings with
        | Some keys ->
            match keys |> List.filter (fun k -> containsBinding k env) with
            | _ :: _ :: _ as several -> several
            | _ -> []
        | None -> []

/// The union a type is, or returns: a case is used as a value of its union or
/// as the function that makes one.
let internal unionHeadOf (registry: TraitRegistry) (t: HMType) : Name option =
    let union (t: HMType) =
        match prune registry t with
        | TCon(name, _) when Map.containsKey name registry.Unions -> Some name
        | _ -> None

    match prune registry t with
    | TFun(_, ret, _) -> union ret
    | other -> union other

/// The candidate that is a case of the union `unionKey`.
let internal candidateOf (candidates: Name list) (unionKey: Name) : Name option =
    candidates |> List.tryFind (fun k -> Naming.unionOfCaseKey (Name.text k) = Some(Name.text unionKey))

/// The candidates that take `arity` payloads, or all of them when none does,
/// so that the refusal names them all.
let internal candidatesTaking (env: Env) (arity: int) (candidates: Name list) : Name list =
    let takes (key: Name) =
        match Naming.unionOfCaseKey (Name.text key) |> Option.bind (fun u -> Map.tryFind (Name.ofString u) env.Registry.Unions) with
        | Some(_, cases) -> cases |> List.exists (fun (c, payload) -> c = key && payload.Length = arity)
        | None -> false

    match candidates |> List.filter takes with
    | [] -> candidates
    | some -> some

/// Records a use of `written` that one of `candidates` will be chosen for once
/// `t` says which union it is, and answers the name its node carries until then.
let internal openCase
    (env: Env)
    (written: Name)
    (candidates: Name list)
    (t: HMType)
    (r: Range)
    (inPattern: bool)
    : Name =
    openCaseCounter.Value <- openCaseCounter.Value + 1
    let placeholder = Name.ofString $"%s{openCasePrefix}%d{openCaseCounter.Value}:%s{Name.text written}"

    openCases.Add
        { Placeholder = placeholder
          Written = written
          Candidates = candidates
          Type = t
          Range = r
          CodeModule = codeModule env r
          InPattern = inPattern }

    placeholder

/// Puts the chosen case's key where each settled placeholder is, in
/// references and in patterns.
let rec private resolveOpenCasePattern (p: TypedPattern) : TypedPattern =
    let p = TypeVisitor.mapPatternChildrenWith id resolveOpenCasePattern p

    match p.Node with
    | TPConstruct(name, args) when isOpenCaseName name -> { p with Node = TPConstruct(fst settledCases[name], args) }
    | _ -> p

let private resolveOpenCaseNode (e: TypedExpr) : TypedExpr =
    match e.Node with
    | TIdent(name, _) when isOpenCaseName name ->
        let key, tArgs = settledCases[name]
        { e with Node = TIdent(key, tArgs) }
    | TMatch(target, clauses) ->
        { e with Node = TMatch(target, clauses |> List.map (fun c -> { c with Pattern = resolveOpenCasePattern c.Pattern })) }
    | TDefMatch(binder, scrutinee, sequel, arms) ->
        { e with
            Node =
                TDefMatch(
                    resolveOpenCasePattern binder,
                    scrutinee,
                    sequel,
                    arms |> List.map (fun a -> { a with Pattern = resolveOpenCasePattern a.Pattern })
                ) }
    | _ -> e

let resolveOpenCaseNames (e: TypedExpr) : TypedExpr =
    if settledCases.Count = 0 then e else TypeVisitor.mapExpr resolveOpenCaseNode e

let rec resolveOpenCaseNamesInDecl (d: TDecl) : TDecl =
    if settledCases.Count = 0 then
        d
    else
        match d with
        | TDefPattern(pattern, value, binders, r) ->
            TDefPattern(resolveOpenCasePattern pattern, resolveOpenCaseNames value, binders, r)
        | TModule(name, decls, r) -> TModule(name, List.map resolveOpenCaseNamesInDecl decls, r)
        | _ -> TypeVisitor.mapDecl resolveOpenCaseNames d

/// Drops whatever is still open. For the compilation that *failed*: see
/// `clearWanteds`, which this is the other half of.
/// Is the module being compiled a REPL entry?
///
/// Each entry at the prompt is a module of its own, and a later entry sees an
/// earlier entry's bindings by importing it. In a file, a binding imported from
/// another module cannot be assigned, `def/mutable` or not: only the module that
/// defines it writes it. At the prompt the entries are one session, so an
/// entry may `set!` a `def/mutable` an earlier entry made. Set by
/// `Session.replEntry`, and false for a dependency built on the way.
let compilingReplEntry = Compilation.Per((fun () -> false))

/// Drops whatever is still open. For the compilation that *failed*: see
/// `clearWanteds`, which this is the other half of.
let clearNumericLiterals () : unit =
    openLiterals.Clear()
    openNumbers.Clear()
    quantityDefaults.Clear()
    fractionNotes.Clear()
    literalNotes.Clear()
    openCases.Clear()

/// The size of the literal and case tables, and of `unsignedFunctions`. A
/// module whose check changes it left something in them: see
/// `Inference.checkModulesKept`.
let literalStateCount () : int =
    openLiterals.Count
    + openNumbers.Count
    + quantityDefaults.Count
    + fractionNotes.Count
    + literalNotes.Count
    + openCases.Count
    + settledCases.Count
    + chosenCases.Count
    + unsignedFunctions.Count

/// Refuses a literal the type it has ended up at cannot hold.
let internal checkLiteralFits (t: HMType) (text: string) (r: Range) : HMType =
    if NumericLiteral.isReal text && not (NumericLiteral.holdsFraction t) then
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{text}' has a fraction, and the type '%s{DotNetInterop.showType t}' has none. A number with a decimal point or an exponent can be a double, a float or a decimal."

    if not (NumericLiteral.fits t text) then
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{text}' does not fit in a '%s{DotNetInterop.showType t}'."

    t

/// The type of a numeric literal as an expression.
///
/// A suffix fixes it outright. A bare integer becomes a fresh metavariable —
/// see `openLiterals`.
let internal numericLiteralType (value: string) (r: Range) : HMType =
    match NumericLiteral.spelledType value with
    | Some t -> checkLiteralFits t value r
    | None ->
        let m = freshMeta ()
        openLiterals.Add(m, value, r)
        m

/// Follows a metavariable's bindings without a registry.
///
/// `prune` wants one, and the callers below have none to hand. The answer is
/// the same: nothing here resolves an associated type.
let rec private followMeta (t: HMType) : HMType =
    match t with
    | TMeta { Value = Some inner } -> followMeta inner
    | _ -> t

/// What an open literal's type comes down to: its carrier, when arithmetic has
/// given it a unit.
let private literalCarrier (t: HMType) : HMType =
    match followMeta t with
    | TNum(carrier, _) -> followMeta carrier
    | other -> other

/// The metavariables a type is still waiting on.
///
/// Deliberately registry-free: this is consulted from `generalize`, which has no
/// business being handed a queue, let alone an environment.
let rec internal metaIdsOf (t: HMType) : int list =
    t
    |> foldType (function
        | TMeta m ->
            match m.Value with
            | Some inner -> metaIdsOf inner
            | None -> [ m.Id ]
        | _ -> [])

/// The type an open literal's metavariable settles at when nothing says what
/// it is: `double` if a real literal shares it, as in `(+ 1 2.5)`, and `int`
/// otherwise.
let internal literalDefault (metaId: int) : HMType =
    let quantity =
        quantityDefaults
        |> Seq.tryPick (fun (carrier, settled) ->
            match followMeta carrier with
            | TMeta c when c.Id = metaId -> Some settled
            | _ -> None)

    match quantity with
    | Some settled -> settled
    | None ->

    let real =
        openLiterals
        |> Seq.exists (fun (lit, text, _) ->
            NumericLiteral.isReal text
            && (match literalCarrier lit with
                | TMeta l -> l.Id = metaId
                | _ -> false))

    if real then TypeConstants.doubleType else TypeConstants.intType

/// Settles the numeric literals among `types` at `int`, or at `double` for a
/// real one, now.
///
/// For the .NET boundary, which needs a concrete type where the rest of
/// inference can wait. Reflection picks an overload by argument type and scores
/// one that is still open worst against every candidate, so leaving a literal
/// open turned `(round 5)` from `Round(double)` into an ambiguity with
/// `Round(decimal)`. An integer literal handed to .NET is an `int`, and a real
/// one a `double`, as they always were; C#'s own widening is what takes them
/// the rest of the way.
let internal settleLiterals (types: HMType list) : unit =
    // .NET takes plain numbers: a unit nothing has said yet is 1.
    let rec settleUnits (t: HMType) =
        match followMeta t with
        | TNum(carrier, unit) ->
            for (cell, _) in Units.metas (Units.prune unit) do
                cell.UValue <- Some Units.one

            settleUnits carrier
        | TCon(_, args)
        | TTuple args -> List.iter settleUnits args
        | _ -> ()

    List.iter settleUnits types
    let waiting = types |> List.collect metaIdsOf |> Set.ofList

    if not (Set.isEmpty waiting) then
        for (t, _, _) in openLiterals do
            match literalCarrier t with
            | TMeta m when Set.contains m.Id waiting ->
                let settled = literalDefault m.Id
                m.Value <- Some settled
                recordBinding m settled inferenceSite.Value
            | _ -> ()

/// Whether `t` is a numeric literal whose type is still open.
///
/// `(.x 5)` asks this before it chooses between a record field and a .NET
/// member. A literal is never a record, so it stays a .NET receiver and is
/// settled at `int` there, as it was before records could be read with `.x`.
let internal isOpenLiteral (t: HMType) : bool =
    match literalCarrier t with
    | TMeta m ->
        openLiterals
        |> Seq.exists (fun (lit, _, _) ->
            match literalCarrier lit with
            | TMeta l -> l.Id = m.Id
            | _ -> false)
    | _ -> false

/// Whether `t` is an open numeric literal that a real literal, such as `2.5`,
/// shares, so that it can take only a type that has fractions.
let internal isOpenRealLiteral (t: HMType) : bool =
    match literalCarrier t with
    | TMeta m -> isOpenLiteral t && literalDefault m.Id = TypeConstants.doubleType
    | _ -> false

/// Gives each open number literal among `argTypes` the type of its parameter in
/// a declared .NET signature, where that parameter is a number.
///
/// Done before the overload is chosen: `(lmax 3 4)` against
/// `(-> long long long)` is then `Max(long, long)`. Settled at `int` for the
/// choice instead, the literals pick `Max(int, int)`, which the declared
/// signature refuses. A literal at any other parameter, such as an `object`
/// one, is settled by `settleLiterals` and passed as that number.
let internal pinLiteralsToParameters (registry: TraitRegistry) (parameters: HMType list) (argTypes: HMType list) : unit =
    if parameters.Length = argTypes.Length then
        List.iter2
            (fun argType paramType ->
                if isOpenLiteral argType && NumericLiteral.isNumeric (prune registry paramType) then
                    unify registry argType paramType)
            argTypes
            parameters

/// The environment slot a `seq` records its element type in, so that the
/// `yield`s in its body have something to unify against.
///
/// A `yield` belongs to the nearest enclosing `seq`, which is precisely ordinary
/// lexical scoping — so it is expressed as an ordinary binding rather than as a
/// side channel, and a nested `seq` shadows the outer one for free. The name
/// contains a space, which no token can, so nothing in source can collide with
/// it or read it.
let private seqElementSlot : Name = Name.ofString " seq-element"

let internal withSeqElement (elemType: HMType) (env: Env) : Env =
    { env with
        LocalBindings =
            Map.add
                seqElementSlot
                (Some { Scheme = Scheme([], [], elemType); IsMutable = false })
                env.LocalBindings }

/// The scheme a method of an interface trait is bound under.
///
/// - `sigType` is the method's signature as the trait declares it.
/// - Each associated type becomes its projection out of the implementor.
/// - The implementor variable is quantified first, then each other variable
///   of the signature (a method's own generics).
let traitMethodScheme
    (registry: TraitRegistry)
    (traitName: Name)
    (implementorVar: Name)
    (assocTypes: Name list)
    (sigType: HMType)
    : Scheme =
    let assocSubst =
        assocTypes
        |> List.map (fun a -> Name.ofString("'" + Name.text a), TAssoc(traitName, a, TVar(Name.ofString("'" + Name.text implementorVar))))
        |> Map.ofList

    let methodType = substTypeVars assocSubst sigType
    let methodVars = freeTVars registry methodType |> List.distinct
    let implVar = Name.ofString("'" + Name.text implementorVar)
    Scheme(implVar :: (methodVars |> List.filter ((<>) implVar)), [], methodType)

/// `env` with each trait method that `body` names bound and dispatched on,
/// for a body that was written in another module and is checked here.
///
/// - A name is taken when it is free in `body`, it is not in `qualification`
///   (a function of a module), and the registry knows it as a trait method.
/// - Such a method can be one of a trait this module does not import: the
///   registry has the traits of linked modules, and the module that wrote
///   `body` imported the trait.
/// - A method this module dispatches on already is left as it is.
/// - A binding of this module with the method's name does not apply in
///   `body`, so the method is put back over it.
/// - Returns the environment, and a function that restores in an
///   environment the names that this function changed.
let reachTraitMethods
    (qualification: Map<Name, Name>)
    (parameters: Name list)
    (body: Expr)
    (env: Env)
    : Env * (Env -> Env) =
    // Filtered as each reference is found: most of what a body reads is not a
    // trait method, and the full set of its names is not needed.
    let mutable found = Set.empty

    Ast.freeNamesWith
        (fun n _ _ ->
            if
                Map.containsKey n env.Registry.TraitMethods
                && not (Map.containsKey n qualification)
                && not (Set.contains n env.TraitMethodNames)
            then
                found <- Set.add n found)
        false
        (Set.ofList parameters)
        body

    let names = List.ofSeq found

    if names.IsEmpty then
        env, id
    else

    let bindingOf (n: Name) =
        match traitMethodOf env.Registry n with
        | Some(traitName, methodName) ->
            match Map.tryFind traitName env.Registry.Traits with
            | Some info when info.Kind = InterfaceTrait ->
                Map.tryFind methodName info.Signatures
                |> Option.map (fun sigType ->
                    { Scheme = traitMethodScheme env.Registry traitName info.ImplementorVar info.AssociatedTypes sigType
                      IsMutable = false })
            | _ -> None
        | None -> None

    let reached =
        names
        |> List.fold
            (fun (acc: Env) n ->
                let acc =
                    match bindingOf n with
                    | Some binding -> addLocalBinding n binding acc
                    | None -> removeLocalBinding n acc

                { acc with TraitMethodNames = Set.add n acc.TraitMethodNames })
            env

    let restore (later: Env) =
        names
        |> List.fold
            (fun (acc: Env) n ->
                { acc with
                    LocalBindings =
                        match Map.tryFind n env.LocalBindings with
                        | Some bOpt -> Map.add n bOpt acc.LocalBindings
                        | None -> Map.remove n acc.LocalBindings
                    FunMetas =
                        match NameMap.tryFind n env.FunMetas with
                        | Some m -> NameMap.add n m acc.FunMetas
                        | None -> NameMap.remove n acc.FunMetas
                    TraitMethodNames = Set.remove n acc.TraitMethodNames
                    DeprecatedNames =
                        match Map.tryFind n env.DeprecatedNames with
                        | Some d -> Map.add n d acc.DeprecatedNames
                        | None -> acc.DeprecatedNames
                    Escapes =
                        match Map.tryFind n env.Escapes with
                        | Some e -> Map.add n e acc.Escapes
                        | None -> acc.Escapes })
            later

    reached, restore

/// Leaves the enclosing `seq`, if any. A lambda body is compiled as a function
/// of its own and cannot be resumed, so it cannot yield into the sequence it
/// happens to be written inside.
/// Module level's binding for `name`, put back over whatever is in scope.
///
/// What an `EResolved` needs: the compiler wrote that name, so it has to mean
/// what it meant where it was written. Only the one name is restored, and only
/// for the expression it heads — everything around it keeps the scope it has,
/// which is why this is not simply `{ env with Bindings = env.Resolved }`: the
/// arguments of a synthesised call are ordinary user code.
///
/// A name absent from `Resolved` was not a module-level *binding* at all. That
/// is the usual case for a union constructor such as `folding`, which reaches
/// its meaning through the registry, where nothing in scope can interfere.
let internal unshadow (name: Name) (env: Env) : Env =
    let env =
        if shadowsModuleLevel env name then
            { env with Unshadowed = Set.add name env.Unshadowed }
        else
            env

    // Dispatch comes back with the binding. A trait method that something has
    // bound over is no longer dispatched on, which is the point of the rule —
    // but the compiler wrote *this* mention, and it meant the method.
    let env =
        if isScopedTraitMethod env.Registry name then
            { env with TraitMethodNames = Set.add name env.TraitMethodNames }
        else
            env

    // The shape comes back with the binding. `addBinding` dropped it when the
    // local went in, and a `#:rest` call without it is a call with the wrong
    // number of arguments.
    let env =
        match NameMap.tryFind name env.ResolvedFunMetas with
        | Some meta when NameMap.tryFind name env.FunMetas <> Some meta ->
            { env with FunMetas = NameMap.add name meta env.FunMetas }
        | _ -> env

    match NameMap.tryFind name env.Resolved with
    | Some binding when shadowsModuleLevel env name ->
        { env with LocalBindings = Map.add name (Some binding) env.LocalBindings }

    // Nothing at module level had this name, and yet something in scope does.
    // The name is a *spelling* then — a union case's, filed against the key that
    // holds the binding — so taking the local out of the way is what restores
    // the module-level meaning: `resolveAliasedHead` compares what is bound
    // against module level, and with the local gone the two agree again.
    | _ when
        shadowsModuleLevel env name
        && originalName env.Registry name <> name
        ->
        match NameMap.tryFind name env.Resolved with
        | Some binding -> { env with LocalBindings = Map.add name (Some binding) env.LocalBindings }
        | None -> removeLocalBinding name env

    | _ -> env

/// The spelling a resolved name is emitted under when a local has its bare one.
///
/// `unshadow` gives inference the module-level binding back, but the typed
/// node still carries the bare name, and C# resolves a bare name lexically:
/// emitted beside the local it would bind to it. The class-qualified spelling
/// is what `Codegen` emits past a local — the same one an inlined body uses
/// for its free names — so a shadowed resolved name is rewritten to it.
///
/// Imports only. A trait method dispatches rather than naming a class; a
/// builtin has no class to name; and which of the rest this module defines
/// itself is not known here, since `Prelude` is compiled after this file. So a
/// module that defines its own `str`, shadows it locally and interpolates
/// there still emits the bare name — which is what every case did before.
let private resolvedSpelling (name: Name) (env: Env) : Name option =
    let shadowed =
        shadowsModuleLevel env name
        || Set.contains name env.Unshadowed

    if not shadowed || isScopedTraitMethod env.Registry name then
        None
    else
        match Map.tryFind name env.Registry.ImportAliases with
        | Some origin when origin.OriginModule <> "" ->
            Some(Name.ofString(Naming.qualifiedBinding origin.OriginModule (Name.text origin.OriginalName)))
        | _ -> None

/// Rewrites the head of a typed resolved reference to its qualified spelling,
/// where `resolvedSpelling` says there is one. `env` is the scope *before*
/// `unshadow`, which is where the local is.
let internal requalifyResolved (name: Name) (env: Env) (te: TypedExpr) : TypedExpr =
    match resolvedSpelling name env with
    | None -> te
    | Some q ->
        match te.Node with
        | TIdent(n, tArgs) when n = name -> { te with Node = TIdent(q, tArgs) }
        | TApply({ Node = TIdent(n, tArgs) } as callee, args, kws) when n = name ->
            { te with Node = TApply({ callee with Node = TIdent(q, tArgs) }, args, kws) }
        | _ -> te

let internal withoutSeqElement (env: Env) : Env =
    removeLocalBinding seqElementSlot env

let internal currentSeqElement (env: Env) (formName: string) (r: Range) : HMType =
    match tryFindBinding seqElementSlot env with
    | Some binding ->
        let (Scheme(_, _, t)) = binding.Scheme
        t
    | None ->
        failwithf
            $"Type Error: '%s{formName}' only means something inside a (seq ...) body, and there is none here, at %s{Lexer.formatPos r}"

/// Instantiates a record type with fresh type variables.
///
/// The record type and its field types have to be instantiated under the *same*
/// substitution, or a field's type variable would be unrelated to the one in the
/// record type it came from. Returns the instantiated record type, the declared
/// fields as written, and the field types under that substitution.
let internal instantiateRecord
    (registry: TraitRegistry)
    (recordTypeName: Name)
    : HMType * (Name * HMType) list * Map<Name, HMType> =

    let tArgs, expectedFields = Map.find recordTypeName registry.Records

    // The names are used exactly as they were registered, leading quote and
    // all. Trimming it here bound the scheme over `a` while the field types
    // resolved to `'a`, so the substitution matched nothing and a generic
    // record's fields came back still holding the declaration's own variables.
    let recordScheme = Scheme(tArgs, [], TCon(recordTypeName, tArgs |> List.map TVar))

    let instantiatedRecordType, freshVars, _ = instantiate registry recordScheme
    let fieldSubst = List.zip tArgs freshVars |> Map.ofList

    let expectedFieldsInstantiated =
        expectedFields |> List.map (fun (n, t) -> n, substTypeVars fieldSubst t) |> Map.ofList

    instantiatedRecordType, expectedFields, expectedFieldsInstantiated

/// What a refusal of an unknown constructor in a pattern adds: the spelling an
/// import gives it, or the `only` or `except` that left it out.
let private patternNote (env: Env) (r: Range) (name: Name) : string =
    match hiddenSpellingNote env.Registry.ImportAliases name with
    | "" -> Diagnostics.withheldNote r.Module (Name.text name)
    | spelled -> spelled

/// Checks a pattern against the type of the value it will meet, answering the
/// typed pattern and what it binds.
///
/// `inferStep` is the inferencer, passed in rather than called: a `(:view step
/// p)` holds an ordinary expression, and this is compiled well before `infer`
/// is. It is `inferChecked` at the one call site there is, so that a step
/// written as a lambda has its parameter at the scrutinee's type before its
/// body is inferred.
let rec checkPattern
    (inferStep: HMType -> Env -> Expr -> HMType * TypedExpr)
    (env: Env)
    (expectedType: HMType)
    (pat: Pattern)
    : TypedPattern * Map<Name, HMType> =
    // A mismatch is reported at the innermost pattern that it is found in.
    Diagnostics.locatedAt (patternRange pat) (fun () -> checkPatternNode inferStep env expectedType pat)

and private checkPatternNode
    (inferStep: HMType -> Env -> Expr -> HMType * TypedExpr)
    (env: Env)
    (expectedType: HMType)
    (pat: Pattern)
    : TypedPattern * Map<Name, HMType> =
    let checkPattern env expectedType pat = checkPattern inferStep env expectedType pat

    match pat with
    // Not the field of a record, which the record case below reads: so it is
    // the other reading. See `Parser.parseConstructorPatternArg`.
    | PFieldOr(_, _, Ok other, _) -> checkPattern env expectedType other
    | PFieldOr(_, _, Error message, _) -> failwith message
    // Each bound is checked as the literal pattern it is, against the matched
    // value's type, so a bound takes the type of the value and must fit it.
    | PCompare(bounds, r) ->
        let typedBounds =
            bounds |> List.map (fun (op, bound) -> op, fst (checkPattern env expectedType bound))

        { Type = expectedType
          Range = r
          Node = TPCompare typedBounds },
        Map.empty
    | PWildcard r ->
        { Type = expectedType
          Range = r
          Node = TPWildcard },
        Map.empty
    | PIdent(name, r) ->
        // A bare name that does not begin with a capital is a binder, so a
        // lowercase case of the scrutinee's own union, written bare, would bind
        // and match everything. Written as a list it is the constructor.
        match prune env.Registry expectedType with
        | TCon(unionName, _) ->
            let keyed = originalName env.Registry name

            match Map.tryFind unionName env.Registry.Unions with
            | Some(_, cases) when cases |> List.exists (fun (c, payload) -> payload.IsEmpty && (c = keyed || c = name)) ->
                let shown =
                    match Naming.typeKeyParts (Name.text unionName) with
                    | Some(_, bare) -> bare
                    | None -> Name.text unionName

                failwithf
                    $"Pattern Error at %s{Lexer.formatPos r}: %s{Name.text name} is a case of %s{shown}, but a bare name that does not begin with a capital is a variable in a pattern, and would match every value. Write (%s{Name.text name}) to match the case."
            | _ -> ()
        | _ -> ()

        { Type = expectedType
          Range = r
          Node = TPIdent name },
        Map.add name expectedType Map.empty
    // A pattern is emitted as a C# constant, so its type has to be settled
    // where it is written: there is no obligation for it to carry, and nothing
    // in a `case` label a `CreateChecked` could reach a type parameter through.
    //
    // So a suffix-free literal takes the scrutinee's type when that is already
    // a number — which is what lets a `long` be matched on `5` — and otherwise
    // `int`, or `double` for a real one, as it always did.
    | PInt(value, r) ->
        let inferredType =
            match NumericLiteral.spelledType value with
            | Some t -> t
            | None ->
                match prune env.Registry expectedType with
                | scrutinee when NumericLiteral.isBuiltinNumeric scrutinee -> scrutinee
                // A newtype that is a number: the literal is one of the number
                // type it wraps, and matches the newtype.
                | scrutinee when
                    (numericNewtype env.Registry scrutinee)
                    |> Option.exists NumericLiteral.isBuiltinNumeric
                    ->
                    checkLiteralFits (numericNewtype env.Registry scrutinee).Value value r |> ignore
                    scrutinee
                | scrutinee when NumericLiteral.isNumeric scrutinee ->
                    failwithf
                        $"Pattern Error at %s{Lexer.formatPos r}: '%s{value}' is matched against a '%s{DotNetInterop.showType scrutinee}', and a pattern is a C# constant, which that type has none of. Compare it with = instead."
                | TVar _ ->
                    failwithf
                        $"Pattern Error at %s{Lexer.formatPos r}: '%s{value}' is matched against a generic type, and a number has no spelling at a type parameter. Compare it instead, or give the function a concrete type."
                | _ -> NumericLiteral.defaultType value
            |> fun t -> if (numericNewtype env.Registry t).IsSome then t else checkLiteralFits t value r

        unify env.Registry expectedType inferredType
        { Type = inferredType
          Range = r
          Node = TPInt value },
        Map.empty
    | PString(value, r) ->
        unify env.Registry expectedType TypeConstants.stringType

        { Type = TypeConstants.stringType
          Range = r
          Node = TPString value },
        Map.empty
    | PChar(value, r) ->
        unify env.Registry expectedType TypeConstants.charType

        { Type = TypeConstants.charType
          Range = r
          Node = TPChar value },
        Map.empty
    | PBool(value, r) ->
        unify env.Registry expectedType TypeConstants.boolType

        { Type = TypeConstants.boolType
          Range = r
          Node = TPBool value },
        Map.empty
    | PKeyword(value, r) ->
        unify env.Registry expectedType TypeConstants.keywordType

        { Type = TypeConstants.keywordType
          Range = r
          Node = TPKeyword value },
        Map.empty
    | PQuotedSymbol(value, r) ->
        unify env.Registry expectedType TypeConstants.symbolType

        { Type = TypeConstants.symbolType
          Range = r
          Node = TPSymbol value },
        Map.empty
    // Alternatives, all against the one scrutinee type — so `(case c ((#\a 1)
    // ...))` is a type error on the `1` rather than something the emitter
    // discovers.
    //
    // None may bind. A name bound down one alternative and not another has no
    // value on the arm that reads it, and C# says the same of a `case` label
    // pair whose designations differ.
    | POr(alts, r) ->
        let typedAlts =
            alts
            |> List.map (fun alt ->
                let typed, binders = checkPattern env expectedType alt

                if not (Map.isEmpty binders) then
                    let names = binders |> Map.keys |> Name.sortByText |> List.map Name.text |> String.concat ", "

                    failwithf
                        $"Pattern Error at %s{Lexer.formatPos typed.Range}: this alternative binds %s{names}, and one of several alternatives cannot. Only one of them runs, so a name bound here has no value on the arms reached through the others."

                typed)

        { Type = expectedType
          Range = r
          Node = TPOr typedAlts },
        Map.empty

    // `(and p q ...)` — every conjunct against the one value, so every conjunct
    // is checked at the scrutinee's type and every conjunct's binders are the
    // clause's. The parser has already refused two conjuncts binding one name.
    //
    // The node's own type stays the scrutinee's even where a conjunct narrows:
    // a `(:is ...)` narrows the name it binds and nothing else, and the label
    // is emitted against the value as the `match` has it.
    | PAnd(alts, r) ->
        let mutable currentEnv = Map.empty

        let typedAlts =
            alts
            |> List.map (fun alt ->
                let typed, binders = checkPattern env expectedType alt
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv binders
                typed)

        { Type = expectedType
          Range = r
          Node = TPAnd typedAlts },
        currentEnv

    // `(:is Clr.Type binder)` — a .NET type test, which is how one exception is
    // told from another inside an `Err` arm.
    //
    // Both types are resolved against .NET metadata and the test has to be one
    // that could succeed. A tested type unrelated to the scrutinee is rejected
    // here rather than left to C#, where it would be an error in generated code
    // nobody wrote.
    | PTypeTest(typeName, binder, r) ->
        let where = Lexer.formatPos r
        // `string` is Bjolang's string, which is not a .NET type name.
        let testedClr =
            DotNetInterop.resolveNamedType r (if typeName = "string" then "BjoString.Utf8String" else typeName)

        let scrutinee = prune env.Registry expectedType

        if DotNetInterop.isUnresolved scrutinee then
            failwithf
                $"Pattern Error at %s{where}: the type of the value being matched is not known here, so ':is' has nothing to narrow. Annotate it first."

        match DotNetInterop.tryClrTypeOf scrutinee with
        | None ->
            let shown = DotNetInterop.showType scrutinee

            failwithf
                $"Pattern Error at %s{where}: ':is' tests a .NET type, but the value being matched has the Bjolang type %s{shown}. Match it with its own constructors instead."
        | Some scrutineeClr ->
            if not (scrutineeClr.IsAssignableFrom testedClr) then
                failwithf
                    $"Pattern Error at %s{where}: '%s{testedClr.FullName}' is not a '%s{scrutineeClr.FullName}', so this test can never succeed."

            // The binder sees the *narrowed* type: that is the whole point of
            // testing, and it is what lets the arm use members the scrutinee's
            // static type does not have.
            let testedType = DotNetInterop.mapClrType testedClr

            { Type = testedType
              Range = r
              Node = TPTypeTest(testedClr.FullName, binder) },
            (match binder with
             | Some n -> Map.add n testedType Map.empty
             | None -> Map.empty)

    // `(:view step p)` — the value is handed to `step` and `p` matches what
    // comes back.
    //
    // The step is inferred in `env`, which is the scope the `match` sits in:
    // the clause's own binders are established by this very pattern and cannot
    // be in it. Its binders are the inner pattern's, and the view contributes
    // none of its own.
    | PView(step, inner, r) ->
        let resultType = freshMeta ()

        // Inferred against the arrow it has to have, so that a lambda step —
        // which is what a `&` form is — reads its parameter at the scrutinee's
        // type. A trait method with an associated type, `(try-ref & key)`, has
        // nothing to resolve that type through otherwise.
        let stepType, typedStep =
            inferStep (TFun([ expectedType ], resultType, ESync)) env step

        // The call is emitted into a C# `case ... when`, which has no `await`,
        // so the arrow has to be an ordinary one. Refused here rather than left
        // to unification, which would report a mismatch of two arrows and say
        // nothing about why this one may not suspend.
        if callSuspends (prune env.Registry stepType) then
            failwithf
                $"Pattern Error at %s{Lexer.formatPos r}: a view runs inside a match guard, which cannot suspend, so its step cannot be a bjoroutine. Call it before the match and match on the result."

        unify env.Registry stepType (TFun([ expectedType ], resultType, ESync))

        let typedInner, binders = checkPattern env resultType inner

        { Type = expectedType
          Range = r
          Node = TPApp(typedStep, typedInner) },
        binders

    // `(Car (brand b) (year 1999))`. The parser cannot tell a record from a
    // union case, so it reads each field as a constructor pattern of one
    // argument, and this branch reads it back as `(field pattern)`. Unlike
    // construction, a field may be left out, and then matches anything.
    | PConstruct(name, args, r) when
        Map.containsKey name env.Registry.Records
        || Map.containsKey (originalName env.Registry name) env.Registry.Records
        ->
        Diagnostics.refuseAmbiguous Diagnostics.ValueName r (Name.text name)

        let recordTypeName =
            if Map.containsKey name env.Registry.Records then name
            else originalName env.Registry name

        if not (representationVisible env.Registry (codeModule env r) recordTypeName) then
            failwithf
                $"Pattern Error at %s{Lexer.formatPos r}: '%s{Naming.showTypeName (Name.text recordTypeName)}' cannot be taken apart here. %s{opaqueTypeNote env.Registry recordTypeName}"

        let shown = name

        let recordType, declaredFields, fieldTypes = instantiateRecord env.Registry recordTypeName
        unify env.Registry expectedType recordType

        let fieldList = declaredFields |> List.map (fst >> Name.text) |> String.concat ", "

        // A bare name is a pun: `(Car brand)` is `(Car (brand brand))`. The
        // binder may have been freshened by hygiene or shadowing to
        // `brand__12` before it gets here, so its base name is tried when the
        // name itself is not a field.
        let fieldAndPattern (arg: Pattern) : Name * Pattern * Range =
            match arg with
            | PConstruct(field, [ inner ], fr) when (Name.text field).Length > 0 && not (System.Char.IsUpper((Name.text field)[0])) ->
                field, inner, fr
            | PFieldOr(field, inner, _, fr) ->
                let field =
                    if Map.containsKey field fieldTypes then field
                    else Name.ofString(Gensym.baseName (Name.text field))

                field, inner, fr
            | PIdent(binder, br) ->
                let field =
                    if Map.containsKey binder fieldTypes then binder
                    else Name.ofString(Gensym.baseName (Name.text binder))

                field, arg, br
            | bad ->
                failwithf
                    $"Pattern Error at %s{Lexer.formatPos (patternRange bad)}: '%s{Name.text shown}' is a record type, so each part of its pattern is one of its fields, written (field-name pattern) or as a bare field name."

        let written =
            (Map.empty, args)
            ||> List.fold (fun acc arg ->
                let field, inner, fr = fieldAndPattern arg

                if Map.containsKey field acc then
                    failwithf
                        $"Pattern Error at %s{Lexer.formatPos fr}: field '%s{Name.text field}' of '%s{Name.text shown}' is matched twice."

                match Map.tryFind field fieldTypes with
                | Some fieldType ->
                    let typed, binders = checkPattern env fieldType inner
                    Map.add field (typed, binders) acc
                | None ->
                    failwithf
                        $"Pattern Error at %s{Lexer.formatPos fr}: '%s{Name.text shown}' has no field '%s{Name.text field}'. Its fields are: %s{fieldList}.")

        // Every field, in declaration order, with a wildcard for each one left
        // out. The exhaustiveness checker then reads the record as a
        // constructor with one argument per field.
        let orderedFields =
            declaredFields
            |> List.map (fun (field, _) ->
                match Map.tryFind field written with
                | Some(typed, _) -> field, typed
                | None ->
                    field,
                    { Type = fieldTypes[field]
                      Range = r
                      Node = TPWildcard })

        let binders =
            (Map.empty, written)
            ||> Map.fold (fun acc _ (_, bound) ->
                Map.fold (fun acc k v -> Map.add k v acc) acc bound)

        { Type = recordType
          Range = r
          Node = TPRecord(recordTypeName, orderedFields) },
        binders

    // A name that cases of several unions have. The scrutinee's union decides,
    // and else the number of payloads, if it leaves one; when neither does, the
    // case is chosen once the scrutinee's type is known (`openCase`).
    | PConstruct(name, args, r) when not (caseCandidates env name).IsEmpty ->
        let all = caseCandidates env name
        let candidates = candidatesTaking env args.Length all

        let chosen =
            unionHeadOf env.Registry expectedType
            |> Option.bind (candidateOf all)
            |> Option.orElse (
                match candidates with
                | [ only ] -> Some only
                | _ -> None
            )

        match chosen with
        | Some key ->
            chooseCase r name key
            checkPattern env expectedType (PConstruct(key, args, r))
        | None ->
            let argTypes = args |> List.map (fun _ -> freshMeta ())
            let consType = if argTypes.IsEmpty then expectedType else TFun(argTypes, expectedType, ESync)
            let placeholder = openCase env name candidates consType r true

            let typedArgs, bound =
                List.zip argTypes args
                |> List.mapFold
                    (fun acc (t, p) ->
                        let typed, binders = checkPattern env t p
                        typed, Map.fold (fun acc k v -> Map.add k v acc) acc binders)
                    Map.empty

            { Type = expectedType
              Range = r
              Node = TPConstruct(placeholder, typedArgs) },
            bound

    | PConstruct(name, args, r) ->
        // A prefixed constructor is a spelling: the typed pattern carries the
        // name the union declared, which is what codegen emits a case class for.
        Diagnostics.refuseAmbiguous Diagnostics.ValueName r (Name.text name)
        let name = originalName env.Registry name

        match Map.tryFind name env.Registry.OpaqueCases with
        | Some typeKey when not (representationVisible env.Registry (codeModule env r) typeKey) ->
            // A newtype's one constructor is the type itself.
            if name = typeKey then
                failwithf
                    $"Pattern Error at %s{Lexer.formatPos r}: the newtype %s{Naming.showTypeName (Name.text typeKey)} cannot be taken apart here. %s{opaqueTypeNote env.Registry typeKey}"

            failwithf
                $"Pattern Error: the constructor '%s{Naming.showTypeName (Name.text name)}' at %s{Lexer.formatPos r} is a case of %s{Naming.showTypeName (Name.text typeKey)}, which cannot be taken apart here. %s{opaqueTypeNote env.Registry typeKey}"
        | _ -> ()

        let binding = 
            match tryFindBinding name env with
            | Some b -> b
            | None ->
                failwithf
                    $"Pattern Error: Unknown constructor '%s{Name.text name}' at %s{Lexer.formatPos r}%s{patternNote env r name}."

        let consType, _, _ = instantiate env.Registry binding.Scheme

        let argTypes, returnType =
            match prune env.Registry consType with
            | TFun(tArgs, ret, _) -> tArgs, prune env.Registry ret
            | _ -> [], prune env.Registry consType

        unify env.Registry expectedType returnType

        if args.Length <> argTypes.Length then
            failwithf $"Pattern Error: Constructor {name} expects {argTypes.Length} arguments but got {args.Length} at %s{Lexer.formatPos r}"

        let mutable currentEnv = Map.empty
        let typedArgs =
            List.zip argTypes args
            |> List.map (fun (expectedArgType, argPat) ->
                let tp, boundEnv = checkPattern env expectedArgType argPat
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv boundEnv
                tp)

        { Type = returnType
          Range = r
          Node = TPConstruct(name, typedArgs) },
        currentEnv
    | PList(items, tailOpt, r) ->
        let elemType = freshMeta ()
        let listType = TCon(Name.ofString "List", [ elemType ])
        unify env.Registry expectedType listType
        let mutable currentEnv = Map.empty

        let typedItems =
            items
            |> List.map (fun p ->
                let tp, env = checkPattern env elemType p
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv env
                tp)

        let typedTail =
            tailOpt
            |> Option.map (fun p ->
                let tp, env = checkPattern env listType p
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv env
                tp)

        { Type = listType
          Range = r
          Node = TPList(typedItems, typedTail) },
        currentEnv
    | PVec(items, tailOpt, r) ->
        let elemType = freshMeta ()
        let vecType = TCon(Name.ofString "Vec", [ elemType ])
        unify env.Registry expectedType vecType
        let mutable currentEnv = Map.empty

        let typedItems =
            items
            |> List.map (fun p ->
                let tp, env = checkPattern env elemType p
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv env
                tp)

        // A rest pattern captures the remaining elements, so it is itself a Vec.
        let typedTail =
            tailOpt
            |> Option.map (fun p ->
                let tp, env = checkPattern env vecType p
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv env
                tp)

        { Type = vecType
          Range = r
          Node = TPVec(typedItems, typedTail) },
        currentEnv
    | PArray(items, tailOpt, r) ->
        let elemType = freshMeta ()
        let arrayType = TCon(Name.ofString "Array", [ elemType ])
        unify env.Registry expectedType arrayType
        let mutable currentEnv = Map.empty

        let typedItems =
            items
            |> List.map (fun p ->
                let tp, env = checkPattern env elemType p
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv env
                tp)

        // The remaining elements, copied out into an array of their own — a
        // slice of an array is an array, and a new one.
        let typedTail =
            tailOpt
            |> Option.map (fun p ->
                let tp, env = checkPattern env arrayType p
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv env
                tp)

        { Type = arrayType
          Range = r
          Node = TPArray(typedItems, typedTail) },
        currentEnv
    | PTuple(items, r) ->
        let elemTypes = items |> List.map (fun _ -> freshMeta ())
        let tupleType = TTuple elemTypes
        unify env.Registry expectedType tupleType
        let mutable currentEnv = Map.empty

        let typedItems =
            List.zip elemTypes items
            |> List.map (fun (elemType, p) ->
                let tp, boundEnv = checkPattern env elemType p
                currentEnv <- Map.fold (fun acc k v -> Map.add k v acc) currentEnv boundEnv
                tp)

        { Type = tupleType
          Range = r
          Node = TPTuple typedItems },
        currentEnv

