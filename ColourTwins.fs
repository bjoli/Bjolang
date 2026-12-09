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

/// The two source-to-source passes that give a definition its second colour.
///
/// Both rewrite a `Decl list` before any of it is checked, and both do it as
/// *source* rather than by copying a checked tree: a twin's parameters change
/// colour, and an `Effect` lives in every type on every node of a body, so a
/// substitution after the fact would be a type-level traversal whose every
/// miss is silent. Re-checking the same source against a repainted signature
/// cannot miss one.
module Bjolang.ColourTwins

open Lexer
open Bjolang.Ast
open Bjolang.TypedAST
open Bjolang.ForeignTyping

/// A copy's body with the original's name, where it calls itself, naming the
/// copy. The recursive call of the suspending copy belongs to the copy, and
/// `LoopLowering` turns a tail call into a jump only when it names the
/// function it is in; left naming the original it was a real call into the
/// other body, one awaited fiber per step.
///
/// Only when every use of the name is a call made where the body itself runs.
/// One inside a lambda, a `seq` or a `bjo`, or the name passed as a value, is
/// given its copy by where it stands, and a lambda that has to be ordinary
/// needs the ordinary one, so such a body keeps the original's name.
let private callingItself (name: Name) (body: Expr) : Expr =
    let mutable uses = 0
    let mutable deferred = false

    Ast.freeNamesWith
        (fun n _ guarded ->
            if n = name then
                uses <- uses + 1
                if guarded then deferred <- true)
        false
        Set.empty
        body

    let rec calls (e: Expr) =
        (match e with
         | EApp(EIdent(n, _), _, _) when n = name -> 1
         | _ -> 0)
        + (Ast.exprChildren e |> List.sumBy calls)

    if uses > 0 && not deferred && calls body = uses then
        AlphaRename.renameFree (Map.ofList [ name, Naming.suspendingCopyOf name ]) body
    else
        body

/// Whether a `(by-colour ...)` is written anywhere in `e`.
let rec containsByColour (e: Expr) : bool =
    match e with
    | EApp(EResolved(marker, _), _, _) when marker = byColourMarker -> true
    | ELet(_, _, args, _, _, _, _) when
        args
        |> List.exists (function
            | KeywordArg(_, d) -> containsByColour d
            | _ -> false)
        ->
        true
    | _ -> exprChildren e |> List.exists containsByColour

/// `e` with each `(by-colour (#:sync s) (#:bjo b))` replaced by `s` or `b`, for
/// the colour of the code it stands in. `suspending` is the colour of the
/// enclosing body.
///
/// A lambda has the colour it was written with, a `(bjo ...)` runs on a fiber
/// of its own, and a `(seq ...)` body is never suspending. A body-local
/// `defun` takes the colour of the body around it: its own colour is inferred
/// later, from what its body reaches, and the branch chosen here is what it
/// reaches.
///
/// The inliner also calls it, because a body it splices is source that was
/// recorded before the declarations were resolved.
let rec resolveIn (suspending: bool) (e: Expr) : Expr =
    match e with
    | EApp(EResolved(marker, _), [ syncBody; bjoBody ], _) when marker = byColourMarker ->
        resolveIn suspending (if suspending then bjoBody else syncBody)
    | EFun(args, body, colour, r) -> EFun(args, resolveIn (colour = Suspending) body, colour, r)
    | EBjo(body, kind, r) -> EBjo(resolveIn true body, kind, r)
    | ESeq(body, r) -> ESeq(resolveIn false body, r)
    | _ -> mapExprChildren (resolveIn suspending) e

/// Every `(by-colour ...)` in the declarations replaced by one of its bodies.
///
/// Runs after both expansions, because a copy is made from the same source as
/// the original and has the other colour: the original takes the `#:sync`
/// body and the copy the `#:bjo` one. A top-level `def` runs at module load,
/// which is ordinary.
let rec resolveByColour (decls: Decl list) : Decl list =
    decls
    |> List.map (fun d ->
        match d with
        | DDefun(name, args, body, colour, r) ->
            mapDeclExprs (resolveIn (colour = Suspending)) (DDefun(name, args, body, colour, r))
        | DDefDouble(name, args, syncBody, bjoBody, r) ->
            let resolved = mapDeclExprs (resolveIn false) (DDefDouble(name, args, syncBody, bjoBody, r))

            match resolved with
            | DDefDouble(n, a, s, _, r') -> DDefDouble(n, a, s, resolveIn true bjoBody, r')
            | other -> other
        | DTrait(name, v, arity, assoc, signatures, defaults, clr, supers, r) ->
            DTrait(name, v, arity, assoc, signatures, resolveByColour defaults, clr, supers, r)
        | DImpl(name, target, assoc, constraints, methodWheres, methods, r) ->
            DImpl(name, target, assoc, constraints, methodWheres, resolveByColour methods, r)
        | DDerived inner -> DDerived(List.exactlyOne (resolveByColour [ inner ]))
        // A module's declarations are a group of their own, expanded and
        // resolved when that group is checked. Resolved here, they would lose
        // their `by-colour` before their copies are made.
        | DModule _ -> d
        | _ -> mapDeclExprs (resolveIn false) d)

/// Every `defun` whose signature declares a `-?->` parameter gets a second
/// definition, generated from the same body and checked at the suspending
/// colour. This is monomorphisation: `-?->` promises two copies, and this
/// is where the one that was not written is made.
///
/// Generated as *source*, before anything is checked, rather than by
/// copying the checked tree. The twin's parameters have to change colour,
/// and an `Effect` lives in every type on every node of a body, so a
/// substitution after the fact would be a new type-level traversal — and
/// every occurrence it missed would be silent, because `Codegen` grounds a
/// stray `EPoly` to `ESync` and emits an ordinary body where a suspending
/// one was meant. Re-checking the same source against a repainted
/// signature cannot miss one. It is also what `defbjouble` already does,
/// with the difference that there the second body is written by hand.
///
/// Both copies are made whether or not the suspending one is used. The set
/// is not knowable from this module alone — an importer's call site is the
/// other place it could be demanded from — and the published `-?->` in the
/// signature is what tells that importer the twin exists.
let expandPolymorphicDefuns (decls: Decl list) : Decl list =
    let parameters (ftype: FType) =
        match ftype with
        | TArrow(mandatory, keywords, restOpt, _, _, _) ->
            mandatory @ (keywords |> List.map snd) @ (restOpt |> Option.toList)
        | _ -> []

    let declaresPoly (ftype: FType) =
        parameters ftype
        |> List.exists (function
            | TApp((Name.Is "-?->"), _, _) -> true
            | _ -> false)

    let signatures =
        decls
        |> List.choose (function
            | DSignature(name, ftype, constraints, r) -> Some(name, (ftype, constraints, r))
            | _ -> None)
        |> Map.ofList

    decls
    |> List.collect (fun d ->
        match d with
        // Either definer. A `defbjo` declaring a `-?->` parameter needs the
        // pair for exactly the reason a `defun` does — the two copies take
        // `Func<A,B>` and `Func<A,ValueTask<B>>`, which are unrelated C# types
        // — and the outer arrow is not what differs between them, so the
        // twin keeps the colour the original was written with.
        //
        // Skipping `defbjo` here did not reject the declaration, it emitted
        // one body: the parameter was spelled `Func<A,B>` and the call to it
        // awaited, so the program failed in Roslyn with "'int' does not
        // contain a definition for 'GetAwaiter'". A hole rather than a
        // limitation, and the sort that only shows up in generated C#.
        | DDefun(name, args, body, colour, r) ->
            match Map.tryFind name signatures with
            | Some(ftype, constraints, sigRange) when declaresPoly ftype ->
                // A signature of its own, so that the twin is an ordinary
                // definition from here on: `explicitSigs` reads it,
                // `declaredFunctions` binds it, and exporting and metadata
                // need no case for it.
                //
                // The twin is always `Suspending`: a `-?->` instantiated at
                // the suspending colour means the callback awaits, so the
                // body that calls it has to be able to. For an `Ordinary`
                // original that is a recolour; for a `defbjo` it is what it
                // already was.
                [ d
                  DSignature(Naming.suspendingCopyOf name, suspendingSignature ftype, constraints, sigRange)
                  DDefun(Naming.suspendingCopyOf name, args, callingItself name body, Suspending, r) ]
            | _ -> [ d ]
        | _ -> [ d ])

/// Every `defun` that can *reach* a `defbjouble` gets a suspending copy as
/// well, whether or not it says so.
///
/// This is the half of monomorphisation nobody declares. `-?->` is written
/// down because it changes what a procedure accepts; this changes nothing
/// about the type, only which of two bodies a bjoroutine calls, so there is
/// nothing for an author to say and no reason to make them say it. It is
/// what lets a `defun` that mentions no colour suspend when a bjoroutine
/// calls it, which is the whole point of the exercise.
///
/// The graph is over *names*, on the untyped declarations, because
/// generation has to happen before inference — a copy made afterwards would
/// need its effects substituted into every type on every node, which is the
/// mistake `expandPolymorphicDefuns` exists to avoid. `EffectGraph` builds
/// the real graph, and cannot be used here: it needs types to know what a
/// yield point is.
///
/// So this over-approximates, in the two ways that are safe. A free name is
/// counted as a call even when the value is only passed around, and a call
/// *through* a parameter is not counted at all — the same approximation the
/// blocking lint already makes. Both cost at most a copy nobody calls;
/// neither can produce a wrong one, because a copy is only ever *chosen* by
/// `selectDoubles`, which reads the real types.
let expandReachingDefuns (registry: TraitRegistry) (decls: Decl list) : Decl list * Map<Name, Name> =
    let signatures = System.Collections.Generic.Dictionary<Name, _>()

    for d in decls do
        match d with
        | DSignature(name, ftype, constraints, r) -> signatures[name] <- (ftype, constraints, r)
        | _ -> ()

    /// The names their signature marked `#:sync`.
    ///
    /// `#:sync` cannot be applied to definitions that explicitly declare their 
    /// own color (e.g., `defbjo` or `defbjouble`), as it would create 
    /// conflicting constraints regarding the generation of a second body.
    let syncOnly = System.Collections.Generic.HashSet<Name>()

    for d in decls do
        match d with
        | DSyncOnly(name, r) ->
            let definer =
                decls
                |> List.tryPick (function
                    | DDefun(n, _, _, Suspending, _) when n = name -> Some "defbjo"
                    | DDefDouble(n, _, _, _, _) when n = name -> Some "defbjouble"
                    | _ -> None)

            match definer with
            | Some "defbjouble" ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' is written #:sync, but it is a defbjouble — it has a #:bjo body, written by hand. #:sync says there is to be no second body; delete one of the two."
            | Some d ->
                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: '%s{Name.text name}' is written #:sync, but it is defined with %s{d}, which is the suspending colour. #:sync suppresses the copy an ordinary defun would be given; a bjoroutine has no copy to suppress."
            | None -> ()

            syncOnly.Add name |> ignore
        | _ -> ()

    /// Candidates: an ordinary top-level `defun` with a signature, that is
    /// not itself a generated copy and does not already have one.
    ///
    /// `main` is excluded because a copy is a thing a *call site* chooses,
    /// and the entry point is the one definition with no call site inside
    /// the language: the runtime enters it, and the runtime has one colour.
    /// Its copy is therefore always dead code, and it is loud dead code —
    /// the blocking lint has a node for it, so a `main` reaching anything
    /// that parks reports a body nobody wrote and nobody can reach.
    ///
    /// A `#:sync` function is excluded from candidate generation entirely. 
    /// By never entering `reaching`, the async color is prevented from 
    /// propagating up its call graph.
    let candidates = System.Collections.Generic.Dictionary<Name, DefunArg list * Expr * Lexer.Range>()

    for d in decls do
        match d with
        | DDefun(name, args, body, Ordinary, r) when
            not (Naming.isSuspendingCopy (Name.text name))
            && Name.text name <> "main"
            && not (syncOnly.Contains name)
            && signatures.ContainsKey name
            && not (signatures.ContainsKey(Naming.suspendingCopyOf name))
            ->
            candidates[name] <- (args, body, r)
        | _ -> ()

    /// A `defbjouble` here, or one imported from a dependency. The imported
    /// half is what makes this worth doing at all: the port surface is in
    /// the prelude, so a graph seeded only locally would stop at every call
    /// worth copying.
    let localSeeds = System.Collections.Generic.HashSet<Name>()

    for d in decls do
        match d with
        | DDefDouble(name, _, _, _, _) -> localSeeds.Add name |> ignore
        | _ -> ()

    let isSeed (n: Name) =
        localSeeds.Contains n || Map.containsKey n registry.DoubleDefs

    /// The seeds and candidates each candidate mentions. Computed once: the
    /// fixpoint below only tests membership, and only these names can be in
    /// `seeds` or `reaching`.
    let mentions = ResizeArray<Name * ResizeArray<Name>>(candidates.Count)
    let reaching = System.Collections.Generic.HashSet<Name>()

    for KeyValue(name, (_, body, _)) in candidates do
        if containsByColour body then
            reaching.Add name |> ignore
        else
            let found = ResizeArray<Name>()
            let seen = System.Collections.Generic.HashSet<Name>()

            Ast.freeNamesWith
                (fun n _ _ ->
                    if (isSeed n || candidates.ContainsKey n) && seen.Add n then
                        found.Add n)
                false
                Set.empty
                body

            mentions.Add(name, found)

    // Two points, so a round that adds nothing is the fixpoint and no SCC
    // decomposition is needed — the same argument `EffectGraph` makes.
    // A body that writes a `(by-colour ...)` has two bodies already, one per
    // copy, so it needs its copy whatever it calls.
    let mutable changed = true

    while changed do
        changed <- false

        for i = 0 to mentions.Count - 1 do
            let name, mentioned = mentions[i]

            if not (reaching.Contains name) then
                let mutable hits = false
                let mutable j = 0

                while j < mentioned.Count && not hits do
                    let n = mentioned[j]

                    if isSeed n || reaching.Contains n then
                        hits <- true

                    j <- j + 1

                if hits then
                    reaching.Add name |> ignore
                    changed <- true

    if reaching.Count = 0 then
        decls, Map.empty
    else
        let expanded =
            decls
            |> List.collect (fun d ->
                match d with
                | DDefun(name, args, body, Ordinary, r) when reaching.Contains name ->
                    let twin = Naming.suspendingCopyOf name
                    let ftype, constraints, sigRange = signatures[name]

                    // The *same* signature, unrepainted: `DDefun(..., Suspending,
                    // ...)` recolours the outer arrow on its own, and unlike a
                    // `-?->` there is no parameter whose colour changes.
                    [ d
                      DSignature(twin, ftype, constraints, sigRange)
                      DDefun(twin, args, callingItself name body, Suspending, r) ]
                | _ -> [ d ])

        let mutable twins = Map.empty

        for n in reaching do
            twins <- Map.add n (Naming.suspendingCopyOf n) twins

        expanded, twins
