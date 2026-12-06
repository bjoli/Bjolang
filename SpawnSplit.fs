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

/// The operands of a spawned call, bound in the spawning fiber.
///
/// `(spawn (f a b))` evaluates `f`, `a` and `b` in the spawning fiber and makes
/// only the call in the new one (see `Codegen`'s `TBjo`). Which forms count as
/// a call is decided here, on the checked tree, before any optimization:
///
/// - A call to a function or a trait method (`TApply`, `TTraitCall`) is split:
///   each operand is bound to a local outside the spawn, in the order the call
///   evaluates them (a callee that is not a name, the arguments, the keyword
///   arguments), and the call is rebuilt over those locals.
/// - Any other body runs in the new fiber as a whole.
///
/// Before this pass, `Codegen` made the split on the tree it was given. A trait
/// method call that `TraitInline` spliced was no longer a call there, so
/// whether `(spawn (ignore (force x)))` ran `force` in the parent depended on
/// inlining.
module Bjolang.SpawnSplit

open Bjolang.TypedAST

/// Whether `expr` has no effect and no value that can change: binding it to a
/// local first would change nothing.
let private isConstant (expr: TypedExpr) : bool =
    match expr.Node with
    | TInt _
    | TBool _
    | TString _
    | TChar _
    | TKeyword _
    | TSymbol _ -> true
    | _ -> false

/// `spawn` with the operands of its call bound to locals around it. Returns the
/// node unchanged unless it is a spawned call with an operand to bind.
let private splitSpawn (expr: TypedExpr) : TypedExpr =
    let bindings = ResizeArray<Name * TypedExpr>()

    let bound (operand: TypedExpr) : TypedExpr =
        if isConstant operand then
            operand
        else
            let name = Gensym.fresh "spawnarg"
            bindings.Add(name, operand)
            { operand with Node = TIdent(name, []) }

    let rebuilt =
        match expr.Node with
        | TBjo({ Node = TApply(callee, args, kwArgs) } as call, kind) ->
            let callee =
                match callee.Node with
                | TIdent _ -> callee
                | _ -> bound callee

            let args = args |> List.map bound
            let kwArgs = kwArgs |> List.map (fun (n, e) -> n, bound e)
            Some { expr with Node = TBjo({ call with Node = TApply(callee, args, kwArgs) }, kind) }
        | TBjo({ Node = TTraitCall(tref, args, kwArgs) } as call, kind) ->
            let args = args |> List.map bound
            let kwArgs = kwArgs |> List.map (fun (n, e) -> n, bound e)
            Some { expr with Node = TBjo({ call with Node = TTraitCall(tref, args, kwArgs) }, kind) }
        | _ -> None

    match rebuilt with
    | Some spawn when bindings.Count > 0 ->
        Seq.foldBack
            (fun (name, value: TypedExpr) (body: TypedExpr) ->
                { Type = body.Type
                  Range = value.Range
                  Node = TLet(name, false, noParams, value, body) })
            bindings
            spawn
    | _ -> expr

/// Whether `name` is a local that `split` bound.
let isSpawnOperand (name: Name) : bool = Gensym.baseName (Name.text name) = "spawnarg"

/// `expr` with the operands of every spawned call in it bound in the spawning
/// fiber. Idempotent: a bound operand is a name, which is bound again only as
/// a copy of itself, so a call whose operands are all `split`'s locals is left
/// alone.
let rec split (expr: TypedExpr) : TypedExpr =
    let expr = TypeVisitor.mapChildren split expr

    let isBound (a: TypedExpr) =
        match a.Node with
        | TIdent(n, []) -> isSpawnOperand n
        | _ -> isConstant a

    let allBound (args: TypedExpr list) (kwArgs: (Name * TypedExpr) list) =
        List.forall isBound args && List.forall (snd >> isBound) kwArgs

    match expr.Node with
    | TBjo({ Node = TApply({ Node = TIdent _ }, args, kwArgs) }, _) when allBound args kwArgs -> expr
    | TBjo({ Node = TTraitCall(_, args, kwArgs) }, _) when allBound args kwArgs -> expr
    | TBjo _ -> splitSpawn expr
    | _ -> expr

/// Runs `split` over every declaration.
let run (decls: TDecl list) : TDecl list =
    decls |> List.map (TypeVisitor.mapDecl split)
