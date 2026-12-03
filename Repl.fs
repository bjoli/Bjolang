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

/// Read, compile, load, print, loop.
///
/// Deliberately not an interpreter. An entry is compiled by the same
/// `runFullFrontendPipeline` a build runs, emitted by the same `Codegen`, and
/// published by the same `Exports.metadata` — so there is no second account of
/// what Bjolang means anywhere in here, and nothing that could drift from the
/// compiler. What this module contributes is a driver: it decides what source
/// an entry becomes, which earlier entries it links, and how the result is
/// shown.
///
/// One assembly per entry. Entry N is written to `Bjo_Repl_N.bjo` in a session
/// directory, compiled to `Bjo_Repl_N.dll`, and loaded; entry N+1 reaches
/// entry N's bindings by importing that `.dll`, which is the ordinary module
/// mechanism and needs nothing of its own. `Codegen` already emits a top-level
/// `def` as a `public static readonly` field and a `defun` as a `public static`
/// method on the module class, which is exactly what an importing entry links
/// against.
///
/// At a terminal an entry is read with a line editor (PrettyPrompt): Tab
/// completes from the names an entry could write, Enter with a bracket open is
/// a newline, and entries are kept across sessions. Piped input is read line
/// by line. `:complete` offers the same completions to a tool outside.
module Bjolang.Repl

open System
open System.IO
open System.Runtime.Loader
open Bjolang.Lexer
open Bjolang.Ast

/// One entry that has been compiled and loaded.
type private Entry =
    { Index: int
      /// Every name a later entry might write that this one answers for — see
      /// `providedNames`. What a later entry looks itself up in.
      Provides: Set<string>
      /// Linked by every later entry regardless — see `isSticky`.
      Sticky: bool
      DllPath: string
      /// What was typed, with its import paths made absolute. What the entry
      /// is compiled from again when the session is reloaded.
      Text: string
      /// A group of definitions rather than an expression: compiled again when
      /// the session is reloaded, where an expression is not run twice.
      Replayed: bool }

/// The load context a session's entries run in, with the modules they import.
///
/// One per *generation* of the session rather than the default context, for
/// the sake of a module edited while the session runs. A context holds one
/// assembly per name and never gives it up, so once an entry has run the old
/// `m.dll`, the rebuilt one cannot be loaded beside it. Starting a new context
/// is what makes the rebuilt one loadable — see `evaluate`.
///
/// The standard library and the runtime are not loaded here. They resolve
/// through the default context, as they would in a program, so every
/// generation shares one copy of them, and with it the session scope and the
/// ports the runtime holds.
///
/// `share` is set in a session that a program hosts (`openHosted`). An
/// assembly the program can load then comes from the program, so an entry and
/// the program share the program's modules and their types. Such a module is
/// not loaded again when it is rebuilt.
type private Generation(directory: string, share: bool) =
    inherit AssemblyLoadContext("Bjolang REPL session", true)

    member _.Share = share

    /// The program's own copy of an assembly, or null when it has none.
    ///
    /// The program's: what its default context has or resolves itself. The
    /// compiler's resolver is off meanwhile, or it would load a module that
    /// only the session imports into the default context, which no
    /// generation can load again once it is rebuilt.
    static member private FromProgram(name: Reflection.AssemblyName) : Reflection.Assembly =
        Pipeline.withoutModuleResolver (fun () ->
            try
                AssemblyLoadContext.Default.LoadFromAssemblyName name
            with
            | :? FileNotFoundException -> null
            | :? FileLoadException -> null)

    /// Can this assembly be rebuilt while the session runs? Everything outside
    /// the standard library can.
    static member Reloadable(dll: string) =
        match Paths.identityOf (Path.ChangeExtension(Path.GetFullPath dll, ".bjo")) with
        | Some identity -> not identity.Root.IsStandardLibrary
        | None -> true

    override this.Load(name: Reflection.AssemblyName) : Reflection.Assembly =
        let simple = name.Name

        match this.Assemblies |> Seq.tryFind (fun a -> a.GetName().Name = simple) with
        | Some loaded -> loaded
        | None ->
            // An entry's assembly is named after the entry, and sits in the
            // session directory. A module's is named after its module key,
            // which only the compiler knows the file of.
            let entry = Path.Combine(directory, simple + ".dll")

            if File.Exists entry then
                this.LoadFromAssemblyPath entry
            else
                match (if share then Generation.FromProgram name else null) with
                | null ->
                    // From its bytes rather than its path. The runtime keeps the
                    // image it mapped for a path, and a module rebuilt at the same
                    // path is then refused as a corrupt copy of the old one.
                    match Pipeline.assemblyPathOf simple with
                    | Some path when Generation.Reloadable path ->
                        use bytes = new MemoryStream(File.ReadAllBytes path)
                        this.LoadFromStream bytes
                    | _ -> null
                | fromProgram -> fromProgram

type private State =
    { Next: int
      /// Import forms typed at the prompt, as written, oldest first.
      ///
      /// Replayed into every subsequent entry rather than remembered as
      /// compiler state. `Session.replEntry` clears the macro table between
      /// entries, so a macro imported at entry 2 is re-registered at entry 3 by
      /// that entry's own import — which is the same path a build takes, and
      /// the reason `(import ...)` at the prompt needs no save/restore of its
      /// own.
      Imports: string list
      /// Signatures typed at the prompt that nothing has defined yet, as
      /// `name, the form as written`.
      ///
      /// A top-level `defun` must have one — `Inference` refuses every name but
      /// `main` without it — and at a prompt the signature and the definition
      /// arrive on separate lines, because a complete form is a complete entry.
      /// So a signature waits for the entry that defines its name, is replayed
      /// into that entry's source, and is then forgotten. Which is what the
      /// same two lines in a file mean.
      Pending: (string * string) list
      /// A signature without a name, typed as an entry of its own. It takes
      /// the name of the definition the next entry starts with, as it would
      /// in a file, so it is put in front of that entry's text.
      Unnamed: string option
      /// Newest first, so the first entry defining a name is the latest one to
      /// have done so.
      Entries: Entry list
      Directory: string
      Generation: Generation
      /// Every module assembly the session's entries were compiled against,
      /// outside the standard library, with the timestamp it had then. One
      /// that has moved since was rebuilt, and the session is reloaded.
      Compiled: Map<string, int64> }

// ---------------------------------------------------------------------------
// Reading
// ---------------------------------------------------------------------------

/// Is there an unclosed bracket?
///
/// Asked of the tokens rather than the characters, so a `(` inside a string or
/// a comment is not one. A text the lexer cannot finish — an unterminated
/// string — is also incomplete, which is what continues the line.
let private incomplete (text: string) : bool =
    try
        let tokens = Lexer.tokenize "<repl>" text

        let depth =
            tokens
            |> List.sumBy (fun t ->
                match t.Token with
                | LParen | LBracket | LBrace -> 1
                | RParen | RBracket | RBrace -> -1
                | _ -> 0)

        depth > 0
    with _ ->
        true

/// Reads one entry, continuing the line while brackets are open.
let private readEntry (prompt: string) (continuation: string) : string option =
    let rec go (acc: string) =
        Console.Out.Write(if acc = "" then prompt else continuation)
        Console.Out.Flush()

        match Console.In.ReadLine() with
        | null -> if acc.Trim() = "" then None else Some acc
        // A command is one line whatever it holds: the text `:complete` is
        // given is an entry cut off at the cursor, and has brackets open.
        | line when acc = "" && line.TrimStart().StartsWith ":" -> Some line
        | line ->
            let text = if acc = "" then line else acc + "\n" + line
            if incomplete text then go text else Some text

    go ""

// ---------------------------------------------------------------------------
// What an entry is
// ---------------------------------------------------------------------------

/// The top-level names a declaration introduces.
///
/// Only what an importing entry can name. `Ast.boundNames` is the neighbour
/// of this and answers a different question — it includes a `defun`'s
/// parameters, because it exists to stop a macro's template capturing one.
let private definedNames (decl: Ast.Decl) : string list =
    match decl with
    | Ast.DDef(n, _, _)
    | Ast.DDefMutable(n, _, _)
    | Ast.DDefun(n, _, _, _, _) -> [ n ]
    | Ast.DDefTuple(names, _, _) -> names
    | Ast.DDefPattern(pattern, _, _) -> Ast.patternBinders pattern
    | Ast.DType(defs, _)
    | Ast.DTypeRec(defs, _) -> defs |> List.map (fun d -> d.Name)
    | Ast.DTrait(n, _, _, _, _, _, _, _, _) -> [ n ]
    | _ -> []

/// Of those, the ones an `(export ...)` demands a signature for.
///
/// A type publishes its declaration and a trait its methods, so neither has a
/// signature to be missing. A binding does.
let private bindingNames (decl: Ast.Decl) : string list =
    match decl with
    | Ast.DType _
    | Ast.DTypeRec _
    | Ast.DTrait _ -> []
    | other -> definedNames other

/// Every name a later entry might write that this one answers for.
///
/// Wider than `definedNames`, and it has to be: a union's cases and a trait's
/// methods are what source actually writes — `(Circle 2.0)`, `(written x)` — and
/// nothing mentions the type or the trait by name at all. They cannot go in the
/// `(export ...)` list, which is why this is a second function rather than one:
/// `(export Circle)` is refused, since a case has no signature and travels with
/// the type that declares it.
let private providedNames (decl: Ast.Decl) : string list =
    match decl with
    | Ast.DType(defs, _)
    | Ast.DTypeRec(defs, _) ->
        defs
        |> List.collect (fun td ->
            td.Name
            :: (match td.Kind with
                | Ast.Union cases ->
                    cases
                    |> List.map (function
                        | Ast.SimpleCase(n, _) -> n
                        | Ast.DataCase(n, _, _) -> n)
                // A record is constructed by its own name, and an opaque type
                // and an alias offer no constructor at all.
                | _ -> []))
    | Ast.DTrait(name, _, _, _, signatures, _, _, _, _) -> name :: List.map (fun (n, _, _) -> n) signatures
    | other -> definedNames other

/// Does this entry have to be linked by every entry after it?
///
/// An impl is not a name. Nothing a later entry writes mentions it, so nothing
/// would pull it in — and a trait method call would then dispatch as though the
/// impl had never been written. So an entry that declares one is linked
/// unconditionally, which is what makes `(impl ...)` at the prompt affect
/// the entries after it.
///
/// The entries *before* it are a different matter and cannot be helped:
/// `Lowering` bakes a dictionary choice into IL, so an impl written at entry 9
/// is not in the code entry 4 already emitted.
let private isSticky (decl: Ast.Decl) : bool =
    match decl with
    | Ast.DImpl _
    | Ast.DImplExtern _
    | Ast.DImplVia _
    | Ast.DInlineImpl _
    | Ast.DTrait _ -> true
    | _ -> false

/// What the user typed, as the compiler reads it.
///
/// `DeclParser.tryParseDeclGroup` is asked rather than the head symbol matched
/// here, so that what counts as a declaration is decided in one place. The
/// *group* form, because a `defun` carrying its own parameter and return types
/// declares a signature as well as a function — and an entry that already has
/// one must not be given a second.
///
/// Run *before* the entry's own session is reset, which is what makes a macro
/// imported by an earlier entry visible: the table still holds what the
/// previous entry's import registered.
type private Shape =
    /// Every form is a declaration: what it defines, and what it only declared
    /// the type of.
    | Definitions of
        defined: string list *
        provided: string list *
        bindings: string list *
        signed: (string * SExpr) list *
        sticky: bool
    /// One form, and it is an expression. Its value is what the prompt shows.
    | Expression
    | Malformed of reason: string

let private shapeOf (forms: SExpr list) : Shape =
    // A signature without a name takes the name of the definition below it,
    // as it does in a file.
    let forms = Parser.nameSignatures forms

    let asDecls (form: SExpr) =
        try
            // A doc declares nothing: the pipeline takes it out and checks it
            // against what the same entry defines.
            if Docs.isDocForm form then
                Some []
            else
                DeclParser.tryParseDeclGroup form
                |> Option.map (List.map (fun d -> d, form))
        with _ ->
            // A declaration whose *body* is malformed still reads as one. The
            // real diagnostic comes from compiling it, where it has a position.
            Some [ Ast.DExport([], getRange form), form ]

    // The forms of a file that `form` is at the top level: a `begin` is its
    // forms, and a macro call its expansion, as `(def/json-type ...)` is a
    // `begin` of a type and its impls. Expanding uses the macros of the
    // session's imports. A macro that raises leaves the form as it is: the
    // compile reports it.
    let rec spliced (form: SExpr) : SExpr list =
        match form with
        // A `begin` a macro wrote arrives renamed.
        | SList(SAtom { Token = Symbol head } :: inner, _) when Hygiene.headName head = "begin" ->
            List.collect spliced inner
        | SList(SAtom { Token = Symbol _ } :: _, _) ->
            match (try Macro.expand form with _ -> None) with
            | Some expansion -> spliced expansion.Form
            | None -> [ form ]
        | _ -> [ form ]

    match forms with
    | [] -> Malformed "nothing to evaluate"
    // Each entry is a module of its own, so a doc of an earlier entry's
    // definition would be a doc of another module's.
    | _ when forms |> List.forall Docs.isDocForm ->
        Malformed
            "(:doc ...) documents what its own entry defines. At the prompt, write it in the same entry as the definition, on the same line or inside (begin ...)."
    | _ ->
        // A `begin` or a macro call whose forms are all declarations is a
        // group of definitions. Otherwise the forms are read as written.
        let parsed =
            let direct = forms |> List.map asDecls

            if direct |> List.forall Option.isSome then
                direct
            else
                let expanded = forms |> List.collect spliced |> Parser.nameSignatures |> List.map asDecls

                if expanded |> List.forall Option.isSome then expanded else direct

        if parsed |> List.forall Option.isSome then
            let decls = parsed |> List.collect Option.get

            // Every signature, including one a `defun` wrote for itself. Which
            // of them is still *waiting* for a definition is decided where they
            // are recorded: one whose name this entry also defines is already
            // beside its function and has nothing to wait for.
            let signed =
                decls
                |> List.choose (function
                    | Ast.DSignature(name, _, _, _), form -> Some(name, form)
                    | _ -> None)

            Definitions(
                decls |> List.collect (fst >> definedNames),
                decls |> List.collect (fst >> providedNames),
                decls |> List.collect (fst >> bindingNames),
                signed,
                decls |> List.exists (fst >> isSticky)
            )
        elif forms.Length = 1 then
            Expression
        else
            Malformed "an entry is either a group of definitions or one expression"

// ---------------------------------------------------------------------------
// Building an entry's source
// ---------------------------------------------------------------------------

/// The two names an expression entry is compiled under.
///
/// `def` rather than `defun`, because a top-level `defun` must carry a
/// signature and the whole point of the wrapper is that the REPL does not know
/// the type. A `def` is inferred, is emitted as a `public static readonly`
/// field, and runs its initializer in the module's static constructor — so
/// reading the field is what evaluates the entry.
///
/// Rendering is `written`, the language's own. The prelude gives it a blanket
/// impl over every type, so there is no value the prompt cannot show and no
/// printer in the compiler to keep in step with the language.
///
/// Two bindings rather than one so that the *type* of the value is still
/// readable off `env` afterwards: `__bjo_show` is a `string` whatever it
/// wrapped, and whether to print at all depends on what `__bjo_value` was.
let private valueName = "__bjo_value"
let private showName = "__bjo_show"

// Keep these two and `anchorName` in sync with `Gensym.compilerWritten`.
// User code may not bind names containing `_`, and that set is what exempts
// the names the REPL generates.

/// Rewrites a relative path in an `(import "...")` to an absolute one.
///
/// At a prompt, "relative" means relative to where the user is standing. An
/// entry is written to a session directory in `/tmp` that they never see and
/// could not have meant, and `(import "helper.bjo")` resolving against *that*
/// is an import error naming a path nobody typed.
///
/// Only string paths. `(import (std prelude))` is a module path, anchored to
/// the installation, and is already independent of anyone's working directory.
///
/// A modifier's path is its first argument. Its other strings are not paths:
/// in `(prefix (std random) "r/")` the prefix stays as written.
///
/// Each path is replaced where it stands, so a string elsewhere in the entry
/// that happens to read the same is left as it was written.
let private absolutizeImports (text: string) (forms: SExpr list) : string =
    let rec paths (s: SExpr) : LexedToken list =
        match s with
        | SAtom({ Token = StringLit _ } as t) -> [ t ]
        | SList(_ :: imported :: _, _) -> paths imported
        | _ -> []

    let relative =
        forms
        |> List.collect (function
            | SList(SAtom { Token = Symbol "import" } :: rest, _) -> rest |> List.collect paths
            | _ -> [])
        |> List.choose (fun t ->
            match t.Token with
            | StringLit p when not (Path.IsPathRooted p) -> Some(t.Range, p)
            | _ -> None)

    // A position's offset into `text`: the lengths of the lines before it,
    // each with its newline, and then its column.
    let lines = text.Split('\n')

    let lineStarts =
        lines |> Array.scan (fun start (line: string) -> start + line.Length + 1) 0

    let offset (p: Position) =
        lineStarts[p.Line - 1] + utf16Index lines[p.Line - 1] p.Column

    let quoted (path: string) =
        "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""

    // From the last to the first, so that a replacement leaves the offsets of
    // the ones before it where they were.
    relative
    |> List.sortByDescending (fun (r, _) -> offset r.Start)
    |> List.fold
        (fun (acc: string) (r, p) ->
            let s, e = offset r.Start, offset r.End
            acc.Substring(0, s) + quoted (Path.GetFullPath p) + acc.Substring e)
        text

/// A binding given to an entry that would otherwise publish nothing.
///
/// `Exports.metadata` writes a module's traits and impls only when the module
/// has a surface to write them onto — an export or a type. An entry that is
/// nothing but `(impl ...)` has neither, so its impl never crossed and a
/// later entry dispatched as though it had not been written. One exported
/// binding is enough to open the metadata block; nothing reads it.
let private anchorName = "__bjo_anchor"

/// The text of `form` as it was written in `text`.
///
/// What it is used for is replaying an `(import ...)` or a `(: f ...)` into a
/// later entry, so it has to be the form alone: a form written on the same
/// line as an import would otherwise be replayed with it, into every later
/// entry, and run again each time.
///
/// The end is found from the tokens: the reader gives a list a range that
/// ends at whatever follows it. A token's columns count the code points before
/// it on its line, and its end is just past its last character.
let private textOf (text: string) (form: SExpr) : string =
    let start = (getRange form).Start
    let tokens = Lexer.tokenize "<repl>" text |> Array.ofList
    let first = tokens |> Array.findIndex (fun t -> t.Range.Start = start)

    let rec closing (i: int) (depth: int) =
        let depth =
            match tokens[i].Token with
            | LParen
            | LBracket
            | LBrace -> depth + 1
            | RParen
            | RBracket
            | RBrace -> depth - 1
            | _ -> depth

        if depth = 0 || i = tokens.Length - 1 then i else closing (i + 1) depth

    let stop = tokens[closing first 0].Range.End
    let lines = text.Split('\n')

    let first = lines[start.Line - 1]
    let last = lines[stop.Line - 1]
    let from = utf16Index first start.Column
    let upTo = utf16Index last stop.Column

    if start.Line = stop.Line then
        first.Substring(from, upTo - from)
    else
        [ yield first.Substring from
          yield! lines[start.Line .. stop.Line - 2]
          yield last.Substring(0, upTo) ]
        |> String.concat "\n"

/// Which earlier entries this one has to link.
///
/// Every symbol the entry mentions, resolved to the newest entry that defines
/// it. Over-approximate on purpose: a local named `x` will pull in an earlier
/// entry that happens to define an `x`, which costs one assembly reference and
/// changes nothing — a `let`-bound `x` shadows the import, as it would shadow
/// any other. Under-approximating is what would be wrong, and cannot happen,
/// since every reference to a binding is a symbol in the text.
///
/// The point of it is that per-entry cost does not grow with session length.
/// Importing all N previous entries would make entry N re-read N sets of
/// metadata; importing only what is named keeps a session flat.
///
/// A name this entry *defines* is never one of them, and that is what makes
/// redefinition work at all. `(defun (f x) (* x 100))` mentions `f`, so without
/// this it would import the earlier entry's `f` alongside defining its own —
/// and the import wins, so redefining a name silently produced the old one.
/// In a file the same text is a definition and, if it calls itself, a
/// recursion; here too.
///
/// Ascending, so that when two entries both define a name the later import
/// wins — the same rule `loadModuleGraph` gives any two plain imports, and what
/// makes an earlier entry's binding visible to a later one.
let private neededEntries (state: State) (defined: string list) (sources: string list) : Entry list =
    let symbolsIn (text: string) =
        try
            Lexer.tokenize "<repl>" text
            |> List.choose (fun t ->
                match t.Token with
                | Symbol name -> Some name
                | _ -> None)
        with _ ->
            []

    let mentioned =
        Set.difference (sources |> List.collect symbolsIn |> Set.ofList) (Set.ofList defined)

    let byName =
        mentioned
        |> Seq.choose (fun name -> state.Entries |> List.tryFind (fun e -> Set.contains name e.Provides))
        |> List.ofSeq

    (byName @ (state.Entries |> List.filter (fun e -> e.Sticky)))
    |> List.distinctBy (fun e -> e.Index)
    |> List.sortBy (fun e -> e.Index)

/// The `.bjo` an entry becomes.
///
/// Imports and exports may sit anywhere in a file, which is what lets them go
/// last: `loadModuleGraph` collects every `(import ...)` in a module before it
/// parses a line of it, which is also what lets a macro be used above the
/// import that brings it in.
/// `publishing` is false for the first of the two passes a definition entry
/// takes: without an `(export ...)` there is nothing demanding a signature, so
/// the entry checks, and what it inferred is what the second pass writes down.
let private entrySource
    (state: State)
    (linked: Entry list)
    (shape: Shape)
    (replayed: string list)
    (publishing: bool)
    (text: string)
    : string =
    let preamble =
        [ yield! state.Imports
          yield! replayed
          for e in linked -> $"(import \"%s{Path.GetFileName e.DllPath}\")" ]

    let trailer =
        match shape with
        | Definitions(defined, _, _, _, sticky) when publishing && (not defined.IsEmpty || sticky) ->
            // Everything an entry defines is exported, whether or not it says
            // so. At a prompt there is no distinction to draw: the module is
            // one line long and its only importer is the next line.
            let anchor = if defined.IsEmpty then [ anchorName ] else []
            let exported = String.concat " " (defined @ anchor)

            [ if not anchor.IsEmpty then
                  yield $"(: %s{anchorName} int)"
                  yield $"(def %s{anchorName} 0)"
              yield $"(export %s{exported})" ]
        | _ -> []

    // What the user typed comes first in both shapes, and everything the REPL
    // adds after it, so that a diagnostic's line number is the line they typed
    // on. An expression starts on line 1. Its closing bracket is on a line of
    // its own, so that a comment at the end of the entry does not swallow it.
    let body =
        match shape with
        | Expression ->
            [ $"(def %s{valueName} %s{text}\n)"
              $"(def %s{showName} (written %s{valueName}))" ]
        | _ -> [ text ]

    String.concat "\n" (body @ preamble @ trailer) + "\n"

// ---------------------------------------------------------------------------
// Showing a value
// ---------------------------------------------------------------------------

/// Does an expression entry have a value worth printing?
///
/// `void` is the interop one — a `set!`, or a call to something that ends in a
/// `.Dispose` — and `Unit` is what `(println ...)` and its neighbours return.
/// Both are "this was done, not computed", and echoing a rendering of one is
/// noise.
let private producesAValue (env: TypedAST.Env) =
    match Map.tryFind valueName env.Bindings with
    | None -> false
    | Some binding ->
        let (TypedAST.Scheme(_, _, t)) = binding.Scheme

        match Unification.prune env.Registry t with
        | TypedAST.TCon(TypedAST.TypeConstants.VoidName, [])
        | TypedAST.TCon(TypedAST.TypeConstants.UnitName, []) -> false
        | _ -> true

/// Reads a field of an entry's module class, which is what runs the entry.
///
/// The read *is* the evaluation: a top-level `def` is emitted as a
/// `public static readonly` field assigned in the class's static constructor,
/// which the CLR runs on first touch.
///
/// Into the session's current `Generation`, which every entry since the last
/// reload shares: entry N+1's assembly holds a hard reference to entry N's, so
/// the two have to be one identity to the loader. Nothing is unloaded before
/// the next reload, so a session grows by one small assembly per entry.
let private readBinding (context: Generation) (dllPath: string) (moduleName: string) (memberName: string) : obj =
    let assembly = context.LoadFromAssemblyPath dllPath
    // Namnrymden ur dll:ens katalog, klassen ur modulnamnet.
    let className = $"%s{Naming.moduleNamespace dllPath}.%s{Naming.moduleClassName moduleName}"
    let clrType = assembly.GetType className

    if isNull clrType then
        failwithf $"The entry compiled, but '%s{className}' is not in the assembly it produced."

    match clrType.GetField(Prelude.moduleClrMemberName memberName) with
    | null ->
        // A def of `(include-bytes ...)` is a property of a span, which
        // reflection cannot read.
        match clrType.GetProperty(Prelude.moduleClrMemberName memberName) with
        | null -> failwithf $"The entry compiled, but '%s{className}' has no '%s{memberName}'."
        | p when p.PropertyType.IsByRefLike -> box $"a %s{p.PropertyType.Name}, which the REPL cannot show"
        | p -> p.GetValue null
    | field -> field.GetValue null

/// Runs an entry's initializers without reading anything out of it.
///
/// A definition entry still has effects — `(def x (begin (println "hi") 1))` —
/// and they live in the static constructor like any other initializer.
let private force (context: Generation) (dllPath: string) (moduleName: string) : unit =
    let assembly = context.LoadFromAssemblyPath dllPath

    match assembly.GetType($"%s{Naming.moduleNamespace dllPath}.%s{Naming.moduleClassName moduleName}") with
    | null -> ()
    | clrType -> Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor clrType.TypeHandle

// ---------------------------------------------------------------------------
// One entry
// ---------------------------------------------------------------------------

/// What an entry did. The terminal loop has printed it already; a hosted
/// session returns it to the program (`openHosted`).
type private EntryOutcome =
    /// An expression's value, and the text `written` gave for it.
    | EntryValue of value: obj * shown: string
    /// An expression whose value is `unit` or `void`. It ran.
    | EntryDone
    /// A group of definitions, and the names it defined.
    | EntryDefined of names: string list
    /// It did not read or compile. `expression`: it was compiled as an
    /// expression entry, whose first line has the wrapper in front of it.
    | EntryFailed of expression: bool
    /// It raised while it ran.
    | EntryRaised of exn
    /// Nothing ran: no forms, or a signature that waits for its definition.
    | EntryNothing

/// Warns when a name is being defined over one an earlier entry defined.
///
/// Shadowing, not replacement, and the difference is visible: entry 3's
/// compiled code holds a hard reference to entry 1's `f` and goes on calling
/// it. Nothing can change that short of recompiling every entry that mentions
/// `f`, which is a rebuild of the session on every keystroke. So the REPL says
/// what it did rather than pretending.
let private warnAboutShadowing (state: State) (names: string list) =
    for name in names do
        match state.Entries |> List.tryFind (fun e -> Set.contains name e.Provides) with
        | Some earlier ->
            eprintfn
                $"  note: %s{name} shadows the one from entry %d{earlier.Index}. Anything already compiled against that one still calls it."
        | None -> ()

/// The module assemblies the session was compiled against that have been
/// rebuilt since. Usually by compiling the entry being typed, which rebuilds
/// an imported module whose source was edited, but a build run elsewhere
/// counts as well.
let private changedModules (state: State) : string list =
    state.Compiled
    |> Map.toList
    |> List.filter (fun (dll, ticks) -> File.GetLastWriteTimeUtc(dll).Ticks <> ticks)
    |> List.map fst

/// `Compiled` with what an entry was just compiled against.
let private noteCompiled (state: State) (dllDeps: string list) : Map<string, int64> =
    dllDeps
    |> List.map Path.GetFullPath
    |> List.filter (fun dll ->
        Path.GetDirectoryName dll <> state.Directory && Generation.Reloadable dll)
    |> List.fold (fun acc dll -> Map.add dll (File.GetLastWriteTimeUtc(dll).Ticks) acc) state.Compiled

/// Evaluates one entry. `replaying` is set while a reload compiles the
/// session's definitions again, which then says nothing about each of them.
let rec private evaluate (replaying: bool) (state: State) (text: string) : State * EntryOutcome =
    // The collector is process-global and a prompt reuses the process, so each
    // entry starts with an empty one. Without it the phase gates would see the
    // entry before last's errors and refuse to check this one.
    Diagnostics.reset ()

    let forms, unreadable =
        try
            (Lexer.tokenize "<repl>" text |> Pipeline.read |> fst), false
        with ex ->
            printfn "%s" (Diagnostics.humanize ex.Message)
            [], true

    if forms.IsEmpty then
        state, (if unreadable then EntryFailed false else EntryNothing)
    else

    match forms with
    | [ form ] when Parser.isNamelessSignature form && not replaying ->
        printfn "The signature takes the name of the definition in the next entry."
        { state with Unnamed = Some text }, EntryNothing
    | _ ->

    // A signature without a name, typed as the entry before, goes in front,
    // if this entry starts with a definition it can name. Otherwise it is
    // dropped, with the reason, and the entry is evaluated alone.
    let text, forms =
        match state.Unnamed with
        | Some signature ->
            let joined = signature + "\n" + text
            let joinedForms = Lexer.tokenize "<repl>" joined |> Pipeline.read |> fst

            match Parser.nameSignatures joinedForms with
            | first :: _ when Parser.isNamelessSignature first ->
                try
                    Parser.namelessSignatureError first
                with ex ->
                    printfn "%s" (Diagnostics.humanize ex.Message)

                text, forms
            | _ -> joined, joinedForms
        | None -> text, forms

    let state = { state with Unnamed = None }

    let text = absolutizeImports text forms

    // Read again from the rewritten text, whose paths are longer, so that a
    // form's range points into the text it is taken from.
    let forms = Lexer.tokenize "<repl>" text |> Pipeline.read |> fst

    // Before the session is reset, so that a macro an earlier entry imported is
    // still in the table and a form using it reads as what it is.
    match shapeOf forms with
    | Malformed reason ->
        printfn $"%s{reason}"
        state, EntryFailed false
    | shape ->

    let isExpression =
        match shape with
        | Expression -> true
        | _ -> false

    let index = state.Next
    let moduleName = $"%s{Naming.replEntryModulePrefix}%d{index}"
    let sourcePath = Path.Combine(state.Directory, moduleName + ".bjo")
    let dllPath = Path.Combine(state.Directory, moduleName + ".dll")

    let defined, provided, bindings, signedHere, sticky =
        match shape with
        | Definitions(defined, provided, bindings, signed, sticky) ->
            defined, provided, bindings, signed |> List.map fst, sticky
        | _ -> [], [], [], [], false

    // The signatures waiting for a name this entry defines. Replayed into its
    // source and dropped afterwards; the rest go on waiting. One the entry
    // writes itself replaces the waiting one, as a later signature would in a
    // file being edited, rather than being a second signature for the name.
    let consumed, stillPending =
        state.Pending |> List.partition (fun (name, _) -> List.contains name defined)

    let consumed = consumed |> List.filter (fun (name, _) -> not (List.contains name signedHere))
    let replayed = List.map snd consumed

    // The replayed signatures count as text this entry mentions: `(: area
    // (-> Shape double))` is the only place the entry names the type it works
    // on, and without it nothing would link the entry that declared `Shape`.
    let linked = neededEntries state provided (text :: replayed)
    let alreadySigned = signedHere @ List.map fst consumed

    /// Everything a `(: ...)` still has to be produced for.
    ///
    /// `Inference` refuses to export a binding without one, deliberately: a
    /// module's published surface is what its author committed to, not what
    /// happened to be inferred. At a prompt there is no author, and a `def`
    /// nothing else can see is not worth defining — so the REPL writes the
    /// inferred type down and compiles the entry again against it. The entry
    /// then means what the same lines in a file would.
    let unsigned = bindings |> List.filter (fun n -> not (List.contains n alreadySigned))

    let check (publishing: bool) (extra: string list) =
        File.WriteAllText(sourcePath, entrySource state linked shape (replayed @ extra) publishing text)
        // Everything a compilation owns starts clean; the invented-name counter
        // does not. See `Session.replEntry`.
        Session.replEntry (fun () -> Pipeline.runFullFrontendPipeline sourcePath)

    let compiled =
        if unsigned.IsEmpty then
            check true []
        else
            match check false [] with
            | None -> None
            | Some(env, _, _, _, _, _, _, _) -> check true (unsigned |> List.choose (Exports.signatureForm env))

    match compiled with
    | None ->
        // The diagnostic has already been printed by the pipeline, naming the
        // entry's file and the line the user typed on.
        state, EntryFailed isExpression
    | Some _ when not replaying && not (changedModules state).IsEmpty ->
        // A module the session ran was rebuilt, and the generation it ran in
        // cannot load the new one. The session is compiled again in a fresh
        // one: its definitions in the order they were typed, then this entry,
        // which was compiled against entries about to be replaced. An
        // expression is not run again, since what it printed or did happened
        // already.
        let changed =
            changedModules state
            |> List.map (fun dll -> Path.GetFileName(Path.ChangeExtension(dll, ".bjo")))
            |> List.sort
            |> String.concat ", "

        let definitions = state.Entries |> List.rev |> List.filter (fun e -> e.Replayed)

        let what =
            match definitions.Length with
            | 1 -> "entry"
            | _ -> "entries"

        printfn
            $"%s{changed} changed: reloading the session, and compiling its %d{definitions.Length} definition %s{what} again."
        state.Generation.Unload()
        // A module that changed is read again, and its declarations would not
        // be equal to the kept ones anyway; nothing kept is wanted after a
        // reload.
        Inference.forgetCheckedModules ()

        let fresh =
            { state with
                Imports = []
                Pending = []
                Unnamed = None
                Entries = []
                Generation = new Generation(state.Directory, state.Generation.Share)
                Compiled = Map.empty }

        let replayed = definitions |> List.fold (fun s e -> fst (evaluate true s e.Text)) fresh
        evaluate false replayed text
    | Some(env, typedAst, dllDeps, declaredMacros, declaredPatternMacros, declaredHashMacros, declaredClauseMacros, declaredAccMacros) ->
        // Code generation raises for an entry it rejects, as `(/ 1 0)`. The
        // entry fails, as one that does not type-check does.
        let generated =
            try
                Ok(
                    Build.generateSource env typedAst dllDeps declaredMacros declaredPatternMacros declaredHashMacros declaredClauseMacros declaredAccMacros sourcePath true
                )
            with ex ->
                Error(Diagnostics.humanize ex.Message)

        match generated with
        | Error message ->
            printfn "%s" message
            state, EntryFailed isExpression
        | Ok source ->

        let references =
            (Paths.runtimeAssemblies @ dllDeps @ NuGetRefs.compileReferences ())
            |> List.filter File.Exists
            |> List.map Path.GetFullPath
            |> List.distinct

        let emitOptions: CSharpEmit.Options =
            { AssemblyName = moduleName
              Target = CSharpEmit.Library
              // Optimized, like a build. An entry that is a benchmark should
              // not be several times slower for being typed at a prompt.
              Optimize = true
              // No symbols. The entry's source is a temporary file that will
              // not be there to open, and the pdb would be most of what a
              // keystroke costs.
              EmitPdb = false
              References = references }

        match CSharpEmit.emit emitOptions source with
        | CSharpEmit.Failed diagnostics ->
            printfn "The generated C# did not compile. This is a compiler bug:"
            for d in diagnostics do printfn "  %s" d
            state, EntryFailed isExpression
        | CSharpEmit.Emitted(bytes, _) ->
            File.WriteAllBytes(dllPath, bytes)
            // The entries after this one import it.
            Build.writeInterfaceFile dllPath |> ignore

            let outcome =
                try
                    match shape with
                    | Expression ->
                        if producesAValue env then
                            // Reading the value runs the entry; `showName` is
                            // computed from it in the same static constructor.
                            let value = readBinding state.Generation dllPath moduleName valueName

                            match readBinding state.Generation dllPath moduleName showName with
                            | :? string as rendered ->
                                printfn "%s" rendered
                                EntryValue(value, rendered)
                            | other ->
                                printfn "%A" other
                                EntryValue(value, sprintf "%A" other)
                        else
                            // Read for the effect, not the value: `(println "hi")`
                            // happens in the static constructor.
                            readBinding state.Generation dllPath moduleName valueName |> ignore
                            EntryDone
                    | Definitions _ ->
                        force state.Generation dllPath moduleName
                        EntryDefined defined
                    | Malformed _ -> EntryNothing
                with
                | ex ->
                    // Unwrap the exceptions so we can see what is wrong in the repl.
                    // TODO: when I have fixed the compiler crashing and burning with exceptions
                    // this is not needed
                    let rec unwrap (e: exn) =
                        match e with
                        | :? Reflection.TargetInvocationException when not (isNull e.InnerException) ->
                            unwrap e.InnerException
                        | :? TypeInitializationException when not (isNull e.InnerException) ->
                            unwrap e.InnerException
                        | _ -> e

                    let cause = unwrap ex

                    match cause with
                    // Special treatments for panicexceptions. They should not kill the repl.
                    | :? BjolangRuntime.PanicException as panic -> printfn $"panic: %s{panic.Message}"
                    | ex -> printfn $"%s{ex.GetType().Name}: %s{Diagnostics.humanize ex.Message}"

                    EntryRaised cause

            if not replaying then
                warnAboutShadowing state defined

                if not defined.IsEmpty then
                    printfn "%s" (String.concat " " defined)

            ({ state with
                Next = index + 1
                Compiled = noteCompiled state dllDeps
                Imports =
                    state.Imports
                    @ (forms
                       |> List.filter (function
                           | SList(SAtom { Token = Symbol "import" } :: _, _) -> true
                           | _ -> false)
                       |> List.map (textOf text))
                // A signature typed for a name already waiting for its
                // definition replaces the one that was waiting.
                Pending =
                    let waiting =
                        match shape with
                        | Definitions(_, _, _, signed, _) ->
                            signed
                            |> List.filter (fun (name, _) -> not (List.contains name defined))
                            |> List.map (fun (name, form) -> name, textOf text form)
                        | _ -> []

                    (stillPending
                     |> List.filter (fun (name, _) -> not (waiting |> List.exists (fun (n, _) -> n = name))))
                    @ waiting
                Entries =
                    { Index = index
                      Provides = Set.ofList provided
                      Sticky = sticky
                      DllPath = dllPath
                      Text = text
                      Replayed =
                        match shape with
                        | Definitions _ -> true
                        | _ -> false }
                    :: state.Entries },
             outcome)

// ---------------------------------------------------------------------------
// :show
// ---------------------------------------------------------------------------

/// A name visible at the prompt, and where its documentation would be.
type private Visible =
    { Name: string
      /// The name in the module that defines it. A rename or a prefix on the
      /// import makes it differ from `Name`, and a doc is published under this.
      Original: string
      /// `(std random)`, `entry 3`, or `builtin`.
      Module: string
      /// The assembly whose published docs answer for the name. Builtins are
      /// compiled into the runtime and have none.
      Dll: string option
      /// The name's type as a signature spells it, where the probe entry's
      /// environment knows it: a builtin's or an imported binding's. What a
      /// completion shows for a name that has no doc.
      Signature: string option }

/// Every name the next entry could write, and where each is defined.
///
/// The REPL does not work out the scope itself. It compiles an entry holding
/// nothing but the session's imports, and reads the scope off what the
/// compiler built, so `only`, `except`, renames, prefixes and re-exports mean
/// here exactly what they mean in an entry. A re-exported name is found in the
/// module that defines it, which is where its doc is published.
///
/// Earlier entries come first and builtins last, so a name defined at the
/// prompt shadows an import of the same name, and an import shadows a builtin.
let private visibleNames (state: State) : Visible list =
    Diagnostics.reset ()

    // The next entry is read against the macro table as the last entry left
    // it. The probe links no entries, so it would leave out a macro one of
    // them defined.
    let macros = Macro.snapshot ()
    let sourcePath = Path.Combine(state.Directory, "Bjo_Repl_show.bjo")
    File.WriteAllText(sourcePath, String.concat "\n" (state.Imports @ [ $"(def %s{valueName} 0)" ]) + "\n")

    let compiled =
        try
            Session.replEntry (fun () ->
                Pipeline.runFullFrontendPipeline sourcePath
                |> Option.map (fun (env, _, dllDeps, _, _, _, _, _) -> env, dllDeps, Macro.snapshot ()))
        finally
            Macro.restore macros

    match compiled with
    | None -> []
    | Some(env, dllDeps, probeMacros) ->
        let dllOf =
            dllDeps |> List.map (fun dll -> Naming.moduleKeyOfPath dll, dll) |> Map.ofList

        let signatureOf (name: string) =
            match Map.tryFind name env.Bindings with
            | Some b ->
                let (TypedAST.Scheme(_, _, t)) = b.Scheme
                Some(DotNetInterop.showType t)
            | None ->
                Map.tryFind name env.Registry.ClrExterns
                |> Option.bind (fun info -> info.DeclaredType)
                |> Option.map DotNetInterop.showType

        let imported (origin: string) (original: string) (name: string) =
            Map.tryFind origin dllOf
            |> Option.map (fun dll ->
                { Name = name
                  Original = original
                  Module = Pipeline.dependencyEntry dll
                  Dll = Some dll
                  Signature = signatureOf name })

        // A union's cases are documented in the union's doc, not under their
        // own names. A type's original name is its key, which carries the
        // module it was declared in; its doc is under the name alone.
        let bindings =
            Map.toList env.Registry.ImportAliases
            @ Map.toList env.Registry.TypeSpellings
            @ Map.toList env.Registry.TraitSpellings
            |> List.choose (fun (name, alias) ->
                match alias.Kind with
                | AliasConstructor -> None
                | AliasType ->
                    imported alias.OriginModule (Naming.bareTypeName alias.OriginModule alias.OriginalName) name
                // A trait's and a method's original name is a key as well.
                | AliasTrait
                | AliasMethod -> imported alias.OriginModule (Naming.showTraitName alias.OriginalName) name
                | _ -> imported alias.OriginModule alias.OriginalName name)

        // A foreign import a module published is bound to the .NET member
        // rather than to a definition, so it has no alias; its doc is in the
        // module whose `import/extern` it was.
        let externs =
            env.Registry.ExternOrigins
            |> Map.toList
            |> List.choose (fun (name, origin) -> imported origin name name)

        let macros =
            (probeMacros.Bindings |> List.choose (fun (name, b) -> imported b.ModuleName b.Name name))
            @ (probeMacros.HashBindings
               |> List.choose (fun (name, b) -> imported b.ModuleName ("#" + b.Name) ("#" + name)))

        let entries =
            state.Entries
            |> List.collect (fun e ->
                e.Provides
                |> Set.toList
                |> List.map (fun name ->
                    { Name = name
                      Original = name
                      Module = $"entry %d{e.Index}"
                      Dll = Some e.DllPath
                      Signature = None }))

        // A plain import records no alias for a trait or its methods: only a
        // modifier that respells them does. So they are found through the trait
        // each belongs to, and the module that declared it.
        //
        // Under the bare name, which is what source writes and what the doc is
        // filed under; the trait and the method are bound under their keys.
        let traitOf (traitName: string) (name: string) =
            Map.tryFind traitName env.Registry.TraitOrigins
            |> Option.bind (fun origin ->
                let bare = Naming.bareTraitName name
                imported origin bare bare)

        let traits =
            (env.Registry.Traits |> Map.toList |> List.choose (fun (t, _) -> traitOf t t))
            @ (env.TraitMethodNames
               |> Set.toList
               |> List.choose (fun m -> Map.tryFind m env.Registry.TraitMethods |> Option.bind (fun t -> traitOf t m)))

        // The builtins are documented in the prelude, which is where their
        // docs are published.
        let preludeDll =
            Map.tryFind (Naming.moduleKeyOfPath (Path.Combine(Paths.libDir, "std", "prelude.bjo"))) dllOf

        let builtins =
            Prelude.builtinNames
            |> Set.toList
            |> List.map (fun name ->
                { Name = name
                  Original = name
                  Module = "builtin"
                  Dll = preludeDll
                  Signature = signatureOf name })

        // `__` marks a name the compiler made, such as the suspending copy
        // `read-line__bjo`, and `::` a qualified one. Neither is written.
        entries @ bindings @ externs @ macros @ traits @ builtins
        |> List.filter (fun v -> not (v.Name.Contains "__") && not (v.Name.Contains "::"))
        |> List.distinctBy (fun v -> v.Name)

/// Published docs by assembly path and the timestamp they were read at, since
/// an imported module may be rebuilt while the session runs.
let private docCache = Collections.Generic.Dictionary<string * int64, Map<string, SExpr>>()

/// A module's published docs, by the name each documents: `#name` for a
/// reader extension. The module's own doc is left out, since no name leads to
/// it. An assembly that cannot be read has none.
let private docsOf (dll: string) : Map<string, SExpr> =
    let key = dll, File.GetLastWriteTimeUtc(dll).Ticks

    match docCache.TryGetValue key with
    | true, docs -> docs
    | _ ->
        let rec docForms (s: SExpr) =
            if Docs.isDocForm s then
                [ s ]
            else
                match s with
                | SList(items, _) -> List.collect docForms items
                | SAtom _ -> []

        let docs =
            try
                match Bjolang.Runtime.BjoInterfaceFile.ReadDocs dll with
                | text when String.IsNullOrWhiteSpace text -> Map.empty
                | text ->
                    Lexer.tokenize dll text
                    |> Pipeline.read
                    |> fst
                    |> List.collect docForms
                    |> List.choose (fun form ->
                        match form with
                        | SList(_ :: SAtom { Token = Symbol n } :: SAtom { Token = Keyword "reader" } :: _, _) ->
                            Some("#" + n, form)
                        | SList(_ :: SAtom { Token = Symbol n } :: _, _) -> Some(n, form)
                        | _ -> None)
                    |> Map.ofList
            with _ ->
                Map.empty

        docCache[key] <- docs
        docs

/// A form as source writes it, for a doc's `form`, `see` and `literal`
/// clauses and for anything else that is not a string.
let rec private sourceText (s: SExpr) : string =
    match s with
    | SList(items, _) -> "(" + String.concat " " (List.map sourceText items) + ")"
    | SAtom t ->
        match t.Token with
        | Symbol n
        | ResolvedSymbol n
        | NumberLit n
        | TypeVar n -> n
        | Keyword k -> "#:" + k
        | QuotedSymbol a -> "%" + a
        | StringLit text -> "\"" + text + "\""
        | BoolLit b -> if b then "#t" else "#f"
        | Spread -> "..."
        | Colon -> ":"
        | Dot -> "."
        | _ -> "?"

/// The clauses of a published doc, by head, in the order written.
let private clausesOf (form: SExpr) : (string * SExpr list) list =
    match form with
    | SList(_ :: rest, _) ->
        rest
        |> List.choose (function
            | SList(SAtom { Token = Symbol head } :: parts, _) -> Some(head, parts)
            | _ -> None)
    | _ -> []

/// Samizdat markup with plain text inside, `@code{hi}`, as the plain text. A
/// terminal has nothing to render it with, and the braces are noise.
let private plainMarkup =
    Text.RegularExpressions.Regex(@"@[A-Za-z][A-Za-z0-9-]*\{([^{}]*)\}", Text.RegularExpressions.RegexOptions.Compiled)

/// Samizdat's `@"text"`: text taken literally, which is how markup writes an
/// `@` of its own, as in `@code{,@"@"}` for `,@`.
let private literalMarkup =
    Text.RegularExpressions.Regex("@\"([^\"]*)\"", Text.RegularExpressions.RegexOptions.Compiled)

let private clauseString (s: SExpr) =
    match s with
    | SAtom { Token = StringLit text } -> plainMarkup.Replace(literalMarkup.Replace(text, "$1"), "$1")
    | other -> sourceText other

let private summaryOf (form: SExpr) : string =
    clausesOf form
    |> List.tryPick (function
        | "summary", [ text ] -> Some(clauseString text)
        | _ -> None)
    |> Option.defaultValue ""

/// Indents every line of `text` but the first by `width` spaces.
let private hanging (width: int) (text: string) =
    text.Replace("\n", "\n" + String(' ', width))

/// Prints one doc: what the name is and where it is from, how it is called,
/// then its clauses in the order the author wrote them.
let private showDoc (v: Visible) (form: SExpr) =
    let clauses = clausesOf form

    let single head =
        clauses
        |> List.tryPick (fun (h, parts) ->
            match parts with
            | [ p ] when h = head -> Some(clauseString p)
            | _ -> None)

    // `r/random-bool: function random-bool from (std random)` for a name an
    // import renamed.
    let what =
        [ yield! Option.toList (single "kind")
          if v.Original <> v.Name then yield v.Original
          yield $"from %s{v.Module}" ]

    printfn $"""%s{v.Name}: %s{String.concat " " what}"""

    // How it is called: a defun's head as written, else a macro's forms, else
    // for a function with no definition to show — a builtin, or an
    // import/extern — the call its doc's argument names spell.
    match single "definition" with
    | Some head -> printfn $"  %s{head}"
    | None ->
        let forms = clauses |> List.filter (fun (h, _) -> h = "form")

        for (_, parts) in forms do
            for p in parts do printfn $"  %s{sourceText p}"

        if forms.IsEmpty && single "kind" = Some "function" then
            let parameters =
                clauses
                |> List.choose (fun (h, parts) ->
                    match h, parts with
                    | "arg", n :: _ -> Some(sourceText n)
                    | "key", n :: _ -> Some("#:" + (sourceText n).TrimStart('#', ':'))
                    | "rest", n :: _ -> Some(sourceText n + " ...")
                    | _ -> None)

            printfn $"""  (%s{String.concat " " (v.Original :: parameters)})"""

    single "signature" |> Option.iter (fun t -> printfn $"  : %s{t}")

    single "summary" |> Option.iter (fun s -> printfn $"\n  %s{s}")

    // The parameters, fields, cases, result and exceptions, as rows under
    // one column.
    let rows =
        clauses
        |> List.choose (fun (h, parts) ->
            match h, parts with
            | ("arg" | "field" | "case"), [ n; text ] -> Some(sourceText n, clauseString text)
            | "rest", [ n; text ] -> Some("#:rest " + sourceText n, clauseString text)
            | "key", [ n; text ] -> Some("#:" + (sourceText n).TrimStart('#', ':'), clauseString text)
            | "tparam", [ n; text ] -> Some(sourceText n, clauseString text)
            | "returns", [ text ] -> Some("returns", clauseString text)
            | "raises", [ n; text ] -> Some("raises", sourceText n + ": " + clauseString text)
            | _ -> None)

    if not rows.IsEmpty then
        printfn ""
        let width = rows |> List.map (fst >> String.length) |> List.max |> min 24

        for (label, text) in rows do
            printfn $"  %s{label.PadRight width}  %s{hanging (width + 4) text}"

    for (h, parts) in clauses do
        match h, parts with
        | "example", [ text ] -> printfn $"\n  Example:\n    %s{hanging 4 (clauseString text)}"
        | "reference", [ text ] -> printfn $"\n  %s{hanging 2 (clauseString text)}"
        | "literal", names -> printfn $"""%s{"\n"}  Literals: %s{names |> List.map sourceText |> String.concat " "}"""
        | _ -> ()

    match clauses |> List.collect (fun (h, parts) -> if h = "see" then parts else []) with
    | [] -> ()
    | names -> printfn $"""%s{"\n"}  See also: %s{names |> List.map sourceText |> String.concat ", "}"""

/// `:show text`: the doc of the visible name `text`, and a line for each other
/// visible name containing it, in any case. Prints nothing when no visible
/// name does: a name from a module the session has not imported is not one the
/// next entry could write.
let private show (state: State) (query: string) =
    let needle = query.ToLowerInvariant()

    let matches =
        visibleNames state
        |> List.filter (fun v -> v.Name.ToLowerInvariant().Contains needle)
        |> List.sortBy (fun v -> v.Name)

    let docOf (v: Visible) =
        v.Dll |> Option.bind (fun dll -> Map.tryFind v.Original (docsOf dll))

    let exact, others = matches |> List.partition (fun v -> v.Name = query)

    for v in exact do
        match docOf v with
        | Some form -> showDoc v form
        | None -> printfn $"%s{v.Name}: from %s{v.Module}, with no doc"

    if not others.IsEmpty then
        if not exact.IsEmpty then printfn ""
        let width = others |> List.map (fun v -> v.Name.Length) |> List.max |> min 32
        let moduleWidth = others |> List.map (fun v -> v.Module.Length) |> List.max

        for v in others do
            let summary = docOf v |> Option.map summaryOf |> Option.defaultValue ""
            printfn "%s" ($"  %s{v.Name.PadRight width}  %s{v.Module.PadRight moduleWidth}  %s{summary}".TrimEnd())

// ---------------------------------------------------------------------------
// Completion
// ---------------------------------------------------------------------------

/// The REPL's own commands, which are words at the start of an entry.
let private commands = [ ":complete"; ":help"; ":quit"; ":show" ]

/// The heads the parsers recognise themselves, which are neither bindings nor
/// macros and so are in no scope the probe entry could read. Taken from the
/// dispatch in `Parser.parseExpr` and the declaration heads in `DeclParser`,
/// leaving out the forms only the reader writes (`vec-literal`, `quoted-list`
/// and the like). A form added there has to be added here to be offered.
let private specialForms =
    [ "->"; "and"; "begin"; "bjo"; "bjoroutine"; "by-colour"; "case"; "cast"; "def"; "def*"; "def/hash-extend"
      "def/macro"; "def/mutable"; "def/pattern"; "def/trait"; "defbjo"; "defbjouble"; "defun"; "dyn"
      "export"; "fun"; "if"; "impl"; "impl/extern"; "import"; "import/class"; "import/extern"; "include"
      "let"; "let/mono"; "letrec"; "loop"; "match"; "module"; "or"; "parameterize"; "re-export"
      "record"; "record-ref"; "record-set"; "record-set!"; "seq"; "seql"; "set!"; "spawn"; "spawn-evt"
      "spawn/daemon"; "spawn/detached"; "struct"; "struct-ref"; "struct-set"; "struct-set!"; "task->event"
      "try"; "type"; "type-rec"; "def/grammar"; "unless"; "when"; "with-open"; "with-return"; "yield"; "yield-from" ]

/// What an import may wrap a module path in, as `DeclParser.parseImportForm`
/// reads them.
let private importModifiers =
    [ "except"; "only"; "postfix"; "postfix-defs"; "postfix-types"; "prefix"; "prefix-defs"; "prefix-types"
      "rename" ]

/// One thing that could be written where the cursor is.
type private Candidate =
    { Name: string
      /// Where it comes from, as `:complete` prints it: a module, `entry 3`,
      /// `builtin`, `special form`, `command`, `module`, or `this entry`.
      Source: string
      Visible: Visible option }

/// What kind of word the cursor is in, which decides what is offered.
type private CompletionContext =
    /// A REPL command at the start of the entry.
    | Command
    /// The argument of `:show`.
    | ShowArgument
    /// The first word of a list inside an import: a modifier, or the first
    /// segment of a module path.
    | ImportClause
    /// A later segment of a module path, after the segments already written.
    | ModulePath of string list
    /// Code, which is everything else. Carries the symbols already written
    /// before the cursor, which are offered too: the names a `let` or a `fun`
    /// being typed binds are in no scope yet.
    | Code of string list
    /// Inside a string or a comment, after `#:`, or after text the lexer
    /// cannot read. Nothing is offered.
    | Silent

/// The word the cursor is in, as the span to replace: the run of symbol
/// characters on either side of it, by the lexer's own rule for what a symbol
/// character is. A command's leading colon belongs to the word, although a
/// colon is not a symbol character.
let private wordAt (text: string) (caret: int) : int * int =
    let caret = max 0 (min caret text.Length)
    let mutable start = caret

    while start > 0 && Lexer.isSymbolChar text[start - 1] do
        start <- start - 1

    if start > 0 && text[start - 1] = ':' && String.IsNullOrWhiteSpace(text.Substring(0, start - 1)) then
        start <- start - 1

    let mutable finish = caret

    while finish < text.Length && Lexer.isSymbolChar text[finish] do
        finish <- finish + 1

    start, finish

/// An element of a list the cursor is inside, as far as the context needs it.
type private Element =
    | ElemSymbol of string
    | ElemOther

/// Reads the context of the word that starts at `start`.
///
/// The text before the word is tokenized, which settles strings for free: an
/// unterminated one makes the lexer throw. A comment does not, since the lexer
/// drops comments, so a `;` between the last token and the word is looked for
/// separately. The open lists are then replayed from the tokens, outermost
/// first, which is what tells an import's module path from code.
let private contextAt (text: string) (start: int) : CompletionContext =
    let before = text.Substring(0, start)

    if String.IsNullOrWhiteSpace before && text.Substring(start).StartsWith ":" then
        Command
    elif before.TrimStart().StartsWith ":" then
        if before.TrimStart().StartsWith ":show " then ShowArgument else Silent
    elif start >= 2 && before.EndsWith "#:" then
        Silent
    else
        match (try Some(Lexer.tokenize "<repl>" before) with _ -> None) with
        | None -> Silent
        | Some tokens ->
            let lineStarts =
                0 :: [ for i in 0 .. before.Length - 1 do if before[i] = '\n' then yield i + 1 ]
                |> Array.ofList

            let afterLast =
                match List.tryLast tokens with
                | None -> 0
                | Some t ->
                    let line = t.Range.End.Line - 1
                    if line < lineStarts.Length then
                        let lineEnd =
                            if line + 1 < lineStarts.Length then lineStarts[line + 1] - 1 else before.Length

                        let text = before.Substring(lineStarts[line], lineEnd - lineStarts[line])
                        min before.Length (lineStarts[line] + utf16Index text t.Range.End.Column)
                    else
                        before.Length

            if before.Substring(afterLast).Contains ';' then
                Silent
            else
                // The open lists, innermost first, each holding its elements
                // so far in reverse.
                let frames =
                    tokens
                    |> List.fold
                        (fun (frames: Element list list) t ->
                            match t.Token, frames with
                            | (LParen | LBracket | LBrace), _ -> [] :: frames
                            | (RParen | RBracket | RBrace), _ :: parent :: rest -> (ElemOther :: parent) :: rest
                            | (RParen | RBracket | RBrace), _ -> []
                            | Symbol n, top :: rest -> (ElemSymbol n :: top) :: rest
                            | _, top :: rest -> (ElemOther :: top) :: rest
                            | _, [] -> [])
                        []
                    |> List.map List.rev

                let written =
                    tokens
                    |> List.choose (fun t ->
                        match t.Token with
                        | Symbol n -> Some n
                        | _ -> None)
                    |> List.distinct

                match List.rev frames with
                | (ElemSymbol "import" :: _) :: _ :: _ ->
                    match List.head frames with
                    | [] -> ImportClause
                    | ElemSymbol head :: _ when List.contains head importModifiers -> Silent
                    | elements when elements |> List.forall (function ElemSymbol _ -> true | ElemOther -> false) ->
                        ModulePath(elements |> List.map (function ElemSymbol s -> s | ElemOther -> ""))
                    | _ -> Silent
                | (ElemSymbol "import" :: _) :: _ -> Silent
                | _ -> Code written

/// The next segments of a module path after `parts`: package names that go on
/// from them, and the directories and `.bjo` files under the package they are
/// already inside.
let private moduleSegments (parts: string list) : string list =
    let roots = Paths.packageRoots ()

    let isPrefix (shorter: string list) (longer: string list) =
        shorter.Length <= longer.Length && List.truncate shorter.Length longer = shorter

    let packageSegments =
        roots
        |> List.filter (fun r -> r.Name.Length > parts.Length && isPrefix parts r.Name)
        |> List.map (fun r -> r.Name[parts.Length])

    let fileSegments =
        roots
        |> List.filter (fun r -> isPrefix r.Name parts)
        |> List.collect (fun r ->
            let dir = Path.Combine(Array.ofList (r.Directory :: List.skip r.Name.Length parts))

            if Directory.Exists dir then
                [ for d in Directory.GetDirectories dir -> Path.GetFileName d
                  for f in Directory.GetFiles(dir, "*.bjo") -> Path.GetFileNameWithoutExtension f ]
            else
                [])

    packageSegments @ fileSegments
    |> List.filter (fun s -> s <> "" && s |> Seq.forall Lexer.isSymbolChar)
    |> List.distinct

/// The names visible at the prompt, kept until the next entry changes them.
/// Finding them compiles a probe entry, which is far too slow for every
/// keystroke and does not need doing again until an entry has been evaluated.
let mutable private visibleCache: (int * Visible list) option = None

let private cachedVisibleNames (state: State) : Visible list =
    match visibleCache with
    | Some(next, names) when next = state.Next -> names
    | _ ->
        let names = visibleNames state
        visibleCache <- Some(state.Next, names)
        names

/// What could be written at `caret` in `text`, sorted, with the span the
/// chosen one replaces. Offered by the line editor on Tab, and printed by
/// `:complete`.
let private completions (state: State) (text: string) (caret: int) : (int * int) * Candidate list =
    let start, finish = wordAt text caret
    let prefix = text.Substring(start, max 0 (min caret text.Length - start))

    let plain source names =
        names |> List.map (fun n -> { Name = n; Source = source; Visible = None })

    let names () =
        cachedVisibleNames state
        |> List.map (fun v -> { Name = v.Name; Source = v.Module; Visible = Some v })

    let candidates =
        match contextAt text start with
        | Command -> plain "command" commands
        | ShowArgument -> names ()
        | ImportClause -> plain "import modifier" importModifiers @ plain "module" (moduleSegments [])
        | ModulePath parts -> plain "module" (moduleSegments parts)
        | Code written -> names () @ plain "special form" specialForms @ plain "this entry" written
        | Silent -> []

    let chosen =
        candidates
        |> List.filter (fun c -> c.Name.StartsWith(prefix, StringComparison.Ordinal))
        |> List.distinctBy (fun c -> c.Name)
        |> List.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))

    (start, finish), chosen

/// `:complete text`: what could be written at the end of `text`, one name per
/// line, with where it comes from after a tab.
///
/// For a tool outside the REPL that wants completion without a line editor,
/// such as an editor's completion source: it sends the current entry up to
/// the cursor on one line, and replaces the run of symbol characters at its
/// end with the name chosen.
let private complete (state: State) (text: string) =
    let _, chosen = completions state text text.Length

    for c in chosen do
        printfn $"%s{c.Name}\t%s{c.Source}"

/// What the completion menu shows beside a candidate: its signature and the
/// summary of its doc, where there are any, and where it comes from.
let private describe (c: Candidate) : string =
    let doc =
        c.Visible
        |> Option.bind (fun v -> v.Dll |> Option.bind (fun dll -> Map.tryFind v.Original (docsOf dll)))

    let signature =
        doc
        |> Option.bind (fun form ->
            clausesOf form
            |> List.tryPick (function
                | "signature", [ s ] -> Some(clauseString s)
                | "definition", [ s ] -> Some(clauseString s)
                | _ -> None))
        |> Option.orElse (c.Visible |> Option.bind (fun v -> v.Signature))

    let summary = doc |> Option.map summaryOf |> Option.filter (fun s -> s <> "")

    // A name says which module or entry it is from; a special form, a command
    // or a module segment just says what it is.
    let source =
        match c.Visible with
        | Some _ -> "from " + c.Source
        | None -> c.Source

    [ Option.toList signature; Option.toList summary; [ source ] ]
    |> List.concat
    |> String.concat "\n\n"

// ---------------------------------------------------------------------------
// Line editing
// ---------------------------------------------------------------------------

/// Whether to read with the line editor rather than line by line.
///
/// Only at a terminal it can draw on. Piped input is read line by line, which
/// is what the transcript tests feed. Emacs's shell and comint buffers are
/// ptys that cannot render the editor's escapes, and say so by `INSIDE_EMACS`
/// or `TERM=dumb`. `BJOLANG_REPL_PLAIN` asks for line-by-line reading anywhere,
/// for running under `rlwrap` or another wrapper that edits lines itself.
let private useLineEditor () =
    not Console.IsInputRedirected
    && not Console.IsOutputRedirected
    && Environment.GetEnvironmentVariable "TERM" <> "dumb"
    && String.IsNullOrEmpty(Environment.GetEnvironmentVariable "INSIDE_EMACS")
    && String.IsNullOrEmpty(Environment.GetEnvironmentVariable "BJOLANG_REPL_PLAIN")

/// What the Ctrl-D binding submits, standing for the end of input. No key
/// types it, so no entry can be mistaken for it.
let private endOfInput = "\u0004"

/// The line editor's hooks into the REPL. `state` is the session as the loop
/// last left it, read at each keystroke that asks for completions.
type private EditorCallbacks(state: unit -> State) =
    inherit PrettyPrompt.PromptCallbacks()

    let mutable menuOpen = false

    let key (k: ConsoleKey) (shift: bool) (control: bool) =
        PrettyPrompt.Consoles.KeyPress(ConsoleKeyInfo('\000', k, shift, false, control))

    /// Text inserted as though pasted. The editor inserts pasted text only for
    /// the paste key, Shift-Insert, and acts on any other key as that key.
    let pasted (text: string) =
        PrettyPrompt.Consoles.KeyPress(ConsoleKeyInfo('\000', ConsoleKey.Insert, true, false, false), text)

    override _.GetSpanToReplaceByCompletionAsync(text, caret, _) =
        let start, finish = wordAt text caret
        Threading.Tasks.Task.FromResult(PrettyPrompt.Documents.TextSpan.FromBounds(start, finish))

    override _.GetCompletionItemsAsync(text, caret, _, _) =
        let _, chosen = completions (state ()) text caret

        let items =
            chosen
            |> List.map (fun c ->
                PrettyPrompt.Completion.CompletionItem(
                    c.Name,
                    getExtendedDescription =
                        PrettyPrompt.Completion.CompletionItem.GetExtendedDescriptionHandler(fun _ ->
                            Threading.Tasks.Task.FromResult(PrettyPrompt.Highlighting.FormattedString(describe c)))
                ))

        Threading.Tasks.Task.FromResult(ResizeArray items :> Collections.Generic.IReadOnlyList<_>)

    /// The menu opens when asked, by Tab or Ctrl-Space, and not while typing:
    /// most words at a prompt are finished before a menu would help.
    override _.ShouldOpenCompletionWindowAsync(_, _, _, _) = Threading.Tasks.Task.FromResult false

    override _.CompletionWindowOpenedAsync(_, _, _) =
        menuOpen <- true
        Threading.Tasks.Task.CompletedTask

    override _.CompletionWindowClosedAsync(_, _, _) =
        menuOpen <- false
        Threading.Tasks.Task.CompletedTask

    /// Called before each entry is read. An entry submitted or abandoned with
    /// the menu showing takes the menu with it without saying it closed.
    member _.NewEntry() = menuOpen <- false

    /// Two keys mean something of their own here while the menu is closed.
    ///
    /// Enter submits only a complete entry. With a bracket still open it is a
    /// newline, as it is at the line-by-line prompt, and a command is always
    /// complete.
    ///
    /// Tab completes as a shell does: the one candidate there is, or as much
    /// as all candidates share, inserted at once; the menu when that inserts
    /// nothing. Completing in the middle of a word always opens the menu,
    /// since inserting would leave the rest of the word behind it.
    override _.TransformKeyPressAsync(text, caret, keyPress, _) =
        let info = keyPress.ConsoleKeyInfo

        let transformed =
            match info.Key, info.Modifiers with
            | ConsoleKey.Enter, ConsoleModifiers.None when
                not menuOpen && not (text.TrimStart().StartsWith ":") && incomplete text
                ->
                key ConsoleKey.Enter true false
            | ConsoleKey.Tab, ConsoleModifiers.None when not menuOpen ->
                let (start, finish), chosen = completions (state ()) text caret
                let typed = text.Substring(start, caret - start)

                let shared =
                    match chosen with
                    | [] -> typed
                    | first :: rest ->
                        rest
                        |> List.fold
                            (fun (common: string) c ->
                                let n = Seq.zip common c.Name |> Seq.takeWhile (fun (a, b) -> a = b) |> Seq.length
                                common.Substring(0, n))
                            first.Name

                if chosen.IsEmpty then
                    pasted ""
                elif caret = finish && shared.Length > typed.Length then
                    pasted (shared.Substring(typed.Length))
                else
                    key ConsoleKey.Spacebar false true
            | _ -> keyPress

        Threading.Tasks.Task.FromResult transformed

    /// Ctrl-D on an empty entry ends the session, as end of input does at the
    /// line-by-line prompt. On a non-empty one it does nothing.
    override _.GetKeyPressCallbacks() =
        seq {
            struct (PrettyPrompt.Consoles.KeyPressPattern(ConsoleModifiers.Control, ConsoleKey.D),
                    PrettyPrompt.KeyPressCallbackAsync(fun text _ _ ->
                        Threading.Tasks.Task.FromResult(
                            if text = "" then PrettyPrompt.KeyPressCallbackResult(endOfInput, null) else null
                        )))
        }

/// Where the line editor keeps the entries of earlier sessions:
/// `$XDG_DATA_HOME/bjolang/repl-history`, which is `~/.local/share/...` when
/// that is unset. `null` turns history off, which is what a machine with no
/// such directory gets, rather than a history file in whatever directory the
/// REPL was started from.
let private historyFile () : string =
    match
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create)
    with
    | null | "" -> null
    | data ->
        try
            let dir = Path.Combine(data, "bjolang")
            Directory.CreateDirectory dir |> ignore
            Path.Combine(dir, "repl-history")
        with _ ->
            null

/// Reads one entry with the line editor. `None` is the end of the session.
let private editorEntry (prompt: PrettyPrompt.Prompt) (callbacks: EditorCallbacks) () : string option =
    callbacks.NewEntry()
    let result = prompt.ReadLineAsync().GetAwaiter().GetResult()

    match result with
    | :? PrettyPrompt.KeyPressCallbackResult as r when r.Text = endOfInput -> None
    | r when r.IsSuccess -> Some r.Text
    // Ctrl-C abandons the entry, and the prompt comes back empty.
    | _ -> Some ""

// ---------------------------------------------------------------------------
// The loop
// ---------------------------------------------------------------------------

let private help () =
    printfn "  :help       this"
    printfn "  :quit       leave (so does Ctrl-D)"
    printfn "  :show name  the doc of the visible name, and the other visible"
    printfn "              names containing it. A name is visible when an entry"
    printfn "              typed now could use it: a builtin, one an import"
    printfn "              brings in, or one an earlier entry defined."
    printfn ""
    printfn "  Tab completes the name at the cursor."
    printfn ""
    printfn "  Anything else is a Bjolang entry: a group of definitions, or one"
    printfn "  expression, whose value is printed with written."
    printfn ""
    printfn "  A top-level defun needs a signature. Write it on the definition,"
    printfn "  which is one entry:"
    printfn ""
    printfn "    (defun (double (: x int)) : int (* x 2))"
    printfn ""
    printfn "  Or on the line before, which the next entry picks up:"
    printfn ""
    printfn "    (: double (-> int int))"
    printfn "    (defun (double x) (* x 2))"
    printfn ""
    printfn "  Redefining a name shadows it. Code compiled against the earlier"
    printfn "  one goes on calling the earlier one."
    printfn ""
    printfn "  A def/mutable from an earlier entry can be assigned with set!,"
    printfn "  which in a file only its own module can do."
    printfn ""
    printfn "  An imported module edited during the session is rebuilt, and the"
    printfn "  session's definitions are compiled again against it. Expressions"
    printfn "  are not run again."
    printfn ""
    printfn "  For tools rather than people:"
    printfn ""
    printfn "  :complete text"
    printfn "              what could be written at the end of text, one name"
    printfn "              per line with where it comes from after a tab. A"
    printfn "              completion source for an editor."

/// Whether `prepare` has run.
let mutable private prepared = false

/// Sets up this process for REPL entries, once: the compiler's caches and
/// the assemblies an entry can reference. Shared by `run` and `openHosted`.
let private prepare () =
  if not prepared then
    prepared <- true
    // Nothing narrates a REPL entry. Six step banners per keystroke is not what
    // a prompt is for.
    Diagnostics.verbose.Value <- false

    // This process will emit once per entry, which is the case in-process
    // Roslyn is for: the first emit costs a few hundred milliseconds and every
    // one after it costs about fifteen. Started here so the warm-up overlaps
    // the standard library's first load.
    CSharpEmit.preferInProcess ()

    // Every entry imports the prelude, and reading the prelude's metadata back
    // into declarations was about a third of what an entry cost. A REPL entry's
    // assembly is thrown away when the next one is typed, so it has nothing to
    // lose by the caveat that keeps this off for builds — see
    // `Pipeline.cacheLoadedModules`.
    Pipeline.cacheLoadedModules.Value <- true
    // The standard library cannot be loaded again in a session, so a module of
    // it found current stays current: see `Pipeline.memoStandardLibrary`.
    Pipeline.memoStandardLibrary.Value <- true
    // The modules an entry imports, checked once and taken by each entry
    // after: see `Inference.checkModulesKept`.
    Inference.cacheCheckedModules.Value <- true
    // The passes before type checking keep their output per declaration, so
    // that the prelude's declarations reach `checkModulesKept` as the same
    // objects: see `Ast.keepPassOutput`.
    Ast.keepPassOutput.Value <- true

    for assemblyPath in Paths.runtimeAssemblies do
        if File.Exists assemblyPath then
            DotNetInterop.registerAssemblyFile assemblyPath

    for assemblyPath in NuGetRefs.runtimeAssemblies () do
        DotNetInterop.registerAssemblyFile assemblyPath

    NuGetRefs.installNativeResolver ()

/// The directory a session writes its entries to, created, and whether to
/// keep it when the session ends.
///
/// `BJOLANG_REPL_DIR` keeps the entries where they can be read. What an
/// entry becomes is the whole of what this module decides, so being able to
/// look at one is the difference between debugging the REPL and guessing at
/// it.
let private sessionDirectory () : string * bool =
    let directory =
        match Environment.GetEnvironmentVariable "BJOLANG_REPL_DIR" with
        | null | "" -> Path.Combine(Path.GetTempPath(), "Bjolang_repl_" + Guid.NewGuid().ToString("N"))
        | dir -> Path.GetFullPath dir

    let keep = Environment.GetEnvironmentVariable "BJOLANG_REPL_DIR" |> String.IsNullOrEmpty |> not
    Directory.CreateDirectory directory |> ignore
    directory, keep

/// A session before its first entry.
let private initialState (directory: string) (share: bool) : State =
    { Next = 1
      Imports = []
      Pending = []
      Unnamed = None
      Entries = []
      Directory = directory
      Generation = new Generation(directory, share)
      Compiled = Map.empty }

let run () : int =
    prepare ()
    let directory, keep = sessionDirectory ()

    // Every entry runs with `currently-in-repl` bound, which is what makes
    // `panic!` raise instead of calling `Environment.Exit`.
    //
    // Pushed once and never restored. 
    BjolangRuntime.parametersubpush_BANG(BjolangRuntime.currentlysubinsubrepl, true) |> ignore

    // The session scope. Every entry runs inside it, so a port opened at the
    // prompt lives until the session ends rather than until the next line, and
    // a `spawn` has somewhere to enlist. It does not propagate failures — see
    // the runtime docstring for why a prompt must not be cancellable by one bad
    // spawn.
    let session = BjolangRuntime.OpenReplSession()

    printfn "Bjolang REPL. :help for commands, Ctrl-D to leave."

    // The session as the loop last left it, for the line editor's completion,
    // which is asked for while the loop is waiting on a read.
    let mutable current: State option = None

    let editor =
        if useLineEditor () then
            let callbacks = EditorCallbacks(fun () -> current.Value)

            let configuration =
                PrettyPrompt.PromptConfiguration(prompt = PrettyPrompt.Highlighting.FormattedString("bjo> "))

            Some(new PrettyPrompt.Prompt(historyFile (), callbacks, null, configuration), callbacks)
        else
            None

    let read =
        match editor with
        | Some(prompt, callbacks) -> editorEntry prompt callbacks
        | None -> fun () -> readEntry "bjo> " "...> "

    let rec loop (state: State) =
        current <- Some state

        match read () with
        | None ->
            printfn ""
            state
        | Some text ->
            match text.Trim() with
            | "" -> loop state
            | ":quit" | ":q" -> state
            | ":help" | ":h" ->
                help ()
                loop state
            | ":show" ->
                printfn "  :show name  the doc of a visible name"
                loop state
            | entry when entry.StartsWith ":show " ->
                show state (entry.Substring(":show ".Length).Trim())
                loop state
            // The argument is taken from the untrimmed line: a space at its
            // end means the cursor is past the last word, which asks for every
            // name rather than for the ones continuing that word.
            | ":complete" ->
                complete state ""
                loop state
            | entry when entry.StartsWith ":complete " ->
                let raw = text.TrimStart()
                complete state (raw.Substring(":complete ".Length))
                loop state
            | entry ->
                let next = Timing.phase "repl entry" (fun () -> evaluate false state entry |> fst)
                loop next

    loop (initialState directory false) |> ignore

    editor |> Option.iter (fun (prompt, _) -> prompt.DisposeAsync().AsTask().Wait())

    // Before the directory, so that anything the session still owns is released
    // while the session's own files are still where it left them.
    BjolangRuntime.CloseReplSession session |> ignore

    // The session directory goes; the assemblies in it are already loaded, and
    // a loaded assembly does not need its file back.
    if not keep then
        try Directory.Delete(directory, true) with _ -> ()

    0

// ---------------------------------------------------------------------------
// A session that a program holds
// ---------------------------------------------------------------------------

/// Hosted entries run one at a time: the compiler's state is the process's.
let private hostedLock = obj ()

/// The width of what an expression entry's first line has in front of the
/// text: see `entrySource`.
let private expressionWrapper = $"(def %s{valueName} ".Length

/// A location written in a message: file, line and column.
let private writtenLocation = Text.RegularExpressions.Regex(@"\bat (\S+):(\d+):(\d+)")

/// A position in an entry's own file, as a message writes it.
let private entryPosition =
    Text.RegularExpressions.Regex(
        @"\b" + Text.RegularExpressions.Regex.Escape Naming.replEntryModulePrefix + @"\d+\.bjo:(\d+):(\d+)"
    )

/// A column of an entry's file as a column of the text the program gave: on
/// an expression's first line, the wrapper is taken off.
let private unwrapped (expression: bool) (line: int) (column: int) =
    if expression && line = 1 then max 1 (column - expressionWrapper) else column

/// `text` with each position in the entry's own file written
/// `<repl>:LINE:COLUMN`, as the reader writes its own, in the text the
/// program gave.
let private relocated (expression: bool) (text: string) =
    entryPosition.Replace(
        text,
        fun m ->
            let l = int m.Groups[1].Value
            $"<repl>:%d{l}:%d{unwrapped expression l (int m.Groups[2].Value)}"
    )

/// A diagnostic as the program sees it.
/// - A position in the entry's own file is a line and a column of the text
///   the program gave, in the fields and in the text (see `relocated`).
/// - A position elsewhere, in a module the entry imports, is only in the
///   text.
let private messageOf (expression: bool) (d: Diagnostics.Diagnostic) : Bjolang.Runtime.ReplMessage =
    let inEntry (file: string) =
        Path.GetFileName(file).StartsWith(Naming.replEntryModulePrefix)

    let line, column =
        match Diagnostics.rangeOf d with
        | Some r when inEntry r.File -> r.Start.Line, r.Start.Column + 1
        | _ -> 0, 0

    Bjolang.Runtime.ReplMessage(
        relocated expression (Diagnostics.humanize d.Message),
        line,
        unwrapped expression line column,
        d.Severity = Diagnostics.Error
    )

/// The message of an entry that failed without a diagnostic of the
/// collector: one the reader or code generation raised, or one the REPL
/// wrote itself. Its location is the one written in it (see `relocated`).
let private messageOfOutput (expression: bool) (output: string) : Bjolang.Runtime.ReplMessage =
    let text = relocated expression (output.Trim())
    let m = writtenLocation.Match text

    if m.Success && m.Groups[1].Value = "<repl>" then
        Bjolang.Runtime.ReplMessage(text, int m.Groups[2].Value, int m.Groups[3].Value, true)
    else
        Bjolang.Runtime.ReplMessage(text, 0, 0, true)

/// A session that a program holds: see `openHosted`.
type private HostedSession(directory: string, keep: bool) =
    let mutable state = initialState directory true
    let mutable closed = false
    /// The names of `Knows`, for the entry number `state.Next` they were
    /// found at.
    let mutable known: (int * Collections.Generic.HashSet<string>) option = None

    /// `f ()` under the session's lock, or `busy` when an entry holds it:
    /// for calls from a keystroke, which must not wait for an entry.
    let withoutWaiting (busy: 'a) (f: unit -> 'a) : 'a =
        if Threading.Monitor.TryEnter hostedLock then
            try
                if closed then busy else f ()
            finally
                Threading.Monitor.Exit hostedLock
        else
            busy

    interface Bjolang.Runtime.IReplSession with
        member _.Evaluate(text: string) : Bjolang.Runtime.ReplOutcome =
            lock hostedLock (fun () ->
                if closed then
                    raise (ObjectDisposedException "the REPL session is closed")

                // `panic!` in an entry raises, as at the prompt, and only
                // while the entry runs: in the program's own code it ends the
                // program.
                let saved =
                    BjolangRuntime.parametersubpush_BANG (BjolangRuntime.currentlysubinsubrepl, true)

                let (next, outcome), output =
                    try
                        Diagnostics.captured (fun () -> evaluate false state text)
                    finally
                        BjolangRuntime.dynsubrestore_BANG saved |> ignore

                state <- next

                let make kind (result: obj) shown names messages (raised: exn) =
                    Bjolang.Runtime.ReplOutcome(kind, result, shown, names, messages, raised, output)

                match outcome with
                | EntryValue(value, shown) -> make Bjolang.Runtime.ReplOutcome.Value value shown [||] [||] null
                | EntryDone -> make Bjolang.Runtime.ReplOutcome.Done null "" [||] [||] null
                | EntryDefined names -> make Bjolang.Runtime.ReplOutcome.Defined null "" (List.toArray names) [||] null
                | EntryFailed expression ->
                    let messages =
                        match Diagnostics.snapshot () with
                        | [] -> [| messageOfOutput expression output |]
                        | diagnostics -> diagnostics |> List.map (messageOf expression) |> List.toArray

                    make Bjolang.Runtime.ReplOutcome.Failed null "" [||] messages null
                | EntryRaised ex -> make Bjolang.Runtime.ReplOutcome.Raised null "" [||] [||] ex
                | EntryNothing -> make Bjolang.Runtime.ReplOutcome.Nothing null "" [||] [||] null)

        member _.IsBound(name: string) =
            lock hostedLock (fun () -> state.Entries |> List.exists (fun e -> Set.contains name e.Provides))

        member _.Complete(text: string) : Bjolang.Runtime.ReplCompletion =
            withoutWaiting Bjolang.Runtime.ReplCompletion.WhileBusy (fun () ->
                let (start, _), chosen = completions state text text.Length

                Bjolang.Runtime.ReplCompletion(
                    text.Substring(start),
                    chosen |> List.map (fun c -> c.Name) |> List.toArray,
                    chosen |> List.map describe |> List.toArray,
                    false
                ))

        member _.Knows(name: string) : int =
            withoutWaiting -1 (fun () ->
                let names =
                    match known with
                    | Some(next, names) when next = state.Next -> names
                    | _ ->
                        let names =
                            Collections.Generic.HashSet<string>(
                                (cachedVisibleNames state |> List.map (fun v -> v.Name)) @ specialForms,
                                StringComparer.Ordinal
                            )

                        known <- Some(state.Next, names)
                        names

                if names.Contains name then 1 else 0)

    interface IDisposable with
        member _.Dispose() =
            lock hostedLock (fun () ->
                if not closed then
                    closed <- true

                    if not keep then
                        try
                            Directory.Delete(directory, true)
                        with _ ->
                            ())

/// Raises `ReplHostException` when the program runs another build of the
/// runtime than the one entries are compiled against. An entry would then
/// fail at a call that changed, with `MissingMethodException`.
let private checkSameBuild () =
    let loaded = typeof<BjolangRuntime>.Assembly

    match Paths.runtimeAssemblies |> List.tryFind (fun p -> Path.GetFileName p = "BjolangRuntime.dll") with
    | Some file when File.Exists file ->
        if Bjolang.Runtime.BjoInterfaceFile.MvidOf file <> loaded.ManifestModule.ModuleVersionId then
            raise (
                Bjolang.Runtime.ReplHostException(
                    Bjolang.Runtime.ReplHostException.OtherBuild,
                    $"the program runs the Bjolang runtime at %s{loaded.Location}, and the compiler compiles entries against %s{file}, which is of another build. Build the program with this compiler."
                )
            )
    | _ -> ()

/// Opens a session for a program that hosts the compiler.
///
/// - `Bjolang.Runtime.ReplHost.Open` calls this by reflection, after it has
///   loaded the compiler into a load context of its own.
/// - `rootsFile`: the program's package roots (`.bjo/roots`), for entries
///   that import its modules, or "".
/// - The package's frameworks file and restored NuGet packages are read from
///   beside the roots file, where `bjo` writes them (`.bjo/frameworks`,
///   `.bjo/nuget/root`), when they are there. A module of the package is then
///   compiled as `bjo build` compiled it, and its build record matches: without
///   them, the session took every module `bjo build` had built for stale, and
///   built it again under the program that had loaded it.
/// - The session's generation takes the program's assemblies, so entries and
///   the program share their types.
/// - Raises `ReplHostException`: a runtime of another build, or a roots file
///   that cannot be read.
[<CompiledName("OpenHosted")>]
let openHosted (rootsFile: string) : Bjolang.Runtime.IReplSession =
    lock hostedLock (fun () ->
        checkSameBuild ()
        Build.installDependencyBackend ()

        let beside (relative: string) (exists: string -> bool) =
            if rootsFile = "" then
                None
            else
                let path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath rootsFile), relative)
                if exists path then Some path else None

        let frameworks = beside "frameworks" File.Exists
        let nuget = beside (Path.Combine("nuget", "root")) Directory.Exists

        match ProjectInputs.install (if rootsFile = "" then None else Some rootsFile) frameworks [] nuget with
        | Ok() -> ()
        | Error message ->
            raise (Bjolang.Runtime.ReplHostException(Bjolang.Runtime.ReplHostException.BadCompiler, message))

        prepare ()
        let directory, keep = sessionDirectory ()
        new HostedSession(directory, keep) :> Bjolang.Runtime.IReplSession)
