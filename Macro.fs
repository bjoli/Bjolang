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

module Bjolang.Macro

open System.Collections.Generic
open System.Reflection
open Bjolang.Lexer
open Bjolang.Ast

/// Procedural macros with implicit-renaming hygiene.
///
/// A macro is defined in one module and used from another. Its module is
/// compiled to a `.dll`, loaded into the compiler process, and its transformer
/// invoked by reflection while the *using* module is being parsed. That is the
/// Template Haskell arrangement, and for the same reason: a transformer is
/// ordinary compiled code, so it has to exist before it can run.
///
/// Hygiene is implicit renaming rather than syntax-case. The transformer is
/// handed the form, `inject` and `compare`, and everything it *constructs* is
/// renamed apart from the call site while everything it took from the input is
/// left exactly as written. That gives both halves of what hygiene is for: a
/// binder the template introduces cannot capture a variable the caller wrote,
/// and an identifier the caller wrote still means what it meant where it was
/// written.
///
/// The renaming is a `Gensym.fresh` per template identifier per invocation, so
/// a marked name is a name nothing at the call site can spell. Three
/// consequences, which are the three resolution rules:
///
///   1. If the expansion *binds* the name, ordinary scoping does the work and
///      nothing more is needed. `AlphaRename.freeNames` on the parsed result is
///      exactly the set this did not cover.
///   2. A free marked name that the macro's module exports resolves to
///      `Module_Module::name`, which no local at the call site can shadow.
///   3. Anything else has its mark stripped: a prelude binding, a data
///      constructor, or — via `Hygiene.headName` — a special form, which is what
///      lets a template write `let`, `if` and `->` unchanged. The name becomes
///      an `EResolved` rather than a bare name, so it means what it means at
///      the call site's module level and no local there can take it over. A
///      trait method so dispatches as the trait it belonged to where the
///      template was written: it is published as part of its trait rather than
///      as a binding, so rule 2 has nothing to qualify it to, and `EResolved`
///      is the spelling that stands in for the qualification.

type private Syn = Bjolang.Runtime.Syntax
type private Origin = Bjolang.Runtime.SyntaxOrigin
type private SrcRange = Bjolang.Runtime.SrcRange

/// How deep expansion may nest before it is called a runaway.
///
/// A transformer that expands to a call to itself does not terminate, and
/// nothing else in the compiler would notice: the parser would simply keep
/// going until the stack ran out, with no indication of which macro did it.
///
/// Counted per *call site*, not around the transformer call. The recursion is
/// the parser's — `expand` has returned long before the form it produced is
/// read — so a counter bracketing the invocation is never deeper than one. What
/// does track the nesting is the range, because every node a transformer builds
/// inherits the call site's: a macro that expands to a call to itself expands
/// over and over at one range, and that count is the depth.
let private maxDepth = 100

// ---------------------------------------------------------------------------
// The table
// ---------------------------------------------------------------------------

/// One macro the compilation can call.
type MacroBinding =
    { /// The Bjolang name, as written at a call site.
      Name: Name
      /// The Bjolang module the transformer was defined in. Used to spell
      /// `Module_Module::helper` for rule 2.
      ModuleName: string
      /// The macro's name in `ModuleName`. What a module that exports this
      /// macro again publishes, so its importers find the same transformer.
      Transformer: Name
      /// What that module publishes, and where each one is *defined*. A
      /// template may only name an exported binding of its own module;
      /// anything else has nowhere to resolve to.
      ///
      /// The module is carried rather than assumed to be `ModuleName`, because
      /// a module publishes names it did not define: a facade's re-export
      /// lives in the class of whoever wrote it, and qualifying such a name to
      /// the macro's own module names a member that is not there. `""` is
      /// "this module", which is how a `.dll`'s metadata spells it.
      Exports: Map<Name, string>
      /// The methods of the traits that module *declares*. Rule 3a: a template
      /// calling one of these meant the method, whatever the call site binds.
      /// A trait it merely imports is not in here — see `Todo.org`.
      TraitMethods: Set<Name>
      Method: MethodInfo }

let private table = Compilation.PerDictionary<Name, MacroBinding>()

/// The same, for `def/pattern`.
///
/// A second table rather than a flag, because the two are asked in different
/// positions and a name may be in both: `Cons` is a function in expression
/// position and a constructor in pattern position, and a pattern macro is how a
/// library says the same thing about a name of its own.
let private patternTable = Compilation.PerDictionary<Name, MacroBinding>()

/// The same, for `def/hash-extend`.
///
/// Keyed on the bare name: `#fl(...)` looks up `fl`. A third table because the
/// spelling is its own namespace — `#map` beside the prelude's `map`.
let private hashTable = Compilation.PerDictionary<Name, MacroBinding>()

/// The same, for `def/loop-clause`: a macro for the sequence of a loop's `:for`.
///
/// A table of its own because it is asked in one position only, the head of
/// the sequence in `(:for pat (head ...))`, and is called with the whole
/// clause rather than the sequence form: what it returns is loop clauses.
let private clauseTable = Compilation.PerDictionary<Name, MacroBinding>()

/// The same, for `def/acc-clause`: a macro for the collector of a loop's
/// `:acc`, asked at the head of the collector in `(:acc [acc] (head ...))` and
/// called with the whole clause. A table of its own, so that a clause macro is
/// not asked in an `:acc` nor a collector macro in a `:for`.
let private accTable = Compilation.PerDictionary<Name, MacroBinding>()

/// Macros defined by the module currently being parsed.
///
/// They are not in `table` and cannot be: the transformer would have to be
/// compiled before the file defining it has been read. Tracked anyway so that
/// using one says so, rather than failing later with "Unbound variable".
let private localMacros = Compilation.Per<Set<Name>>((fun () -> Set.empty))
let private localPatternMacros = Compilation.Per<Set<Name>>((fun () -> Set.empty))
let private localHashMacros = Compilation.Per<Set<Name>>((fun () -> Set.empty))
let private localClauseMacros = Compilation.Per<Set<Name>>((fun () -> Set.empty))
let private localAccMacros = Compilation.Per<Set<Name>>((fun () -> Set.empty))

let setLocalMacros (names: Set<Name>) = localMacros.Value <- names
let setLocalPatternMacros (names: Set<Name>) = localPatternMacros.Value <- names
let setLocalHashMacros (names: Set<Name>) = localHashMacros.Value <- names
let setLocalClauseMacros (names: Set<Name>) = localClauseMacros.Value <- names
let setLocalAccMacros (names: Set<Name>) = localAccMacros.Value <- names

/// Registers the macros an imported assembly publishes.
///
/// Called from `Pipeline` while the module graph is being built — before the
/// importing module is parsed, which is the whole reason dependency discovery
/// moved ahead of parsing.
let register (binding: MacroBinding) = table[binding.Name] <- binding

let registerPattern (binding: MacroBinding) = patternTable[binding.Name] <- binding

let registerHash (binding: MacroBinding) = hashTable[binding.Name] <- binding

let registerClause (binding: MacroBinding) = clauseTable[binding.Name] <- binding

let registerAcc (binding: MacroBinding) = accTable[binding.Name] <- binding

/// A second spelling of a macro already in the table.
///
/// Answers whether there was one to alias, so that `(:alias ...)` of an
/// ordinary binding can fall through to the type checker. Registered before the
/// module writing the alias is parsed, for the same reason a macro's own name
/// is: the parser has to know a head symbol names a macro at the moment it
/// meets it.
///
/// `ModuleName`, `Exports` and `Method` are the original's — the transformer
/// and the module its templates resolve against do not move.
let private aliasIn (tbl: Dictionary<Name, MacroBinding>) (newName: Name) (oldName: Name) : bool =
    match tbl.TryGetValue oldName with
    | true, binding ->
        tbl[newName] <- { binding with Name = newName }
        true
    | _ -> false

let alias (newName: Name) (oldName: Name) : bool = aliasIn table.Current newName oldName

/// The imported macro a name is bound to, if any. Not the current module's own
/// macros: those have no transformer yet.
let tryImported (name: Name) : MacroBinding option =
    match table.TryGetValue name with
    | true, binding -> Some binding
    | _ -> None

let private tryIn (tbl: Dictionary<Name, MacroBinding>) (name: Name) =
    match tbl.TryGetValue name with
    | true, binding -> Some binding
    | _ -> None

/// The same, for the other four kinds. A hash macro is asked with its bare
/// name, `fl` for `#fl`.
let tryImportedPattern (name: Name) = tryIn patternTable.Current name
let tryImportedHash (name: Name) = tryIn hashTable.Current name
let tryImportedClause (name: Name) = tryIn clauseTable.Current name
let tryImportedAcc (name: Name) = tryIn accTable.Current name

let aliasPattern (newName: Name) (oldName: Name) : bool = aliasIn patternTable.Current newName oldName

let aliasHash (newName: Name) (oldName: Name) : bool = aliasIn hashTable.Current newName oldName

let aliasClause (newName: Name) (oldName: Name) : bool = aliasIn clauseTable.Current newName oldName

let aliasAcc (newName: Name) (oldName: Name) : bool = aliasIn accTable.Current newName oldName

/// Whether a head symbol names a macro — including one a macro wrote.
///
/// The mark is stripped for the same reason `expand` strips it: a recursive
/// macro's call to itself is written in a template, so it arrives renamed. This
/// is what `parseBody` asks before deciding how to read a form, and a recursive
/// macro that expands to a `def` is read wrongly if the answer is no.
let isMacro (name: Name) =
    let known (n: Name) = table.ContainsKey n || Set.contains n localMacros.Value
    known name || known (Hygiene.headName name)

let isPatternMacro (name: Name) =
    let known (n: Name) =
        patternTable.ContainsKey n || Set.contains n localPatternMacros.Value

    known name || known (Hygiene.headName name)

let isClauseMacro (name: Name) =
    let known (n: Name) =
        clauseTable.ContainsKey n || Set.contains n localClauseMacros.Value

    known name || known (Hygiene.headName name)

let isAccMacro (name: Name) =
    let known (n: Name) =
        accTable.ContainsKey n || Set.contains n localAccMacros.Value

    known name || known (Hygiene.headName name)

/// Asked with the bare name, `fl` for `#fl`.
let isHashMacro (name: Name) =
    hashTable.ContainsKey name || Set.contains name localHashMacros.Value

// ---------------------------------------------------------------------------
// Marshalling
// ---------------------------------------------------------------------------

let private toSrcRange (r: Range) =
    SrcRange(r.File, r.Start.Line, r.Start.Column, r.End.Line, r.End.Column, r.Module)

let private ofSrcRange (sr: SrcRange) (fallback: Range) =
    if sr.IsUnset then
        fallback
    else
        { Start = { Line = sr.StartLine; Column = sr.StartColumn }
          End = { Line = sr.EndLine; Column = sr.EndColumn }
          File = sr.File
          Module = if isNull sr.Module then "" else sr.Module }

/// The spelling of a punctuation token, and back again.
///
/// Total in both directions on purpose. A comma is an optional argument
/// separator, `(: name type)` is a signature and `...` is a rest pattern, so a
/// macro's input form may contain any of these — and a marshalling that dropped
/// one would hand the transformer a form the programmer did not write.
let private punctuation =
    [ Comma, ","; CommaAt, ",@"; Colon, ":"; Dot, "."; Spread, "..."; Hash, "#"; Quote, "'"; SynQuote, "#'" ]

let private punctSpelling = punctuation |> List.map (fun (t, s) -> t, s) |> Map.ofList
let private punctToken = punctuation |> List.map (fun (t, s) -> s, t) |> Map.ofList

/// Lifts a form the programmer wrote into `Syntax`.
///
/// Everything is marked `CallSite`: this is the input, and the input is what
/// hygiene leaves alone. Note that the marking has to be a field — `Symbol`
/// interns, so the `x` in the input and an `x` a template builds are the same
/// object and identity cannot tell them apart.
///
/// The one exception is a `ResolvedSymbol`, the `str` or `displayed` of a `#"..."`
/// the reader expanded: it crosses as an ordinary `SSym` marked `Resolved`, so
/// a transformer can match it, splice it and hand it back, and `toSExpr` turns
/// it into the same resolved reference it was.
let rec private ofSExpr (s: SExpr) : Syn =
    let origin =
        match s with
        | SAtom { Token = ResolvedSymbol _ } -> Origin.Resolved
        | _ -> Origin.CallSite

    let node: Syn =
        match s with
        | SAtom { Token = Symbol sym } -> Syn.SSym(BjolangRuntime.Symbol.Intern(Name.text sym))
        | SAtom { Token = ResolvedSymbol sym } -> Syn.SSym(BjolangRuntime.Symbol.Intern(Name.text sym))
        | SAtom { Token = QuotedSymbol sym } -> Syn.SDatum(BjolangRuntime.Symbol.Intern(Name.text sym))
        | SAtom { Token = NumberLit n } -> Syn.SInt(BjoString.Utf8String.FromUtf16 n)
        | SAtom { Token = StringLit str } -> Syn.SStr(BjoString.Utf8String.FromUtf16 str)
        | SAtom { Token = CharLit c } -> Syn.SChar(Bjolang.Runtime.BjoChar(uint c))
        // As the symbol it is spelled with: `Syntax` has no boolean node, and
        // `neverRenamed` below already knows these two names.
        | SAtom { Token = BoolLit b } -> Syn.SSym(BjolangRuntime.Symbol.Intern(if b then "#t" else "#f"))
        | SAtom { Token = Keyword k } -> Syn.SKey(BjolangRuntime.Keyword.Intern(Name.text k))
        | SAtom { Token = t } ->
            match Map.tryFind t punctSpelling with
            | Some spelling -> Syn.SPunct(BjoString.Utf8String.FromUtf16 spelling)
            | None ->
                failwithf
                    $"Cannot hand %A{t} to a macro at %s{Lexer.formatPos (getRange s)}: it is not a form."
        | SList(items, _) ->
            Syn.SList(SchemeList.SchemeList.FromEnumerable(items |> List.map ofSExpr))

    node.WithRange(toSrcRange (getRange s)).WithOrigin(origin)

/// `s` as `Syntax`, as a macro receives it. For `--dump-read`.
let syntaxOfSExpr (s: SExpr) : Syn = ofSExpr s

/// Identifiers a template may write that must keep their spelling.
///
/// Renaming exists for names that can be *bound*, and none of these can be. The
/// parser matches each of them literally, before resolution gets a chance to
/// strip a mark:
///
///   * `_` is the wildcard, in patterns and in `AlphaRename`.
///   * `&`, `&1`, `&2` … are positional placeholders, in `->` and in `#(...)`.
///   * `#t` and `#f` are the boolean literals, and any other `#name` is the
///     head of a hash macro call, looked up by that spelling where the
///     expansion lands.
///   * `=>` separates a loop's clauses from its result, and a `:subloop`
///     form's from its export: a loop a template writes needs it as written.
///
/// Neither a head symbol nor a pattern's constructor needs an entry here:
/// `Hygiene.headName` strips the mark wherever one is dispatched on, which is
/// what lets a template write `let`, `if` and `(Cons a Nil)` unchanged while a
/// call to the macro module's own helper keeps the mark that resolves it.
let private neverRenamed (name: Name) =
    not (AlphaRename.isRenamable name)
    || Name.text name = "=>"
    || (Name.text name).StartsWith "#"
    || (Name.text name).StartsWith "&"

/// Lowers a transformer's result back to a form, renaming as it goes.
///
/// The renaming *is* the hygiene, and it happens here rather than in the
/// transformer: that is what makes it implicit. One memo per invocation, so
/// every occurrence of a template's `tmp` becomes the same fresh name and two
/// invocations of the same macro never share one.
///
/// A node whose range is unset was built by the transformer, and gets the call
/// site's — a constructed node reports where the macro was written, which is
/// the only place a reader can act on. Its code is the macro module's, though,
/// unless `inject` handed it to the call site.
let rec private toSExpr (memo: Dictionary<Name, Name>) (macroModule: string) (callSite: Range) (node: Syn) : SExpr =
    let r =
        if node.Range.IsUnset && node.Origin = Origin.Template then
            { callSite with Module = macroModule }
        else
            ofSrcRange node.Range callSite
    let atom t = SAtom { Token = t; Range = r }

    match node with
    // Back to the token the reader wrote. Neither renamed nor looked up: the
    // name means what it meant at module level, whatever is in scope here.
    | :? Syn.SSym as s when node.Origin = Origin.Resolved -> atom (ResolvedSymbol(Name.ofString s.Item1.Name))

    | :? Syn.SSym as s ->
        let name = Name.ofString s.Item1.Name

        let spelled =
            if node.Origin = Origin.Template && not (neverRenamed name) then
                match memo.TryGetValue name with
                | true, existing -> existing
                | _ ->
                    let fresh = Gensym.fresh (Name.text name)
                    memo[name] <- fresh
                    fresh
            else
                name

        // Back to the token the reader would have produced. Without this a
        // boolean that passed through a macro comes back as a symbol, and a
        // symbol spelled `#t` is not something that reads any more.
        // `neverRenamed` is what guarantees `spelled` is still the original.
        match spelled with
        | (Name.Is "#t") -> atom (BoolLit true)
        | (Name.Is "#f") -> atom (BoolLit false)
        | _ -> atom (Symbol spelled)

    | :? Syn.SDatum as d -> atom (QuotedSymbol(Name.ofString d.Item1.Name))
    | :? Syn.SInt as n -> atom (NumberLit(n.Item1.ToString()))
    | :? Syn.SStr as s -> atom (StringLit(s.Item1.ToString()))
    | :? Syn.SChar as c -> atom (CharLit(int c.Item1.Value))
    | :? Syn.SKey as k -> atom (Keyword(Name.ofString k.Item1.Name))
    | :? Syn.SPunct as p ->
        match Map.tryFind (p.Item1.ToString()) punctToken with
        | Some t -> atom t
        | None -> failwithf $"A macro produced the punctuation '%s{p.Item1.ToString()}' at %s{Lexer.formatPos r}, which does not read."
    | :? Syn.SList as l -> SList(l.Item1 |> Seq.map (toSExpr memo macroModule callSite) |> List.ofSeq, r)
    | _ -> failwithf $"A macro produced a syntax node the compiler does not know at %s{Lexer.formatPos r}."

// ---------------------------------------------------------------------------
// What the transformer is given
// ---------------------------------------------------------------------------

/// `inject`: an identifier that will *not* be renamed, so it binds at the call
/// site. The one deliberate hole in hygiene, and the only way to make one.
let private inject =
    System.Func<BjolangRuntime.Symbol, Syn>(fun sym -> (Syn.SSym sym).WithOrigin(Origin.CallSite))

/// `compare`: are these two identifiers the same one?
///
/// Base-name equality after mark stripping, and not more. At parse time there
/// is no call-site scope to consult, so `(compare (car clause) #'else)` is true
/// when the caller wrote `else` even if the caller had locally rebound it. That
/// covers the `cond`-like idiom this exists for; it is not denotational
/// equality and does not claim to be.
let private compareIdent =
    System.Func<Syn, Syn, bool>(fun a b ->
        let an = a.IdentifierName
        let bn = b.IdentifierName
        not (isNull an) && not (isNull bn) && Gensym.baseName an = Gensym.baseName bn)

// ---------------------------------------------------------------------------
// Resolution
// ---------------------------------------------------------------------------

/// Rules 2 and 3, applied to whatever rule 1 did not cover.
///
/// `freeNames` is the whole of rule 1: a name the expansion binds is not free,
/// so it keeps its fresh spelling and ordinary scoping has already made it
/// uncapturable. What comes back free is what has to be resolved somewhere
/// else.
///
/// `bound` is what the caller already knows to be bound, and is empty
/// everywhere an expansion lands inside an expression. Declaration position is
/// the exception: a spliced group's binders are not inside anything, so
/// `Ast.boundNames` collects them and hands them over — without which rule 1
/// could not apply to a `(begin (def x 0) (defun (f) x))` at all.
let private resolveIntroduced
    (binding: MacroBinding)
    (memo: Dictionary<Name, Name>)
    (bound: Set<Name>)
    (e: Expr)
    : Expr =
    if memo.Count = 0 then
        e
    else

    // Fresh spelling back to what the template wrote.
    let introduced = memo |> Seq.map (fun kv -> kv.Value, kv.Key) |> Map.ofSeq

    let subst =
        AlphaRename.freeNames bound e
        |> Seq.choose (fun n ->
            match Map.tryFind n introduced with
            | None -> None
            | Some original ->
                match Map.tryFind original binding.Exports with
                | Some home ->
                    // Rule 2. Qualified, so a local of the same name at the
                    // call site cannot take it over.
                    //
                    // Qualified to the module that *defines* it rather than to
                    // the macro's own. The two differ when the macro's module
                    // re-exported the name, and the difference was invisible
                    // until one did: a facade generates no member, so
                    // `Facade_Module::name` is a spelling nothing answers to.
                    let home = if home = "" then binding.ModuleName else home

                    Some(n, Name.ofString(Naming.qualifiedBinding home (Name.text original)))
                | None ->
                    // Rule 3. A prelude binding, a data constructor, an
                    // operator, or a special form that reached here as an
                    // identifier — none of which has a module to qualify to.
                    Some(n, original))
        |> Map.ofSeq

    // Every name rule 3 strips is resolved, not left bare: an `EResolved`
    // means what the name means at the call site's module level, which a local
    // there cannot take over. A bare name was captured by any local of that
    // name, so `(let ((string-append ...)) (joined a b))` called the local. A
    // trait method resolves this way as well, which is rule 3a. Keyed on the
    // fresh spelling because that is what the expression still holds — `subst`
    // is what turns it back.
    //
    // A builtin too: `Normalize` renames a local of a builtin's name, so the
    // builtin's bare name is the only one left.
    let resolved =
        subst
        |> Map.toSeq
        |> Seq.filter (fun (_, original) -> not (Map.containsKey original binding.Exports))
        |> Seq.map fst
        |> Set.ofSeq

    AlphaRename.renameFreeResolving resolved subst e

// ---------------------------------------------------------------------------
// Expansion
// ---------------------------------------------------------------------------

/// How many times each macro has expanded at each call site.
///
/// See `maxDepth`: this is what stands in for a depth counter, because the
/// nesting happens in the parser rather than inside the call this module makes.
let private expansions = Compilation.PerDictionary<string * Range, int>()

/// Every place a macro expanded in this compilation, as file, start and end.
/// Each node an expansion builds carries the call site's range, so a form at
/// one of these was written by a macro rather than by the program.
let expansionSites () : Set<string * Position * Position> =
    expansions.Keys |> Seq.map (fun (_, r) -> r.File, r.Start, r.End) |> Set.ofSeq

/// Called with every expansion as it is made: the macro's name, the call
/// site, the form expanded, what it expanded to, and each name hygiene renamed
/// in it, fresh spelling to the one the template wrote. For a host that shows
/// expansions, such as a language server; unset, nothing is kept.
///
/// An expansion that is itself a macro call expands again at the same call
/// site, since a template's nodes carry the site's range, so one call can be
/// observed several times, each a step further.
let observe = Compilation.Per<(Name -> Range -> SExpr -> SExpr -> Map<Name, Name> -> unit) option>((fun () -> None))

/// Expands one form against one table.
///
/// `what` names the kind in a diagnostic, and is the whole of the difference
/// between an expression macro and a pattern macro: the same marshalling, the
/// same hygiene, the same depth guard, the same wrapping of a transformer's own
/// failure.
let private expandIn
    (tbl: Dictionary<Name, MacroBinding>)
    (local: Set<Name>)
    (what: string)
    (form: SExpr)
    (head: Name)
    (callSite: Range)
    : Expansion option =
    // A macro call written by another macro arrives renamed. Rule 3 again,
    // and the same stripping the parser does for a special form.
    let key =
        if tbl.ContainsKey head then Some head
        else
            let stripped = Hygiene.headName head
            if tbl.ContainsKey stripped then Some stripped else None

    // A macro this very module defines. Not an expansion — its transformer
    // does not exist yet — but saying so beats the "Unbound variable" that
    // would otherwise arrive several passes later.
    if key.IsNone && Set.contains head local then
        failwithf
            $"'%s{Name.text head}' is a %s{what} defined in this module, and a %s{what} cannot be used where it is defined, at %s{Lexer.formatPos callSite}. Its transformer runs inside the compiler, so it has to be compiled before whatever uses it is read — which cannot be true of the file it is written in. Move it to a module of its own and import that. An (include ...) will not do: an included file becomes part of this one."

    match key with
    | None -> None
    | Some key ->
        // Written as it is, so written by the program. A call another macro
        // wrote arrives renamed, and means the macro its author meant.
        if key = head then
            Diagnostics.refuseAmbiguous Diagnostics.ValueName callSite (Name.text head)

        let binding = tbl[key]

        // A macro *may* expand to a call to itself — that is how a form of
        // any length is taken apart, and each round is one level. This is
        // where it stops being that.
        let site = ($"%s{what}:%s{Name.text binding.Name}", callSite)

        let seen =
            match expansions.TryGetValue site with
            | true, n -> n
            | _ -> 0

        if seen >= maxDepth then
            failwithf
                $"'%s{Name.text binding.Name}' has expanded %d{maxDepth} times at %s{Lexer.formatPos callSite}, which is as far as expansion goes. A transformer that expands to a call to itself on the same input does not terminate; one that recurses on a smaller form does, so check that this one is taking something off."

        expansions[site] <- seen + 1

        let result =
            try
                binding.Method.Invoke(null, [| box (ofSExpr form); box inject; box compareIdent |]) :?> Syn
            with :? TargetInvocationException as ex ->
                // The transformer's own failure, not ours. Unwrapped,
                // because the reflection frame in the middle says nothing a
                // reader can use.
                let inner = if isNull ex.InnerException then ex :> exn else ex.InnerException

                failwithf
                    $"The %s{what} '%s{Name.text binding.Name}' failed at %s{Lexer.formatPos callSite}: %s{inner.Message}"

        let memo = Dictionary<Name, Name>()
        let expanded = toSExpr memo binding.ModuleName callSite result

        // The parser has to see through these marks when it dispatches a
        // head symbol, and only these: `x__1` is a name a program may
        // define for itself.
        Hygiene.noteIntroduced memo.Values

        match observe.Value with
        | Some f ->
            let renamed = memo |> Seq.map (fun kv -> kv.Value, kv.Key) |> Map.ofSeq
            f binding.Name callSite form expanded renamed
        | None -> ()

        Some
            { Form = expanded
              Resolve = resolveIntroduced binding memo }

/// Expands one form, if its head names a macro.
///
/// Installed as `Hygiene.expandHook`, and reached only after every special form
/// has failed to match — so a macro can never shadow `if`.
let expand (form: SExpr) : Expansion option =
    match form with
    | SList(SAtom { Token = Symbol head } :: _, callSite) -> expandIn table.Current localMacros.Value "macro" form head callSite
    | _ -> None

/// Expands one *pattern*, if its head names a pattern macro.
///
/// Installed as `Hygiene.patternExpandHook`. A bare symbol is a call too — a
/// pattern macro may take no arguments, as `Nil` does — but only a capitalized
/// one: a lowercase symbol in pattern position is a binder, and the table must
/// not be able to claim one.
let expandPattern (form: SExpr) : Expansion option =
    match form with
    | SList(SAtom { Token = Symbol head } :: _, callSite) ->
        expandIn patternTable.Current localPatternMacros.Value "pattern macro" form head callSite
    | SAtom { Token = Symbol head; Range = r } when (Name.text head).Length > 0 && System.Char.IsUpper((Name.text head)[0]) ->
        expandIn patternTable.Current localPatternMacros.Value "pattern macro" form head r
    | _ -> None

/// Expands one `#name(...)` form, if `name` is a hash macro.
///
/// Installed as `Hygiene.hashExpandHook`. The head arrives spelled `#name`, as
/// the lexer made it, and the table is keyed without the `#`. Never renamed
/// (see `neverRenamed`), so there is no mark to strip. `what` is what keeps its
/// depth count apart from an ordinary macro of the same name at one call site.
let expandHash (form: SExpr) : Expansion option =
    match form with
    | SList(SAtom { Token = Symbol head } :: _, callSite) when (Name.text head).StartsWith "#" ->
        expandIn hashTable.Current localHashMacros.Value "hash macro" form (Name.ofString((Name.text head).Substring 1)) callSite
    | _ -> None

/// Expands one loop clause `(:for pat (head ...))`, if `head` is a clause
/// macro. Installed as `Hygiene.clauseExpandHook`. The transformer gets the
/// whole clause, so that it sees the pattern it is to bind; the call site is
/// the clause's range. A head a template wrote arrives renamed, and
/// `expandIn` strips the mark.
let expandClause (form: SExpr) : Expansion option =
    match form with
    | SList([ SAtom { Token = Keyword (Name.Is "for") }; _; SList(SAtom { Token = Symbol head } :: _, _) ], callSite) ->
        expandIn clauseTable.Current localClauseMacros.Value "clause macro" form head callSite
    | _ -> None

/// Expands one loop clause `(:acc [acc] (head ...) [#:when cond])`, if `head`
/// is a collector macro. Installed as `Hygiene.accExpandHook`. The
/// transformer gets the whole clause, name and `#:when` included; the call
/// site is the clause's range.
let expandAcc (form: SExpr) : Expansion option =
    let expandHead head callSite =
        expandIn accTable.Current localAccMacros.Value "collector macro" form head callSite

    match form with
    | SList(SAtom { Token = Keyword (Name.Is "acc") } :: SAtom { Token = Symbol _ } :: SList(SAtom { Token = Symbol head } :: _, _) :: _, callSite)
    | SList(SAtom { Token = Keyword (Name.Is "acc") } :: SList(SAtom { Token = Symbol head } :: _, _) :: _, callSite) ->
        expandHead head callSite
    | _ -> None

/// Installs the expander into the parser. Idempotent.
let install () =
    Hygiene.expandHook <- expand
    Hygiene.patternExpandHook <- expandPattern
    Hygiene.hashExpandHook <- expandHash
    Hygiene.clauseExpandHook <- expandClause
    Hygiene.accExpandHook <- expandAcc
    Hygiene.isClauseMacroName <- isClauseMacro
    Hygiene.isAccMacroName <- isAccMacro
    Hygiene.isMacroName <- isMacro

// ---------------------------------------------------------------------------
// Scoping
// ---------------------------------------------------------------------------

/// Everything the expander knows, as a value.
///
/// Every field belongs to *one* compilation. Which macros exist is decided
/// by that module's imports under that module's modifiers, so a second module
/// compiled in the same process must not inherit them — the symptom otherwise
/// is not an error but a form silently read as a macro call because some other
/// file imported something that publishes that name.
///
/// `Expansions` is in here for a different reason: it is a runaway counter
/// keyed on a call site, and a call site is a file and a line. Leaking one
/// between compilations cannot make a wrong decision, but it never shrinks, and
/// a long-lived process is exactly where that matters.
type State =
    { Bindings: (Name * MacroBinding) list
      PatternBindings: (Name * MacroBinding) list
      HashBindings: (Name * MacroBinding) list
      ClauseBindings: (Name * MacroBinding) list
      AccBindings: (Name * MacroBinding) list
      Local: Set<Name>
      LocalPatterns: Set<Name>
      LocalHashes: Set<Name>
      LocalClauses: Set<Name>
      LocalAccs: Set<Name>
      Expansions: ((string * Range) * int) list }

let emptyState =
    { Bindings = []
      PatternBindings = []
      HashBindings = []
      ClauseBindings = []
      AccBindings = []
      Local = Set.empty
      LocalPatterns = Set.empty
      LocalHashes = Set.empty
      LocalClauses = Set.empty
      LocalAccs = Set.empty
      Expansions = [] }

let snapshot () : State =
    { Bindings = table |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq
      PatternBindings = patternTable |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq
      HashBindings = hashTable |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq
      ClauseBindings = clauseTable |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq
      AccBindings = accTable |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq
      Local = localMacros.Value
      LocalPatterns = localPatternMacros.Value
      LocalHashes = localHashMacros.Value
      LocalClauses = localClauseMacros.Value
      LocalAccs = localAccMacros.Value
      Expansions = expansions |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq }

let restore (state: State) : unit =
    table.Clear()

    for (name, binding) in state.Bindings do
        table[name] <- binding

    patternTable.Clear()

    for (name, binding) in state.PatternBindings do
        patternTable[name] <- binding

    hashTable.Clear()

    for (name, binding) in state.HashBindings do
        hashTable[name] <- binding

    clauseTable.Clear()

    for (name, binding) in state.ClauseBindings do
        clauseTable[name] <- binding

    accTable.Clear()

    for (name, binding) in state.AccBindings do
        accTable[name] <- binding

    localMacros.Value <- state.Local
    localPatternMacros.Value <- state.LocalPatterns
    localHashMacros.Value <- state.LocalHashes
    localClauseMacros.Value <- state.LocalClauses
    localAccMacros.Value <- state.LocalAccs
    expansions.Clear()

    for (site, count) in state.Expansions do
        expansions[site] <- count
