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

/// The effect fixpoint over the call graph, and its first consumer.
///
/// One traversal, three eventual purposes: forward it is colour inference,
/// over declared-sync functions it is the blocking lint, and its per-export
/// answer is the bit the export boundary publishes. Only the second and third
/// are built here — the first needs effect metavariables, which do not exist
/// yet.
///
/// # The shape
///
/// - **Nodes** are function bodies.
/// - **Edges** are calls: if A calls B then `effect(B) ≤ effect(A)`.
/// - **Solve** by propagating forward to a fixpoint.
///
/// We use a subset operator (`≤`) instead of strict equality here because effects (like async suspension) can grow.
/// If we forced them to be exactly equal, any function calling an async function would incorrectly force all of its own arguments to be async too.
///
/// The lattice has two points, so a round that changes nothing is the fixpoint
/// and no SCC decomposition is needed to get there — a cycle contributes only
/// what its own members contribute directly, and reaches it the round after
/// they do.
///
/// # What "blocking" means here
///
/// Not "does IO". **Parks the thread it runs on.** A bjoroutine that reaches
/// one of these does not suspend when it waits; it holds a pool thread for the
/// duration, and the scheduler has one fewer to run every other fiber on. That
/// is invisible until the pool is empty, at which point the program stops for
/// reasons nothing in it explains — which is why it is worth a warning while
/// still being perfectly legal.
module Bjolang.EffectGraph

open Bjolang.Lexer
open Bjolang.TypedAST

/// What a lambda's colour had to do with the parking, which decides what the
/// fix is. A lambda takes its colour from the keyword it was written with, so
/// where one of these applies the repair is that keyword and nothing else.
type Culprit =
    /// No lambda in the way: `(sync (blocking ...))` is the answer.
    | NoLambda
    /// The leaf is called *inside* an ordinary lambda written as an argument.
    | InsideOne
    /// The leaf *is* the call an ordinary lambda was handed to, and the
    /// argument is what selected the parking copy of it.
    | HandedOne

/// Why a definition parks: the name whose call does it, and how it is reached.
type Witness =
    { /// The leaf itself — a blocking builtin, a `#:blocking` import, or an
      /// imported definition a dependency published as reaching one.
      Leaf: Name
      /// Where the call to the leaf is written.
      Where: Range
      /// From the definition being reported down to the leaf, in written
      /// names. A path naming something the programmer cannot find in a source
      /// file is worse than no path at all.
      Path: string list

      /// Whether an ordinary lambda's keyword is what chose the parking copy.
      Culprit: Culprit }

/// What one body does, as far as this analysis cares: the leaves it calls
/// itself, and the definitions it calls that might reach one.
type private Scan =
    { Leaves: (Name * Range * Culprit) list
      Calls: (Name * Range) list }

type private Node =
    { Name: Name
      Effect: Effect
      Scan: Scan }

let private isLambda (e: TypedExpr) =
    match e.Node with
    | TLambda _ -> true
    | _ -> false

/// An ordinary lambda — one whose colour declined the suspending copy of
/// whatever it calls.
let private isSyncLambda (e: TypedExpr) =
    match e.Node, e.Type with
    | TLambda _, TFun(_, _, eff) -> pruneEffect eff = ESync
    | _ -> false

/// Whether calling this name parks the thread.
///
/// The origin is checked alongside the visible name to correctly handle 
/// renamed imports (e.g., `(import (std prelude) #:prefix io/)`).
///
/// We strip module-class qualifiers first (e.g., `theirModule_Module::f` -> `f`) 
/// because inlined trait bodies use qualified names for their callees, but the 
/// blocking registry is keyed by written names.
/// Note: Call edges in `scanBody` are deliberately NOT normalized this way, 
/// to avoid accidentally linking to local definitions of the same name.
let private isBlocking (registry: TraitRegistry) (name: Name) =
    let name = Naming.writtenNameOf name

    Set.contains name registry.BlockingNames
    || (match Map.tryFind name registry.ImportAliases with
        | Some alias -> Set.contains alias.OriginalName registry.BlockingNames
        | None -> false)

/// The name as source writes it: without the suffix of a suspending copy, and
/// without that of a copy made for one instantiation (`Naming.specializedCopy`,
/// which goes ahead of the other).
let private sourceName (name: Name) : Name =
    let name = Naming.writtenName (Name.text name)
    let specialised = name.IndexOf(Naming.specializedCopy "" "")

    if specialised > 0 then
        Name.ofString(name.Substring(0, specialised))
    elif Naming.isSuspendingCopy name then
        Name.ofString(name.Substring(0, name.Length - (Naming.suspendingCopy "").Length))
    else
        Name.ofString name

/// The positions of the parameters of `name` that it runs on another thread:
/// those of its `#:elsewhere` markers, counted from the last positional
/// parameter, which is 0. A lambda given there is not what the caller's
/// thread does.
let private elsewhereParams (registry: TraitRegistry) (name: Name) : int list =
    let name = sourceName name

    let origin =
        match Map.tryFind name registry.ImportAliases with
        | Some alias -> alias.OriginModule, alias.OriginalName
        | None -> "", name

    Map.tryFind origin registry.ElsewhereParams |> Option.defaultValue []

/// Whether `name` has `#:non-blocking`, or is the suspending copy of a
/// function that has it.
let private isNonBlocking (registry: TraitRegistry) (name: Name) =
    Set.contains (sourceName name) registry.NonBlockingNames

let private scanBody (registry: TraitRegistry) (body: TypedExpr) : Scan =
    let leaves = ResizeArray<Name * Range * Culprit>()
    let calls = ResizeArray<Name * Range>()

    /// `inLambda` is whether the nearest enclosing lambda is an ordinary one
    /// written as a call argument. Only that shape is tracked: a `let`-bound
    /// lambda and a body-local function have their colour decided by
    /// `localFun` rather than by a keyword, so telling their author to write
    /// one would be advice they cannot take.
    let rec walk (inLambda: bool) (expr: TypedExpr) =
        let walk' = walk inLambda

        match expr.Node with
        | TApply(target, args, kwArgs) ->
            let named =
                match target.Node with
                | TIdent(name, _) -> Some name
                | _ -> None

            // Either the lambda is around the call, or it is an argument *to*
            // it and picked which copy of it runs. Both are the same mistake
            // seen from either side, and the same one keyword repairs them.
            let culprit =
                if inLambda then InsideOne
                elif
                    args |> List.exists isSyncLambda
                    || kwArgs |> List.exists (snd >> isSyncLambda)
                then
                    HandedOne
                else
                    NoLambda

            match named with
            | Some name when isBlocking registry name -> leaves.Add(name, expr.Range, culprit)
            | Some name -> calls.Add(name, expr.Range)
            // A call through a value — a parameter, a field — names nothing
            // this graph has a node for. Layer 4's monomorphisation is what
            // makes those answerable; until then they are simply not edges.
            | None -> ()

            // An ordinary function lifted into a suspending slot, which *is* a
            // name and so is an edge.
            //
            // `Colour.Lift` does not make a function polite. The lifted body
            // still runs to completion on the fiber that calls it, so lifting
            // one that parks parks that fiber — silently, since the call is
            // made through the delegate and the case above has nothing to
            // record. The lift is the one place where a fiber reaches ordinary
            // code through a value and the compiler still knows its name, so it
            // is where the edge has to be added.
            //
            // Without this, subeffecting would have quietly restored the class
            // of bug that deciding a name's colour at the name removed.
            let paramTypes =
                match target.Type with
                | TFun(ps, _, _) -> ps
                | _ -> []

            args
            |> List.iteri (fun i a ->
                match List.tryItem i paramTypes, a.Node with
                | Some wanted, TIdent(liftedName, _) when TypeVisitor.liftsToSuspending wanted a.Type ->
                    if isBlocking registry liftedName then
                        // A lifted *name*, not a lambda, so no keyword to
                        // change.
                        leaves.Add(liftedName, a.Range, NoLambda)
                    else
                        calls.Add(liftedName, a.Range)
                | _ -> ())

            // `(blocking (fun () ...))` and `(spawn-thunk (fun () ...))` run
            // the lambda somewhere else, so what is inside it is not what this
            // body does. Walking in anyway would report the *recommended* way
            // to call blocking code from a bjoroutine, and a lint that fires on
            // its own advice is one nobody leaves switched on.
            let elsewhere =
                match named with
                | Some name -> Set.contains name Prelude.elsewhereBuiltins
                | None -> false

            // The same for a library's function, of the parameters that its
            // signature marks `#:elsewhere`.
            let elsewhereAt =
                match named with
                | Some name -> elsewhereParams registry name
                | None -> []

            walk' target

            // An argument that is an ordinary lambda seals everything inside
            // it; one that is a bjoroutine unseals it again, since it can await
            // and so is not what declined a suspending copy.
            // A position is counted from the last argument: a call of a
            // constrained function has its dictionaries before the arguments
            // that source wrote.
            let last = args.Length - 1

            args
            |> List.iteri (fun i a ->
                if not (isLambda a && (elsewhere || List.contains (last - i) elsewhereAt)) then
                    walk (if isLambda a then isSyncLambda a else inLambda) a)

            for (_, v) in kwArgs do
                walk (if isLambda v then isSyncLambda v else inLambda) v

        // A foreign call carries the claim on its own metadata rather than in
        // the registry, for the reason `ColourCheck` reads `Await` there: by
        // the time this runs, the import table that knew is several passes
        // behind.
        | TForeignStaticCall(clrType, methodName, args, Some meta) when meta.Blocking ->
            leaves.Add(Name.ofString $"%s{clrType}.%s{methodName}", expr.Range, (if inLambda then InsideOne else NoLambda))
            args |> List.iter walk'

        | TDotMethodCall(receiver, methodName, args, Some meta) when meta.Blocking ->
            leaves.Add(
                Name.ofString $"%s{meta.DeclaringType}.%s{methodName}",
                expr.Range,
                (if inLambda then InsideOne else NoLambda)
            )
            walk' receiver
            args |> List.iter walk'

        // A dispatched trait method is deliberately not an edge, for the same
        // reason `TImpl` is not entered: one node per method name would merge
        // every implementation's body, and the lint would report the union of
        // what they all do. So a path that runs through a dictionary stops
        // there, and the lint under-reports — which is the right way for a lint
        // to be wrong.
        | TInterfaceCall(_, _, _, dict, args) ->
            walk' dict
            args |> List.iter walk'

        | _ -> TypeVisitor.iterChildren walk' expr

    walk false body

    { Leaves = List.ofSeq leaves
      Calls = List.ofSeq calls }

/// Every top-level definition, as a node.
///
/// A lambda's body and a body-local function's are folded into the definition
/// they are written in rather than being nodes of their own. For this consumer
/// that is what is wanted: the question is which *bjoroutine* ends up holding a
/// thread, and a lambda written inside one runs on that one's thread unless it
/// was handed to something that moves it — which is what `elsewhereBuiltins`
/// covers.
///
/// `TImpl` is deliberately not entered. A trait method name is not unique — one
/// `fold` per implementation — so an edge to one would merge every
/// implementation's body into a single node and report the union of what they
/// all do. Under-reporting is the right way for a lint to be wrong.
let rec private collectNodes (registry: TraitRegistry) (decl: TDecl) : Node list =
    match decl with
    // `#:non-blocking`: the programmer's promise that a call does not park.
    // The node has nothing in it, so no path goes through it and it is not
    // published as blocking.
    | TDefun(name, _, _, _, _, _, effect, _, _) when isNonBlocking registry name ->
        [ { Name = name
            Effect = effect
            Scan = { Leaves = []; Calls = [] } } ]

    | TDefun(name, _, _, kwDefaults, _, _, effect, body, _) ->
        // A keyword default is emitted into the method's prologue, so it runs
        // on this body's thread and belongs to this node.
        let scans = scanBody registry body :: (kwDefaults |> List.map (fun (_, _, e) -> scanBody registry e))

        [ { Name = name
            Effect = effect
            Scan =
              { Leaves = scans |> List.collect (fun s -> s.Leaves)
                Calls = scans |> List.collect (fun s -> s.Calls) } } ]

    | TModule(_, decls, _) -> decls |> List.collect (collectNodes registry)
    | _ -> []

/// Whether calling this name waits for another thread or fiber, as
/// `isBlocking` asks whether it parks the thread.
let private isWaiting (registry: TraitRegistry) (name: Name) =
    let name = Naming.writtenNameOf name

    Set.contains name registry.WaitingNames
    || (match Map.tryFind name registry.ImportAliases with
        | Some alias -> Set.contains alias.OriginalName registry.WaitingNames
        | None -> false)

/// The fixpoint over the nodes, from the leaves that `leafCounts` accepts.
/// The leaves of a scan are the blocking ones; `leafCounts` selects a subset
/// of them, such as the ones that wait for another thread.
let private reach (leafCounts: Name -> bool) (nodes: Node list) : Map<Name, Witness> =
    let mutable blocked =
        nodes
        |> List.choose (fun n ->
            match n.Scan.Leaves |> List.filter (fun (leaf, _, _) -> leafCounts leaf) with
            | (leaf, where, culprit) :: _ ->
                Some(
                    n.Name,
                    { Leaf = leaf
                      Where = where
                      Path = [ Name.text n.Name; Name.text leaf ]
                      Culprit = culprit }
                )
            | [] -> None)
        |> Map.ofList

    // The fixpoint. `Where` is carried from the witness rather than replaced by
    // the call site that reached it: the leaf is where the fix goes, and the
    // path below says how this definition got there.
    let mutable changed = true

    while changed do
        changed <- false

        for n in nodes do
            if not (Map.containsKey n.Name blocked) then
                let reached =
                    n.Scan.Calls
                    |> List.tryPick (fun (callee, _) -> Map.tryFind callee blocked)

                match reached with
                | Some w ->
                    blocked <- Map.add n.Name { w with Path = Name.text n.Name :: w.Path } blocked
                    changed <- true
                | None -> ()

    blocked

let private analyse (registry: TraitRegistry) (decls: TDecl list) : Node list * Map<Name, Witness> =
    let nodes = decls |> List.collect (collectNodes registry)
    nodes, reach (fun _ -> true) nodes

/// Every top-level definition in this module whose call can park a thread.
///
/// Published for the importing module, which sees this one as signatures and
/// would otherwise have to stop its own graph at the module boundary — at
/// exactly the calls worth reporting, since `read-line` and its neighbours all
/// live behind one.
let blockingDefinitions (registry: TraitRegistry) (decls: TDecl list) : Set<Name> =
    let _, blocked = analyse registry decls
    blocked |> Map.toSeq |> Seq.map fst |> Set.ofSeq

/// The waits for another thread that `expr` does itself when it runs, and the
/// names it calls. Unlike `scanBody`, this does not go into a lambda or into
/// the part of a `(bjo ...)` that runs in the fiber: a lambda can be kept and
/// run later, as the body of a `deftest` is, and a fiber that waits does not
/// make its caller wait. Thus a wait in a lambda that is run at once is not
/// found; the check this is for refuses programs, so it must not guess.
let private scanWaits (registry: TraitRegistry) (expr: TypedExpr) : Scan =
    let leaves = ResizeArray<Name * Range * Culprit>()
    let calls = ResizeArray<Name * Range>()

    let rec walk (e: TypedExpr) =
        match e.Node with
        | TLambda _ -> ()
        | TBjo({ Node = TApply(callee, args, kwArgs) }, _) ->
            match callee.Node with
            | TIdent _ -> ()
            | _ -> walk callee

            args |> List.iter walk
            kwArgs |> List.iter (snd >> walk)
        | TBjo _ -> ()
        | TApply({ Node = TIdent(name, _) }, args, kwArgs) ->
            if isWaiting registry name then
                leaves.Add(name, e.Range, NoLambda)
            else
                calls.Add(name, e.Range)

            args |> List.iter walk
            kwArgs |> List.iter (snd >> walk)
        | _ -> TypeVisitor.iterChildren walk e

    walk expr

    { Leaves = List.ofSeq leaves
      Calls = List.ofSeq calls }

/// Every top-level function, as a node whose leaves are the waits for another
/// thread that its call does (see `scanWaits`).
let rec private waitNodes (registry: TraitRegistry) (decl: TDecl) : Node list =
    match decl with
    | TDefun(name, _, _, kwDefaults, _, _, effect, body, _) ->
        let scans = scanWaits registry body :: (kwDefaults |> List.map (fun (_, _, e) -> scanWaits registry e))

        [ { Name = name
            Effect = effect
            Scan =
              { Leaves = scans |> List.collect (fun s -> s.Leaves)
                Calls = scans |> List.collect (fun s -> s.Calls) } } ]
    | TModule(_, decls, _) -> decls |> List.collect (waitNodes registry)
    | _ -> []

/// Every top-level definition in this module whose call can wait for another
/// thread or fiber. Published for the importer's check of its initialisers.
let waitingDefinitions (registry: TraitRegistry) (decls: TDecl list) : Set<Name> =
    let nodes = decls |> List.collect (waitNodes registry)
    reach (fun _ -> true) nodes |> Map.toSeq |> Seq.map fst |> Set.ofSeq

// ---------------------------------------------------------------------------
// Call-site selection
// ---------------------------------------------------------------------------

/// Effect defaulting: an effect cell nothing has constrained becomes the colour
/// of the member it is written in.
///
/// This is the rule `groundEffect` has always described and never got to apply,
/// because until copies were generated a cell had only one colour it could
/// legally take. It is what makes a *name* colourless in the same way a call
/// already is: `(port->list read-line p)` leaves the reader's arrow open —
/// nothing about `read-line` or about `-?->` decides it — and what settles it
/// is whether the reading happens inside a bjoroutine.
///
/// Done here, in place, rather than as a pass of its own, because the context
/// it defaults to is precisely `selectIn`'s `allowed`: the same walk that knows
/// which C# member an expression lands in is the one that has to answer this,
/// and two walks agreeing by construction beats two walks agreeing by
/// inspection.
///
/// Whole types rather than outer arrows, because the cell a call has to read
/// back sits in a *parameter's* arrow — the `-?->` — while the cell that
/// decided it came from an argument's outer one, and unification chained them.
/// Binding the root reaches both from either side.
///
/// Grounding is idempotent and monotone: a cell already solved is left alone,
/// so an argument that pinned a colour keeps it and only the genuinely
/// undecided ones are decided here.
let rec private ground (allowed: bool) (t: HMType) : unit =
    let colour = if allowed then EAsync else ESync

    match t with
    | TFun(args, ret, eff) ->
        (match pruneEffect eff with
         | EMeta cell -> cell.EValue <- Some colour
         | _ -> ())

        args |> List.iter (ground allowed)
        ground allowed ret
    | TCon(_, args)
    | TTuple args -> args |> List.iter (ground allowed)
    | TAssoc(_, _, implementor) -> ground allowed implementor
    | TNum(carrier, _) -> ground allowed carrier
    | TMeta { Value = Some inner } -> ground allowed inner
    | _ -> ()

/// A name with two copies, referenced as a value and grounded suspending.
///
/// The counterpart to the call-site rewrite below, and the harder half: a bare
/// `read-line` is not a call, so nothing about where it sits says which copy it
/// means, and the arrow it was grounded to is the only record of the decision.
/// Reading it back here is what lets `(port->list read-line p)` and
/// `(port->list (bjoroutine (q) (read-line q)) p)` compile to the same thing.
///
/// A cell that grounded to `ESync` is not one of these, so the test is exact
/// without needing to know whether grounding or unification bound it.
let private valueCopy (registry: TraitRegistry) (expr: TypedExpr) : TypedExpr option =
    match expr.Node, expr.Type with
    | TIdent(name, tyArgs), TFun(_, _, eff) when pruneEffect eff = EAsync ->
        // We look up using the unqualified name (because `DoubleDefs` is keyed by 
        // written names), but we preserve the qualifier when recreating the identifier 
        // to handle inlined trait bodies.
        match Map.tryFind (Naming.writtenNameOf name) registry.DoubleDefs with
        | Some bjoName ->
            Some
                { expr with
                    Node = TIdent(Name.ofString(Naming.requalifyLike (Name.text name) (Name.text bjoName)), tyArgs)
                    Type = recolour EAsync expr.Type }
        | None -> None
    | _ -> None

/// Point calls at the suspending copy of a `defbjouble`, wherever one may be
/// awaited.
///
/// This is monomorphisation in its smallest possible form: the set of copies is
/// fixed — both were written by hand — so there is nothing to generate and only
/// the choice to make. `(read-line p)` in a `defun` is the `#:sync` body, the
/// same source in a `defbjo` is the `#:bjo` one, and the call site says
/// nothing either way. That is the whole point of the form.
///
/// The choice is made from the *enclosing member's* colour, which is a
/// deliberate limitation and not an oversight: a `defun` that a bjoroutine
/// calls keeps its ordinary copy, because giving it a second one is the
/// generating half of monomorphisation and that is a later layer. Until then a
/// procedure that must suspend is written `defbjo` and says so.
///
/// `allowed` tracks the same thing `ColourCheck`'s does, and has to: rewriting
/// a call into a copy that awaits, somewhere an await is illegal, would turn a
/// clean rejection into one that names a generated member the programmer has
/// never seen.
///
/// A `-?->` is chosen differently, and cannot use `allowed` at all — see
/// `wantsSuspendingCopy`.
///
/// # Why a generated copy always type-checks, and needs no escape hatch
///
/// A copy given to a `defun` because its call graph reaches a `defbjouble`
/// cannot fail `ColourCheck`, so nothing has to detect that and drop it.
///
/// The original is a `defun`, so it was checked with a sealed site and
/// therefore contains no yield point anywhere — otherwise it would not have
/// compiled. The copy is the same body, so the only yield points it can have
/// are the ones this pass puts there, and this pass only rewrites where
/// `allowed` holds. Every yield point in a generated copy is therefore in a
/// position where an await is legal, by construction.
///
/// What that buys is graceful degradation rather than a diagnostic: a `defun`
/// whose call to the leaf sits inside a `(seq ...)` still gets a copy, the call
/// inside the sequence is left on the ordinary body, and the copy simply awaits
/// nothing. It still parks, and the blocking lint still says so — which is the
/// right outcome for a copy nobody asked for by name.
///
/// A `-?->` copy is the case that *can* fail, and for a reason that does not
/// apply here: its parameter's own type is repainted, so calling that parameter
/// is a yield point wherever it appears, `allowed` or not. That one is an error,
/// because the arrow was written down and the author is owed an answer.
/// Paints every reference to one of `names` with `colour`.
///
/// A loop member's callers read the colour off the arrow the *binding* had —
/// `localFunShape`'s cell, which survives `LetRecify` and `LoopLowering`
/// untouched because those restructure the tree and not the types. Binding it
/// makes `callSuspends` answer at every call site at once, which is the same
/// mechanism a body-local function uses and the reason neither needs a pass to
/// go and find its callers.
///
/// Every occurrence is bound rather than the first one found. They do share a
/// cell, so one would do; relying on that would make this correct for a reason
/// that lives in three other files.
/// Has some use of one of `names` already fixed it as an ordinary function?
///
/// A loop member handed to a parameter declared `->` had its arrow unified with
/// that parameter's, so the cell is solved before anything here looks at it: the
/// member *is* a `Func<A,B>` at that call site, whatever the emitter would
/// prefer. Making the group async anyway would emit a `ValueTask<T>`-returning
/// local function and hand it to a `Func<A,B>` — a Roslyn error in a file
/// nobody wrote.
///
/// A *call* does not pin, which is the distinction that makes this work: an
/// application demands the arrow's own colour rather than spelling `->`, so
/// only a value use constrains it. That is also why the group left refused here
/// is exactly the one `InEscapingLoop`'s original sentence described — passed
/// somewhere as a value — and why that sentence is finally true of everything
/// it now reaches.
let rec private pinnedOrdinary (names: Set<Name>) (expr: TypedExpr) : bool =
    let here =
        match expr.Node with
        | TIdent(n, _) when Set.contains n names ->
            match expr.Type with
            | TFun(_, _, eff) -> pruneEffect eff = ESync
            | _ -> false
        | _ -> false

    here || TypeVisitor.existsChild (pinnedOrdinary names) expr

/// The cell an arrow's colour is stored in, at the end of whatever chain of
/// solved cells leads to it.
///
/// `pruneEffect` answers with the *colour* and so cannot be used to write one:
/// it compresses a solved chain to its value, leaving no cell to assign. This
/// keeps the cell, which is what every reference sharing the arrow reads
/// through.
let rec private colourCell (eff: Effect) : EffectCell option =
    match eff with
    | EMeta cell ->
        match cell.EValue with
        | Some(EMeta _ as inner) -> colourCell inner
        | _ -> Some cell
    | _ -> None

/// Writes `colour` onto an arrow, over whatever is already there.
///
/// Overwriting, unlike `ground`. A colour this pass has *decided* is not a
/// default and does not defer to one: the member is emitted at it, so every
/// reference has to read it back. What is being overwritten is grounding's
/// guess, made before the decision existed.
let private setColour (colour: Effect) (t: HMType) : unit =
    match t with
    | TFun(_, _, eff) ->
        match colourCell eff with
        | Some cell -> cell.EValue <- Some colour
        | None -> ()
    | _ -> ()

let rec private bindCallsTo (names: Set<Name>) (colour: Effect) (expr: TypedExpr) : unit =
    (match expr.Node with
     | TIdent(n, _) when Set.contains n names -> setColour colour expr.Type
     | _ -> ())

    TypeVisitor.iterChildren (bindCallsTo names colour) expr

/// The names of the loops that become a `while` in the member that `expr` is
/// written in. A lambda, a `seq` body and a hoisted body are members of their
/// own, so their loops are not counted.
let rec private inlinedLoopNames (expr: TypedExpr) : Set<Name> =
    let inner () =
        TypeVisitor.children expr |> List.map inlinedLoopNames |> Set.unionMany

    match expr.Node with
    | TLambda _
    | TSeq _
    | THoist _ -> Set.empty
    | TLoop(members, Some body) when LoopLowering.isInlinedLoop members body ->
        members |> List.map (fun m -> m.LoopName) |> Set.ofList |> Set.union (inner ())
    | _ -> inner ()

let rec private selectIn (registry: TraitRegistry) (allowed: bool) (expr: TypedExpr) : TypedExpr =
    let descend = selectIn registry allowed
    let sealed_ = selectIn registry false

    // Defaulting comes before every choice below, because every choice below is
    // made by reading a colour back out of a type. See `ground`.
    ground allowed expr.Type

    match expr.Node with
    | TLambda(ps, body) ->
        let inner =
            match expr.Type with
            | TFun(_, _, eff) -> pruneEffect eff = EAsync
            | _ -> false

        { expr with Node = TLambda(ps, selectIn registry inner body) }

    | TSeq body -> { expr with Node = TSeq(sealed_ body) }

    // A hoisted body runs in a method of its own that cannot await, so a
    // `defbjouble` called in it means the ordinary copy.
    | THoist body -> { expr with Node = THoist(sealed_ body) }

    | TBjo(body, kind) ->
        // The operands run in the parent and the call runs in the child, which
        // is always async — the same split `ColourCheck` makes, down to
        // emptying the argument list so that the child's colour reaches the
        // call and nothing else.
        match body.Node with
        | TApply(target, args, kwArgs) ->
            // The call first, and in the child's colour, because it is what
            // decides which copy is meant — and therefore what colour an
            // argument that is a bare name has to be. The arguments are
            // selected afterwards in the parent's, where they are evaluated: an
            // ordinary method builds a suspending delegate perfectly well, it
            // is only *calling* one that needs an await.
            let chosen = selectIn registry true { body with Node = TApply(target, [], []) }

            let target =
                match chosen.Node with
                | TApply(t, _, _) -> t
                | _ -> target

            let args = args |> List.map descend
            let kwArgs = kwArgs |> List.map (fun (n, v) -> n, descend v)
            { expr with Node = TBjo({ body with Node = TApply(target, args, kwArgs) }, kind) }
        | _ -> { expr with Node = TBjo(selectIn registry true body, kind) }

    | TLoop(members, bodyOpt) ->
        match bodyOpt with
        | None ->
            let members = members |> List.map (fun m -> { m with Body = descend m.Body })
            { expr with Node = TLoop(members, None) }
        | Some body ->
            let inlined = LoopLowering.isInlinedLoop members body

            if inlined then
                // A `while` in the enclosing member, which is the member's own
                // colour and nothing to decide.
                let members = members |> List.map (fun m -> { m with Body = selectIn registry allowed m.Body })
                { expr with Node = TLoop(members, Some(descend body)) }
            else
                // C# local functions, and so the same question a body-local
                // `defun` asks — answered the same optimistic way. See
                // `localFun`: the bodies are selected as though suspending were
                // allowed and whether any of them reached a yield point is the
                // answer.
                //
                // **One colour for the whole group.** Members jump to one
                // another, so a suspending member makes suspenders of its
                // siblings whether or not their own bodies await; and where the
                // group has cross-member jumps it is emitted as a single merged
                // method, which can only have one colour anyway.
                //
                // A group that a value use pinned ordinary (see
                // `pinnedOrdinary`) has its bodies selected as ordinary: its
                // calls take the ordinary copies and park, as a pinned
                // body-local `defun`'s do (see `localFun`).
                let names = members |> List.map (fun m -> m.LoopName) |> Set.ofList

                let pinned =
                    (body :: (members |> List.map (fun m -> m.Body)))
                    |> List.exists (pinnedOrdinary names)

                let selected =
                    members
                    |> List.map (fun m -> { m with Body = selectIn registry (allowed && not pinned) m.Body })

                let body = descend body

                let everywhere = body :: (selected |> List.map (fun m -> m.Body))

                let colour =
                    if
                        allowed
                        && not pinned
                        && selected |> List.exists (fun m -> TypeVisitor.reachesAwait m.Body)
                    then
                        EAsync
                    else
                        ESync

                // The emitters read the member; the call sites read the *type*
                // of the name they call, which is the arrow the binding had
                // before `LoopLowering` dissolved it. Both have to be told, and
                // the cell is what tells the second: it is shared with every
                // reference, so `callSuspends` answers at each call without
                // anything walking out to find them.
                //
                // Both colours, and not only `EAsync`. `descend body` above has
                // already grounded the loop name wherever it is called from,
                // and grounding answers with the *enclosing* member's colour —
                // so inside a bjoroutine an ordinary group is left with callers
                // awaiting a member emitted without `async`.
                for e in everywhere do
                    bindCallsTo names colour e

                { expr with Node = TLoop(selected |> List.map (fun m -> { m with Effect = colour }), Some body) }

    | TLet(n, isFun, lf, value, body) ->
        // The scope includes the value, where a recursive function can pass
        // itself.
        let value = if isFun then localFun registry allowed n [ value; body ] value else descend value
        { expr with Node = TLet(n, isFun, lf, value, descend body) }

    | TLetRec(bindings, body) ->
        let bindings =
            bindings
            |> List.map (fun (n, isFun, lf, value) ->
                let scope = body :: (bindings |> List.map (fun (_, _, _, v) -> v))
                n, isFun, lf, (if isFun then localFun registry allowed n scope value else descend value))

        { expr with Node = TLetRec(bindings, descend body) }

    // A method reached through a dictionary, where no implementation is known.
    // The twin is a slot of its own on the interface, so what is chosen is the
    // method *name* — where an ordinary call chooses the callee's.
    | TInterfaceCall(dictType, method, methodType, dict, args) ->
        ground allowed methodType

        let method, methodType =
            if wantsSuspendingCopy methodType then
                Naming.suspendingCopyOf method, recolour EAsync methodType
            else
                method, methodType

        { expr with
            Node = TInterfaceCall(dictType, method, methodType, descend dict, args |> List.map descend) }

    | TApply(target, args, kwArgs) ->
        // The callee's own type, defaulted before it is read: the cell an
        // `-?->` was instantiated to lives in one of its *parameters*, and this
        // is the last point at which anything could still constrain it. The
        // arguments below share that cell through unification, so grounding it
        // here answers for them too — which is why the call is decided before
        // its arguments are walked, and not after.
        ground allowed target.Type

        let target =
            match target.Node with
            // Chosen by what the argument *is*, not by where the call is
            // written. The two copies take different delegate types —
            // `Func<A,B>` against `Func<A,ValueTask<B>>` — so exactly one of
            // them fits the argument, and the enclosing colour has no say.
            //
            // Which means this fires even where an await is illegal, unlike the
            // `defbjouble` case below. That is not an oversight: calling the
            // ordinary copy there would emit C# handing a fiber-returning
            // delegate to a parameter that takes an ordinary one, and a clean
            // rejection from `ColourCheck` is the better of the two.
            | TIdent(name, tyArgs) when wantsSuspendingCopy target.Type ->
                { target with
                    Node = TIdent(Name.ofString(Naming.suspendingCopy (Name.text name)), tyArgs)
                    Type = recolour EAsync target.Type }
            // Look up using the unqualified written name, but preserve any module qualifiers 
            // the call site used. This ensures inlined trait bodies resolve correctly 
            // and get properly mapped to their async counterparts when their effect is `EAsync`.
            | TIdent(name, tyArgs) when allowed ->
                match Map.tryFind (Naming.writtenNameOf name) registry.DoubleDefs with
                // The copy's type is the declared one repainted, which is
                // exactly what `checkDecl` gave the definition itself.
                | Some bjoName ->
                    { target with
                        Node = TIdent(Name.ofString(Naming.requalifyLike (Name.text name) (Name.text bjoName)), tyArgs)
                        Type = recolour EAsync target.Type }
                | None -> descend target
            | _ -> descend target

        { expr with
            Node =
                TApply(
                    target,
                    args |> List.map descend,
                    kwArgs |> List.map (fun (n, v) -> n, descend v)
                ) }

    // A bare name, which is where the last colourless call site was decided by
    // something other than what the reader wrote. See `valueCopy`.
    | _ ->
        match valueCopy registry expr with
        | Some copy -> copy
        | None -> TypeVisitor.mapChildren descend expr

/// A body-local function, and the colour it is emitted in.
///
/// This is the one construct whose colour nothing else can answer. A top-level
/// definition declares it, a lambda takes it from the arrow it is written
/// against, and a generated copy is told — but a local function has no
/// signature to declare anything in, which by this language's own rule leaves
/// it inferred. Here is the only place that knows both halves of the question:
/// what the body reaches, and which C# member the definition lands in.
///
/// **Optimistically, in one pass.** The body is selected as though suspending
/// were allowed and the answer is whether it then holds a yield point. That is
/// enough because both outcomes are well formed, not because the guess is
/// usually right: a suspending copy chosen for a bare name inside a function
/// that turns out ordinary is a `Func<A,ValueTask<B>>` being *built*, and an
/// ordinary C# method builds one perfectly well. Only calling one needs an
/// await — and a call is the very thing that would have made the function
/// async, so the case where the guess would matter cannot arise.
///
/// Sealed as before when the enclosing member is ordinary. There is nothing for
/// a local function to be async *for* there: its caller could not await it. The
/// yield point inside is then a real error, and `ColourCheck` reports it
/// against the local function by name.
///
/// Sealed as well when a use in `scope` pinned it ordinary: the name was
/// passed as a value to a parameter declared `->`. Then its arrow was unified
/// with that parameter's, and the function is a `Func<A,B>` at that call site.
/// Made async, it would be a `ValueTask<T>`-returning local function handed to
/// a `Func<A,B>`, which is a Roslyn error. Calls to it from this member then
/// park instead of suspend. This is the rule a loop group follows; see
/// `pinnedOrdinary`.
and private localFun
    (registry: TraitRegistry)
    (allowed: bool)
    (name: Name)
    (scope: TypedExpr list)
    (value: TypedExpr)
    : TypedExpr =
    match value.Node with
    | TLambda(ps, body) when allowed && not (scope |> List.exists (pinnedOrdinary (Set.singleton name))) ->
        // The body directly, rather than through `selectIn`'s `TLambda` case:
        // that case reads the colour off the arrow to decide how to walk the
        // body, and the arrow is precisely what is not decided yet.
        let selected = selectIn registry true body

        let colour =
            if TypeVisitor.reachesAwait selected then EAsync else ESync

        // Over whatever is there, for the reason the loop group's write-back
        // is: a reference walked before this decision was grounded to the
        // enclosing member's colour, and this is the answer it should have got.
        setColour colour value.Type

        // A loop that becomes a `while` in this function has this function's
        // colour. The body was selected as though it suspends, so the loop's
        // name was grounded to the suspending colour, and an ordinary function
        // must not await its own `while`.
        if colour = ESync then
            bindCallsTo (inlinedLoopNames selected) ESync selected

        // Grounded in the colour just decided rather than the enclosing one:
        // whatever is still open in this arrow belongs to *this* member, and it
        // is this member's colour that answers for it.
        ground (colour = EAsync) value.Type

        { value with Node = TLambda(ps, selected) }

    | _ -> selectIn registry false value

/// Runs unconditionally: there used to be a short circuit when no `defbjouble`
/// was in scope, and a `-?->` needs no `defbjouble` anywhere to want its copy.
let selectDoubles (registry: TraitRegistry) (decls: TDecl list) : TDecl list =
        decls
        |> List.map (
            TypeVisitor.mapDeclWithContext (fun owner e ->
                let allowed =
                    match owner with
                    | TDefun(_, _, _, _, _, _, effect, _, _) -> pruneEffect effect = EAsync
                    | _ -> false

                selectIn registry allowed e)
        )

/// Drops the inferred copies that turned out never to suspend, and points every
/// call to one back at the definition it was copied from.
///
/// `ColourTwins.expandReachingDefuns` copies by name, before there are types,
/// so a copy can come out awaiting nothing: `vec->list` reaches `vec-for-each`,
/// a `defbjouble`, but hands it an ordinary lambda and so gets its ordinary
/// body. Such a copy is an async method for no yield point, and it spreads: it
/// is published as a double, so every importer calling it is copied in turn.
///
/// A copy is kept when its body awaits something other than a call to another
/// copy that is not kept — the least fixpoint, so that copies calling only one
/// another go together. One referenced as a value is kept whatever it does:
/// its delegate's type was settled by what it was handed to.
///
/// Answers the names of the dropped copies, which the registry has to forget.
let pruneIdleCopies (registry: TraitRegistry) (decls: TDecl list) : TDecl list * Set<Name> =
    let originals =
        registry.DoubleDefs
        |> Map.toSeq
        |> Seq.filter (fun (_, copy) -> Set.contains copy registry.InferredCopies)
        |> Seq.map (fun (original, copy) -> copy, original)
        |> Map.ofSeq

    let rec copiesIn (decl: TDecl) =
        match decl with
        | TDefun(name, _, _, kwArgs, _, _, _, body, _) when Map.containsKey name originals ->
            [ name, body :: (kwArgs |> List.map (fun (_, _, e) -> e)) ]
        | TModule(_, inner, _) -> inner |> List.collect copiesIn
        | _ -> []

    let copies = decls |> List.collect copiesIn |> Map.ofList

    let valueUses = System.Collections.Generic.HashSet<Name>()

    let rec scan (expr: TypedExpr) =
        match expr.Node with
        | TApply({ Node = TIdent _ }, args, kwArgs)
        | TBjo({ Node = TApply({ Node = TIdent _ }, args, kwArgs) }, _) ->
            args |> List.iter scan
            kwArgs |> List.iter (snd >> scan)
        | TIdent(name, _) -> valueUses.Add(Naming.writtenNameOf name) |> ignore
        | _ -> TypeVisitor.iterChildren scan expr

    if not copies.IsEmpty then
        for d in decls do
            d
            |> TypeVisitor.mapDecl (fun e ->
                scan e
                e)
            |> ignore

    let mutable kept =
        copies |> Map.toSeq |> Seq.map fst |> Seq.filter valueUses.Contains |> Set.ofSeq

    let mutable changed = true

    while changed do
        changed <- false

        let idle (name: Name) =
            Map.containsKey name copies && not (Set.contains name kept)

        for KeyValue(name, exprs) in copies do
            if not (Set.contains name kept) && exprs |> List.exists (TypeVisitor.reachesAwaitExcept idle) then
                kept <- Set.add name kept
                changed <- true

    let dropped = copies |> Map.toSeq |> Seq.map fst |> Seq.filter (fun n -> not (Set.contains n kept)) |> Set.ofSeq

    if dropped.IsEmpty then
        decls, dropped
    else
        let redirect (expr: TypedExpr) =
            match expr.Node with
            | TApply({ Node = TIdent(name, tyArgs) } as target, args, kwArgs) when
                Set.contains (Naming.writtenNameOf name) dropped
                ->
                let original = Name.ofString(Naming.requalifyLike (Name.text name) (Name.text originals[Naming.writtenNameOf name]))

                let target =
                    { target with
                        Node = TIdent(original, tyArgs)
                        Type = recolour ESync target.Type }

                { expr with Node = TApply(target, args, kwArgs) }
            | _ -> expr

        let rec keep (decls: TDecl list) =
            decls
            |> List.choose (function
                | TDefun(name, _, _, _, _, _, _, _, _) when Set.contains name dropped -> None
                | TModule(name, inner, r) -> Some(TModule(name, keep inner, r))
                | d -> Some d)

        keep decls |> List.map (TypeVisitor.mapDecl (TypeVisitor.mapExpr redirect)), dropped

/// Reports every suspending body that can reach a call which parks its thread.
///
/// A warning rather than an error, and that is the whole design: parking is
/// legal, sometimes deliberate, and always the programmer's call. What it is
/// not is *visible* — so this says it, names the path, and gets out of the way.
///
/// # Two kinds of suspending body, and only one of them was written
///
/// Every node with an `EAsync` effect is a candidate, and since layer 4 that
/// includes the *generated copies*: a `defun` whose call graph reaches a
/// `defbjouble` has one, and a copy whose leaf could not be reached in its
/// suspending form parks exactly as the original does.
///
/// Reporting those is right — a bjoroutine calling that `defun` gets the copy,
/// so the parking is real — but calling the definition a bjoroutine is not. The
/// reader wrote `defun`, `humanize` strips `__bjo` before this prints, and the
/// message would be telling them their `defun` is something it is not. That is
/// worse than saying nothing: it teaches a model of the language in which
/// `defun` and `defbjo` are not the distinction they are.
///
/// The advice has to differ too, and for a reason with teeth: the fix offered to
/// a bjoroutine is `(sync (blocking ...))`, and `sync` is a yield point, so it
/// cannot be written in the `defun` body a copy is made from. Offering it would
/// be the "lint that fires on its own advice" trap with the advice unfollowable
/// as well.
let lint (registry: TraitRegistry) (decls: TDecl list) : unit =
    let nodes, blocked = analyse registry decls

    for n in nodes do
        if n.Effect = EAsync then
            match Map.tryFind n.Name blocked with
            | Some w ->
                let path = String.concat " -> " w.Path
                let parks = "A parked thread is one the scheduler cannot hand to another fiber: nothing else runs on it until the call returns."

                // A lambda around the call is only the culprit when the leaf has
                // a suspending copy for its keyword to have declined. Where
                // there is none — an ordinary blocking builtin — repainting the
                // lambda moves nothing off the thread, and the advice would be
                // a detour ending where it started.
                //
                // Not asked of a leaf the lambda was *handed* to, because there
                // is nothing here to ask: that copy is generated in the module
                // that declared the `-?->`, and `GeneratedCopies` holds only
                // this module's. The advice names the condition instead —
                // "wherever the parameter it fills is declared -?->" — which
                // the reader can see and the type checker enforces, so
                // following it where it does not apply costs a rejected
                // compile rather than a wrong program.
                let hasTwin = Map.containsKey (Naming.writtenNameOf w.Leaf) registry.DoubleDefs

                let whyTheLambda =
                    "A lambda's colour is the keyword it was written with, never the colour of the body around it, so an ordinary one selects the parking copy of everything it reaches."

                let lambdaFix =
                    match w.Culprit with
                    | InsideOne when hasTwin ->
                        Some
                            $" The call is inside an ordinary (fun ...) written as an argument. %s{whyTheLambda} Writing (bjoroutine ...) there selects the suspending copy of '%s{Name.text w.Leaf}' instead, wherever the parameter it fills is declared -?->."
                    | HandedOne ->
                        Some
                            $" The call is given an ordinary (fun ...) as an argument, and that is what selected this copy of '%s{Name.text w.Leaf}'. %s{whyTheLambda} Writing (bjoroutine ...) there selects the suspending copy instead, wherever the parameter it fills is declared -?->."
                    | InsideOne
                    | NoLambda -> None

                let message =
                    if Set.contains n.Name registry.GeneratedCopies then
                        $"'%s{Name.text n.Name}' is not a bjoroutine, but the suspending copy of it that a bjoroutine's call reaches still parks the thread it runs on: calling '%s{Name.text w.Leaf}' at %s{formatPos w.Where} does.\n  %s{path}\n  %s{parks} The copy is this same body, and nothing along that path could be given its suspending form here — either a callee has none, or the call sits somewhere an await is illegal, such as a (seq ...) body. Move the call out of whatever sealed it, or write the suspending version by hand with (defbjo ...)."
                    elif lambdaFix.IsSome then
                        $"'%s{Name.text n.Name}' is a bjoroutine, and calling '%s{Name.text w.Leaf}' at %s{formatPos w.Where} parks the thread it runs on.\n  %s{path}\n  %s{parks}%s{lambdaFix.Value}\n  Failing that, move the wait off the fiber with (sync (blocking (fun () ...)))."
                    else
                        $"'%s{Name.text n.Name}' is a bjoroutine, and calling '%s{Name.text w.Leaf}' at %s{formatPos w.Where} parks the thread it runs on.\n  %s{path}\n  %s{parks} Move the wait off the fiber with (sync (blocking (fun () ...))), or use an operation that suspends rather than waits."

                Diagnostics.warn message
            | None -> ()

// ---------------------------------------------------------------------------
// Module initialisers
// ---------------------------------------------------------------------------

/// Where code of a module can go to another thread: the first name of the
/// module found inside a lambda or a `(bjo ...)`, or a function of the module
/// given as a value, and the path of the module's functions to it.
type private Handoff =
    { Name: Name
      Where: Range
      Path: string list }

/// The first handoff in `expr` itself, and the functions of the module that
/// `expr` calls outside of a lambda.
///
/// `(bjo (f x))` runs `f` in the fiber, but `x` is evaluated by the caller
/// before the fiber starts, as `Codegen` emits it. Thus only the callee of
/// such a call is code given to the fiber.
let private scanHandoff (own: Set<Name>) (ownFuns: Set<Name>) (expr: TypedExpr) =
    let mutable found: (Name * Range) option = None
    let calls = ResizeArray<Name>()

    let rec walk (inClosure: bool) (e: TypedExpr) =
        if found.IsNone then
            match e.Node with
            | TBjo({ Node = TApply(callee, args, kwArgs) }, _) ->
                match callee.Node with
                | TIdent _ -> walk true callee
                | _ -> walk inClosure callee

                args |> List.iter (walk inClosure)
                kwArgs |> List.iter (snd >> walk inClosure)
            | TLambda(_, body)
            | TBjo(body, _) -> walk true body
            | TIdent(name, _) when Set.contains name own ->
                if inClosure || Set.contains name ownFuns then
                    found <- Some(name, e.Range)
            | TApply({ Node = TIdent(name, _) }, args, kwArgs) when not inClosure && Set.contains name ownFuns ->
                calls.Add name
                args |> List.iter (walk false)
                kwArgs |> List.iter (snd >> walk false)
            | _ -> TypeVisitor.iterChildren (walk inClosure) e

    walk false expr
    found, List.ofSeq calls

/// Refuses a module-level definition whose initialiser waits for another
/// thread or fiber while it gives code of the same module to one.
///
/// A module's definitions are initialised in the static constructor of its
/// C# class. While the constructor runs, .NET stops every other thread that
/// uses the class, its functions included, until the constructor ends. If
/// the constructor waits for such a thread, both wait for ever: `with-scope`
/// waits for its fibers by design, so a scope does not prevent it. A fiber
/// stopped by .NET is not at a wait of Bjolang, so the fiber trace cannot show
/// it either; the compiler refuses the program instead.
///
/// The two halves are not equally cautious. The initialiser waits only where
/// it calls a wait itself, outside of lambdas (see `scanWaits`): the body of a
/// `deftest` is a lambda that is kept, and its waits are not the
/// initialiser's. But the compiler does not know whether a lambda runs on
/// another thread, so any lambda that uses the module is code given to one.
let checkInitialisers (registry: TraitRegistry) (decls: TDecl list) : unit =
    let nodes = decls |> List.collect (waitNodes registry)
    let waiting = reach (fun _ -> true) nodes

    let rec inModule (inner: TDecl list) =
        let ownFuns =
            inner
            |> List.choose (function
                | TDefun(n, _, _, _, _, _, _, _, _) -> Some n
                | _ -> None)
            |> Set.ofList

        let own =
            inner
            |> List.collect (function
                | TDef(n, _, _, _)
                | TDefMutable(n, _, _, _) -> [ n ]
                | TDefTuple(ns, _, _, _) -> ns
                | TDefPattern(_, _, binders, _) -> List.map fst binders
                | _ -> [])
            |> Set.ofList
            |> Set.union ownFuns

        let scans =
            inner
            |> List.choose (function
                | TDefun(n, _, _, kwDefaults, _, _, _, body, _) ->
                    let parts = body :: (kwDefaults |> List.map (fun (_, _, e) -> e))
                    Some(n, parts |> List.map (scanHandoff own ownFuns))
                | _ -> None)

        // The functions of the module that hand code to another thread,
        // directly or through the functions they call.
        let mutable handing =
            scans
            |> List.choose (fun (n, parts) ->
                parts
                |> List.tryPick fst
                |> Option.map (fun (name, where) -> n, { Name = name; Where = where; Path = [ Name.text n ] }))
            |> Map.ofList

        let mutable changed = true

        while changed do
            changed <- false

            for (n, parts) in scans do
                if not (Map.containsKey n handing) then
                    let reached =
                        parts |> List.collect snd |> List.tryPick (fun callee -> Map.tryFind callee handing)

                    match reached with
                    | Some h ->
                        handing <- Map.add n { h with Path = Name.text n :: h.Path } handing
                        changed <- true
                    | None -> ()

        let check (names: Name list) (value: TypedExpr) (r: Range) =
            let shown = names |> List.map Name.text |> String.concat ", "
            let scan = scanWaits registry value

            let wait =
                match scan.Leaves with
                | (leaf, where, _) :: _ -> Some(leaf, where, [ shown; Name.text leaf ])
                | [] ->
                    scan.Calls
                    |> List.tryPick (fun (callee, _) -> Map.tryFind callee waiting)
                    |> Option.map (fun w -> w.Leaf, w.Where, shown :: w.Path)

            let handoff =
                match scanHandoff own ownFuns value with
                | Some(name, where), _ -> Some { Name = name; Where = where; Path = [ shown ] }
                | None, calls ->
                    calls
                    |> List.tryPick (fun callee -> Map.tryFind callee handing)
                    |> Option.map (fun h -> { h with Path = shown :: h.Path })

            match wait, handoff with
            | Some(leaf, waitsAt, waitPath), Some h ->
                let waitChain = String.concat " -> " waitPath
                let handChain = String.concat " -> " h.Path

                Diagnostics.recover "module initialisation" (Some r) () (fun () ->
                    failwithf
                        $"Error at %s{formatPos r}: the initialiser of '%s{shown}' waits for another thread, and gives that thread code of this module.\n  It waits in '%s{Name.text leaf}' at %s{formatPos waitsAt}: %s{waitChain}\n  It gives '%s{Name.text h.Name}' at %s{formatPos h.Where}: %s{handChain}\n  A module's definitions are initialised in the module's .NET static constructor. Until the constructor ends, .NET stops each other thread that uses the module. Thus the initialiser waits for the thread and the thread waits for the initialiser, and the program stops. Do this work in main, or in a function that main calls.")
            | _ -> ()

        for d in inner do
            match d with
            | TModule(_, ds, _) -> inModule ds
            | TDef(n, value, _, r)
            | TDefMutable(n, value, _, r) -> check [ n ] value r
            | TDefTuple(ns, value, _, r) -> check ns value r
            | TDefPattern(_, value, binders, r) -> check (List.map fst binders) value r
            | _ -> ()

    inModule decls
