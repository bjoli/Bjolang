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

module Bjolang.Pipeline

open System
open System.IO
open Bjolang.Lexer
open Bjolang.Ast
open Bjolang.LetRecify

let unionLexerRanges (r1: Lexer.Range) (r2: Lexer.Range) : Lexer.Range =
    // The two ranges can come from different files once `include` is involved.
    // The opening one wins: it is where the form the caller is describing began.
    { r1 with End = r2.End }

/// `&` as a spelling of `&1` inside `#(...)`.
///
/// A nested `#(...)` needs no exception. The reader has already turned it into
/// a `fun` of its own, its placeholders renamed (see `renamePlaceholders`),
/// before this runs — which is also what keeps `&` inside a `#(...)` inside a
/// `->` the lambda's rather than the thread's.
let rec expandBareArg (expr: SExpr) : SExpr =
    match expr with
    | SAtom({ Token = Lexer.Symbol (Name.Is "&") } as atom) -> SAtom { atom with Token = Lexer.Symbol (Name.ofString "&1") }
    | SList(items, r) -> SList(List.map expandBareArg items, r)
    | other -> other

let rec collectPositionalArgs (expr: SExpr) : Set<int> =
    match expr with
    | SAtom { Token = Lexer.Symbol sym } when (Name.text sym).Length > 1 && (Name.text sym).StartsWith("&") ->
        match System.Int32.TryParse((Name.text sym).Substring(1)) with
        | true, n when n > 0 -> Set.singleton n
        | _ -> Set.empty
    | SList(items, _) ->
        items |> List.map collectPositionalArgs |> Set.unionMany
    | _ -> Set.empty

/// `expr` with each placeholder of `names` written as its fresh name.
///
/// A `#(...)`'s parameters are its `&1`, `&2`… and the reader reads an inner
/// `#(...)` before the one around it. Kept as `&1`, the inner one's parameter
/// would be counted as the outer one's too: `#(wrap e #(f &))` was a function
/// of one argument rather than a thunk. Renamed, it is a name like any other.
let rec private renamePlaceholders (names: Map<Name, Name>) (expr: SExpr) : SExpr =
    match expr with
    | SAtom({ Token = Lexer.Symbol sym } as atom) when names.ContainsKey sym ->
        SAtom { atom with Token = Lexer.Symbol names[sym] }
    | SList(items, r) -> SList(List.map (renamePlaceholders names) items, r)
    | other -> other

/// Folds `#'` into `(syntax-quote form)`.
///
/// `#'` is a prefix on the *form* after it, and which shapes a form can take is
/// the reader's whole job — a list, a vector literal, a comprehension, an atom,
/// or another `#'`. Rather than enumerate those at the token level, the reader
/// emits `#'` as an ordinary atom and this runs once a level's forms are known,
/// where "the next form" is just the next element.
///
/// Right to left, so `#'#'x` nests the way it reads.
let rec private collapseSynQuote (nodes: SExpr list) : SExpr list =
    match nodes with
    | SAtom({ Token = SynQuote } as q) :: rest ->
        match collapseSynQuote rest with
        | form :: tail ->
            let head = SAtom { Token = Lexer.Symbol (Name.ofString "syntax-quote"); Range = q.Range }
            SList([ head; form ], unionLexerRanges q.Range (getRange form)) :: tail
        | [] -> failwithf $"Unexpected #' at end of form at %s{Lexer.formatPos q.Range}"
    | node :: rest -> node :: collapseSynQuote rest
    | [] -> []

/// A bracket as the source writes it, for the reader's diagnostics.
let private bracketText (t: Lexer.Token) =
    match t with
    | LParen -> "("
    | RParen -> ")"
    | LBracket -> "["
    | RBracket -> "]"
    | LBrace -> "{"
    | RBrace -> "}"
    | _ -> "?"

/// The bracket that closes `opener`.
let private closerOf (opener: Lexer.Token) =
    match opener with
    | LBracket -> RBracket
    | LBrace -> RBrace
    | _ -> RParen

/// Reads the forms in `tokens` up to the bracket that closes `opener`, and
/// returns them with the tokens from that bracket on. With no opener it reads
/// to the end.
///
/// Every bracket has to be closed, by its own kind, and nothing may be closed
/// that was not opened. Each of those is an error rather than something to
/// make the best of, because what the reader would otherwise do is guess: the
/// end of the file closed every open form, any closing bracket closed any
/// opening one, and a stray closing bracket at the top ended the file, so
/// that the forms after it were silently not compiled at all.
let rec private readIn (opener: LexedToken option) (tokens: LexedToken list) : SExpr list * LexedToken list =
    let isDot = function SAtom { Token = Dot } -> true | _ -> false

    /// Reads the body of a bracketed form, up to its closing bracket, and puts
    /// whatever `undotted` says at the head.
    ///
    /// With `dotMakesTuple`, a dot anywhere in the body makes the form a tuple
    /// regardless of how it was introduced. Only `(...)` says so: inside `[...]`
    /// and `{...}` a dot is an ordinary element, because a vec literal and a
    /// comprehension are not spellings of a tuple.
    ///
    /// `bracket` opens the form and `rangeFrom` opens the range the result
    /// spans — they differ for a quoted list, where the quote comes first.
    let readForm
        (dotMakesTuple: bool)
        (bracket: LexedToken)
        (rangeFrom: Lexer.Range)
        (undotted: SExpr list -> SExpr list)
        rest
        =
        let startRange = bracket.Range

        // The tokens after the form begin with its closing bracket, which is
        // where its range ends.
        let endRange, afterList =
            match readIn (Some bracket) rest with
            | innerNodes, closer :: after -> closer.Range, (innerNodes, after)
            | innerNodes, [] -> startRange, (innerNodes, [])

        let innerNodes, afterList = afterList
        let listRange = unionLexerRanges rangeFrom endRange

        let finalNodes =
            if dotMakesTuple && List.exists isDot innerNodes then
                let tupleToken = { Token = Lexer.Symbol (Name.ofString "Tuple"); Range = startRange }
                SAtom tupleToken :: List.filter (not << isDot) innerNodes
            else
                undotted innerNodes

        SList(finalNodes, listRange), afterList

    /// Prepends a reserved head — `vec-literal`, `array-literal`,
    /// `comprehension` — to a body.
    let headed (name: Name) (r: Lexer.Range) (innerNodes: SExpr list) =
        SAtom { Token = Lexer.Symbol name; Range = r } :: innerNodes

    // Every level ends at one of these four, so collapsing here covers all of
    // them and nothing else has to know about `#'`.
    let rec loop acc remaining =
        match remaining with
        | [] ->
            match opener with
            | None -> collapseSynQuote (List.rev acc), []
            | Some o ->
                failwithf
                    $"Syntax error at %s{Lexer.formatPos o.Range}: the '%s{bracketText o.Token}' opened here is never closed. The file ends first."
        | ({ Token = (RParen | RBracket | RBrace) } as closer) :: rest ->
            match opener with
            // The closer is handed back with the rest, for `readForm` to end
            // the form's range at.
            | Some o when closerOf o.Token = closer.Token -> collapseSynQuote (List.rev acc), closer :: rest
            | Some o ->
                failwithf
                    $"Syntax error at %s{Lexer.formatPos o.Range}: the '%s{bracketText o.Token}' opened here is closed by the '%s{bracketText closer.Token}' at %s{Lexer.formatPos closer.Range}. A form opened with '%s{bracketText o.Token}' is closed with '%s{bracketText (closerOf o.Token)}'."
            | None ->
                failwithf
                    $"Syntax error at %s{Lexer.formatPos closer.Range}: this '%s{bracketText closer.Token}' closes nothing. Every bracket before it is already closed."

        // Quoted list: '(items...) → (quoted-list items...)
        | { Token = Quote; Range = qr } :: ({ Token = LParen } as bracket) :: rest ->
            let node, afterList = readForm true bracket qr (headed (Name.ofString "quoted-list") qr) rest
            loop (node :: acc) afterList

        // Function shorthand: #(+ &1 &2 5) → (fun (&1 &2) (+ &1 &2 5))
        //
        // `&` is `&1`, for the one-argument case that has no number to tell
        // apart: #(+ & 5).
        | { Token = Hash; Range = hr } :: ({ Token = LParen } as bracket) :: rest ->
            let rawBody, afterList = readForm true bracket hr id rest
            let bodySList = expandBareArg rawBody
            let argIndices = collectPositionalArgs bodySList
            let maxArg = if Set.isEmpty argIndices then 0 else Set.maxElement argIndices
            let names = Map.ofList [ for i in 1 .. maxArg -> Name.ofString $"&{i}", Gensym.fresh $"&{i}" ]
            let paramNames = [ for i in 1 .. maxArg -> names[Name.ofString $"&{i}"] ]
            let funToken = SAtom { Token = Lexer.Symbol (Name.ofString "fun"); Range = hr }
            let paramList = SList(paramNames |> List.map (fun p -> SAtom { Token = Lexer.Symbol p; Range = hr }), hr)
            let lambdaSExpr = SList([ funToken; paramList; renamePlaceholders names bodySList ], getRange bodySList)
            loop (lambdaSExpr :: acc) afterList

        // Array literal: #[items...] → (array-literal items...)
        //
        // The range starts at the `#`, so a diagnostic underlines the literal
        // and not the bracket half of it.
        | { Token = Hash; Range = hr } :: ({ Token = LBracket } as bracket) :: rest ->
            let node, afterList = readForm false bracket hr (headed (Name.ofString "array-literal") hr) rest
            loop (node :: acc) afterList

        // Hash macro call: #name(args...) or #name[args...] → (#name args...)
        //
        // The lexer only makes a `#name` symbol when a bracket follows it, so
        // the second token is always one of these two. A dot directly among
        // the arguments is handed to the macro as written rather than making
        // the form a tuple, which would lose the head; an argument that is
        // itself a `(k . v)` gets the tuple rule from its own parentheses.
        | { Token = Lexer.Symbol name; Range = hr } :: ({ Token = (LParen | LBracket) } as bracket) :: rest when
            (Name.text name).StartsWith "#"
            ->
            let node, afterList = readForm false bracket hr (headed name hr) rest
            loop (node :: acc) afterList

        | ({ Token = LParen; Range = r } as bracket) :: rest ->
            let node, afterList = readForm true bracket r id rest
            loop (node :: acc) afterList

        // Comprehension: {collector expr clause...} → (comprehension collector expr clause...)
        //
        // Read as an ordinary list under a reserved head, exactly as a vec
        // literal is; the parser is where it becomes a loop.
        | ({ Token = LBrace; Range = r } as bracket) :: rest ->
            let node, afterList = readForm false bracket r (headed (Name.ofString "comprehension") r) rest
            loop (node :: acc) afterList

        // Vec literal: [items...] → (vec-literal items...)
        | ({ Token = LBracket; Range = r } as bracket) :: rest ->
            let node, afterList = readForm false bracket r (headed (Name.ofString "vec-literal") r) rest
            loop (node :: acc) afterList

        | token :: rest -> loop (SAtom token :: acc) rest

    loop [] tokens

/// Reads every form in `tokens`. The second half of the result is always empty:
/// a bracket left open or closed without being opened is an error, so the
/// reader never stops short of the end. It is kept for the callers that take
/// the pair apart.
let read (tokens: LexedToken list) : SExpr list * LexedToken list = readIn None tokens

/// The element types `(include-bytes "path" #:of t)` takes, and their size in
/// bytes. `byte` is the default.
let includeBytesElements = [ "byte", 1; "int", 4; "long", 8 ]

/// Replaces each `(include-bytes "path")` and `(include-bytes "path" #:of t)`
/// in `form`, at any depth, with `(%include-bytes-t "<base64>")`.
///
/// - The path resolves relative to the directory of `filePath`, as an
///   `include` does, and is under the same `Paths.importRefusal` rule.
/// - The data is carried in the form, so a published inline body or a macro
///   that moves the form keeps it.
/// - Returns the rewritten form and the files it read. They are sources of the
///   module: a change to one rebuilds it.
/// - Raises when the file is missing, or its length is not a whole number of
///   elements.
let private expandIncludeBytes (filePath: string) (form: SExpr) : SExpr * Set<string> =
    let mutable read = Set.empty

    let rec go (s: SExpr) =
        match s with
        | SList(SAtom { Token = Lexer.Symbol (Name.Is "include-bytes"); Range = hr } :: args, r) ->
            let where = Lexer.formatPos r

            let rel, elem =
                match args with
                | [ SAtom { Token = Lexer.StringLit p } ] -> p, "byte"
                | [ SAtom { Token = Lexer.StringLit p }; SAtom { Token = Lexer.Keyword (Name.Is "of") }; SAtom { Token = Lexer.Symbol t } ] -> p, Name.text t
                | _ ->
                    failwithf
                        "Syntax error in include-bytes at %s: expected (include-bytes \"path\") or (include-bytes \"path\" #:of type), the path a string literal."
                        where

            let size =
                match List.tryFind (fun (n, _) -> n = elem) includeBytesElements with
                | Some(_, size) -> size
                | None ->
                    let known = includeBytesElements |> List.map fst |> String.concat ", "
                    failwithf "Syntax error in include-bytes at %s: #:of %s is not one of %s." where elem known

            let target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(filePath: string), rel))

            if not (File.Exists target) then
                failwithf "Include Error: cannot find '%s' of include-bytes at %s (looked for %s)" rel where target

            if not TypeEnv.compilingReplEntry.Value then
                match Paths.importRefusal filePath target with
                | Some why -> failwithf $"Include Error at %s{where}: %s{why}"
                | None -> ()

            let bytes = File.ReadAllBytes target

            if bytes.Length % size <> 0 then
                failwithf
                    "Include Error: '%s' of include-bytes at %s is %d bytes, which is not a whole number of %s elements of %d bytes."
                    rel
                    where
                    bytes.Length
                    elem
                    size

            read <- Set.add target read
            let marker = SAtom { Token = Lexer.QuotedSymbol(Name.ofString $"include-bytes-%s{elem}"); Range = hr }
            let data = SAtom { Token = Lexer.StringLit(Convert.ToBase64String bytes); Range = r }
            SList([ marker; data ], r)
        | SList(items, r) -> SList(List.map go items, r)
        | SAtom _ -> s

    let out = go form
    out, read

/// Splices the top-level forms of other files in at the position of each
/// `(include "path")`.
///
/// Unlike `import`, an include produces no module of its own: the forms become
/// part of the including file, exactly as if they had been typed there. That is
/// what makes it usable for splitting one module across files — the included
/// definitions are in scope without needing to be exported, and there is no
/// second module for the code generator to reach.
///
/// Paths resolve relative to the directory of the file doing the including, so
/// a chain of includes follows the files rather than the process's working
/// directory.
/// Returns the expanded forms and every file they came from, `filePath`
/// included. The second half is what staleness is judged against: an included
/// file is part of the module's source but is not the file the `.dll` is named
/// after, so editing one has to force a rebuild just as editing the module
/// itself does.
let rec private expandIncludes
    (activeFiles: string list)
    (filePath: string)
    (forms: SExpr list)
    : SExpr list * Set<string> =
    let includedFrom (r: Lexer.Range) = Lexer.formatPos r
    let mutable visited = Set.singleton filePath

    let expanded =
        forms
        |> List.collect (fun form ->
            match form with
            | SList([ SAtom { Token = Lexer.Symbol (Name.Is "include") }; SAtom { Token = Lexer.StringLit rel } ], r) ->
                let target =
                    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(filePath: string), rel))

                if List.contains target activeFiles then
                    let chain =
                        (List.rev (target :: activeFiles))
                        |> List.map Path.GetFileName
                        |> String.concat " -> "

                    failwithf
                        "Include Error: '%s' includes itself at %s. Include chain: %s"
                        (Path.GetFileName target)
                        (includedFrom r)
                        chain

                if not (File.Exists target) then
                    failwithf
                        "Include Error: cannot find '%s' included at %s (looked for %s)"
                        rel
                        (includedFrom r)
                        target

                // An included file is the including module's code, so it is
                // under the rule an import is.
                if not TypeEnv.compilingReplEntry.Value then
                    match Paths.importRefusal filePath target with
                    | Some why -> failwithf $"Include Error at %s{includedFrom r}: %s{why}"
                    | None -> ()

                let source = Paths.readSource target
                let innerForms, _ = Lexer.tokenizeSource target source |> read
                let inner, innerVisited = expandIncludes (target :: activeFiles) target innerForms
                visited <- Set.union visited innerVisited
                inner

            | SList(SAtom { Token = Lexer.Symbol (Name.Is "include") } :: _, r) ->
                failwithf
                    "Include Error: malformed include at %s. Expected (include \"path\")"
                    (includedFrom r)

            // `(:doc #:file "x.bjodoc")`: a file of docs, spliced as an
            // include is, so that it is one of the module's sources and a
            // change to it rebuilds the module.
            | form when (Docs.fileForm form).IsSome ->
                let rel, r = (Docs.fileForm form).Value
                let target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(filePath: string), rel))

                if not (File.Exists target) then
                    failwithf
                        "Syntax error in (:doc #:file ...) at %s: cannot find '%s' (looked for %s)."
                        (includedFrom r)
                        rel
                        target

                let innerForms, _ = Lexer.tokenizeSource target (Paths.readSource target) |> read

                for inner in innerForms do
                    if not (Docs.isDocForm inner) || (Docs.fileForm inner).IsSome then
                        failwithf
                            "Syntax error at %s: a .bjodoc file holds (:doc name ...) and (:doc #:module ...) forms, and nothing else."
                            (includedFrom (getRange inner))

                visited <- Set.add target visited
                innerForms

            | other ->
                let form, read = expandIncludeBytes filePath other
                visited <- Set.union visited read
                [ form ])

    expanded, visited

/// The reader's forms of code the compiler publishes, for
/// `ModuleMetadata.serialize`: a body when `asBody`, and a type declaration
/// otherwise, which is lexed without `Lexer.joinQualified`.
let readPublished (asBody: bool) (text: string) : SExpr list =
    let tokens = Lexer.tokenize "" text
    (if asBody then Lexer.joinQualified tokens else tokens) |> read |> fst

/// `f` run with the macros as they were at `at`, and then as they are again.
///
/// A body read back from metadata is read when it is first used, and reading
/// it consults the macro tables: what it holds was expanded where it was
/// written, but a pattern such as `(Nil)` is a call to a pattern macro if one
/// is called that. It is read with the tables as they were when its assembly
/// was imported, as it was when everything was read then, and not with the
/// macros of whatever was imported after it.
let private withMacrosOf (at: Macro.State) (f: unit -> 'a) : 'a =
    let now = Macro.snapshot ()
    Macro.restore { at with Expansions = now.Expansions }

    try
        f ()
    finally
        Macro.restore now

/// Reads one published constrained body back.
///
/// Not a declaration, unlike an inline template's: nothing is registered under
/// a trait and nothing is checked. `Monomorphise` reads the map directly, and
/// only if some call site asks for a copy.
let private constrainedBodyTemplate
    (macros: Macro.State)
    (source: string)
    (entry: ModuleMetadata.ConstrainedBodyEntry<ModuleMetadata.Code>)
    : TypedAST.InlineTemplate =
    let parse () =
        match entry.Body.Forms 0 with
        | [ form ] -> LetRecify.letrecifyExpr (Parser.parseExpr (readOrigins entry.OriginModule form))
        | _ -> failwithf $"Malformed constrained body in metadata for '%s{entry.Name}'."

    let body = lazy (withMacrosOf macros parse)

    // Parsed with the body, when it is first spliced.
    let parseDefault (name: string, code: ModuleMetadata.Code) =
        match code.Forms 0 with
        | [ form ] -> LetRecify.letrecifyExpr (Parser.parseExpr (readOrigins entry.OriginModule form))
        | _ -> failwithf $"Malformed default of #:%s{name} in metadata for '%s{entry.Name}'."

    let defaults = lazy (withMacrosOf macros (fun () -> List.map parseDefault entry.Keywords))

    { Params = List.map Name.ofString entry.Params
      Keywords = entry.Keywords |> List.map (fst >> Name.ofString)
      Defaults = defaults
      Body = body
      Qualification = entry.Qualification |> List.map (fun (k, v) -> Name.ofString k, Name.ofString v) |> Map.ofList
      OriginModule = entry.OriginModule
      Inline = entry.Inline
      Imported = true }

/// Reads one metadata entry back into a declaration.
///
/// Only the body needs parsing: everything else was a typed field, and the
/// parameter names, the untyped body and the qualification map stay three
/// separate things exactly as they were written.
///
/// The body is decoded and parsed when it is first spliced. The prelude
/// publishes some eight hundred templates and a module uses a few, and parsing
/// them all for every module that imports it was most of what compiling a
/// small one cost. The names it holds were reserved when the metadata was read
/// (`ModuleMetadata.deserialize`).
let private inlineImplDecl
    (macros: Macro.State)
    (source: string)
    (entry: ModuleMetadata.InlineTemplateEntry<ModuleMetadata.Code>)
    : Decl =
    let range: Lexer.Range =
        { Start = entry.Body.Start
          End = entry.Body.End
          File = source
          Module = "" }

    let parse () =
        match entry.Body.Forms 0 with
        // The reader joins consecutive `defun`s into one group. `SeqFusion`
        // recognizes a loop only in the split shape `LetRecify` gives it.
        | [ form ] -> LetRecify.letrecifyExpr (Parser.parseExpr (readOrigins entry.OriginModule form))
        | _ ->
            failwithf $"Malformed inline template body in metadata for '%s{entry.TraitName}.%s{entry.MethodName}'."

    let body = lazy (withMacrosOf macros parse)

    DInlineImpl(
        Name.ofString entry.TraitName,
        Name.ofString entry.MethodName,
        entry.ImplKey,
        entry.OriginModule,
        List.map Name.ofString entry.Params,
        body,
        entry.Qualification |> List.map (fun (k, v) -> Name.ofString k, Name.ofString v),
        range
    )

// ---------------------------------------------------------------------------
// Applying an import's modifiers
// ---------------------------------------------------------------------------

/// The prefix a foreign alias named by an exported body is published under.
///
/// Neither filtered nor renamed. A spliced template refers to it by the name it
/// was published as, wherever the splice lands, so an edge's modifiers must not
/// reach it — the name is not one the importing module ever writes.
let private publishedAliasPrefix = "clr_import__"

/// What a dependency offers, by kind.
///
/// `only`, `except` and `rename` are refused on everything but the defs, so
/// what a name *is* has to be answerable before any of them is applied.
type private ImportSurface =
    { /// Exported bindings, foreign aliases and macros — the names a modifier
      /// may filter or rename.
      Defs: Set<Name>
      /// The `def/hash-extend`s, by bare name. Their own set because `#fl`
      /// is its own namespace: `only`, `except` and `rename` are about the
      /// defs and do not see these, and a `prefix` reaches them as it reaches
      /// everything.
      HashMacros: Set<Name>
      /// The spelling a type is written under here, and the key it resolves
      /// to.
      ///
      /// The key is carried rather than rebuilt from the module name, because
      /// a module publishes two kinds: the ones it declared, keyed by itself,
      /// and the ones it re-exported, keyed by whoever declared them. The
      /// second kind has no derivation from this module's name at all.
      Types: Map<Name, Name>
      /// The same, for the constructors, as pairs: two unions may each have a
      /// case of one name. A record is built by its own name, so its type name
      /// is in here too.
      Constructors: (Name * Name) list
      /// A constructor's key -> its type's key. A constructor follows its
      /// type, so `(only m Figure)` keeps `Figure`'s cases and no others.
      TypeOfCase: Map<Name, Name>
      /// The name source writes for each trait -> its key
      /// (`Naming.traitKey`).
      Traits: Map<Name, Name>
      /// The name source writes for each method -> its key, and the key of
      /// the trait that declares it.
      TraitMethods: Map<Name, Name * Name> }

/// `moduleName` is the dependency's own, and is what a type name is read back
/// through: a declaration is keyed by the module that wrote it, and what an
/// importer spells — with or without a modifier — is the bare name inside that
/// key.
let private surfaceOf
    (moduleName: string)
    (decls: Decl list)
    (carried: Decl list)
    (macros: ModuleMetadata.MacroEntry list)
    (patternMacros: ModuleMetadata.MacroEntry list)
    (hashMacros: ModuleMetadata.MacroEntry list)
    (clauseMacros: ModuleMetadata.MacroEntry list)
    (accMacros: ModuleMetadata.MacroEntry list)
    : ImportSurface =
    let bare (n: Name) = Name.ofString(Naming.bareTypeName moduleName (Name.text n))

    let rec typeDefsIn (ds: Decl list) =
        ds
        |> List.collect (function
            | DType(tds, _)
            | DTypeRec(tds, _) -> tds
            | DModule(_, inner, _) -> typeDefsIn inner
            | _ -> [])

    let typeDefs =
        decls
        |> List.collect (function
            | DType(tds, _)
            | DTypeRec(tds, _) -> tds
            | _ -> [])

    // Over what the module carries too: a re-exported type's declaration is
    // there, and its cases are offered beside it.
    let typeOfCase =
        typeDefsIn (decls @ carried)
        |> List.collect (fun td ->
            match td.Kind with
            | Union cases ->
                cases
                |> List.map (function
                    | SimpleCase(n, _) -> n, td.Name
                    | DataCase(n, _, _) -> n, td.Name)
            | Record _
            | Newtype _ -> [ td.Name, td.Name ]
            | Alias _ -> [])
        |> Map.ofList

    { Defs =
        (decls
         |> List.collect (function
             // An implicit export, declared under its qualified reference: not
             // a name an import edge offers, or that a modifier may filter.
             | DExtern(visible, _, _, _, _) when Naming.isQualifiedBinding (Name.text visible) -> []
             | DExtern(visible, _, _, _, _) -> [ visible ]
             | DImportExtern(specs, _) ->
                 specs
                 |> List.map (fun s -> s.Alias)
                 |> List.filter (fun a -> not ((Name.text a).StartsWith publishedAliasPrefix))
             | _ -> []))
        @ (macros |> List.map (fun m -> Name.ofString m.Name))
        @ (patternMacros |> List.map (fun m -> Name.ofString m.Name))
        @ (clauseMacros |> List.map (fun m -> Name.ofString m.Name))
        @ (accMacros |> List.map (fun m -> Name.ofString m.Name))
        |> Set.ofList

      HashMacros = hashMacros |> List.map (fun m -> Name.ofString m.Name) |> Set.ofList

      Types =
        (typeDefs |> List.map (fun td -> bare td.Name, td.Name))
        // What a re-export publishes is a spelling for somebody else's
        // declaration, and the spelling arrives as the alias it is. Nothing
        // has to be derived from it: the alias already holds both halves.
        @ (decls
           |> List.choose (function
               | DImportAlias(visible, keyed, AliasType, _) -> Some(visible, keyed)
               | _ -> None))
        |> Map.ofList

      Constructors =
        (typeDefs
         |> List.collect (fun td ->
             match td.Kind with
             | Union cases ->
                 cases
                 |> List.map (function
                     | SimpleCase(n, _) -> bare n, n
                     | DataCase(n, _, _) -> bare n, n)
             // A record and a newtype are constructed by their own name.
             | Record _
             | Newtype _ -> [ bare td.Name, td.Name ]
             | Alias _ -> []))
        @ (decls
           |> List.choose (function
               | DImportAlias(visible, keyed, AliasConstructor, _) -> Some(visible, keyed)
               | _ -> None))
        |> List.distinct

      TypeOfCase = typeOfCase

      // A trait declaration in metadata is named by its key, and its methods
      // by the names source wrote.
      Traits =
        decls
        |> List.choose (function
            | DTrait(key, _, _, _, _, _, _, _, _) -> Some(Name.ofString(Naming.bareTraitName (Name.text key)), key)
            | _ -> None)
        |> Map.ofList

      TraitMethods =
        decls
        |> List.collect (function
            | DTrait(traitKey, _, _, _, signatures, _, _, _, _) ->
                signatures |> List.map (fun (m, _, _) -> m, (Name.ofString(Naming.traitMethodKey (Name.text traitKey) (Name.text m)), traitKey))
            | _ -> [])
        |> Map.ofList }

/// What each of a dependency's defs and macros is called after one import
/// edge's modifiers. A name absent from the result was filtered out.
///
/// Keyed on the original name throughout, because that is what the declarations
/// and the macro entries are keyed on; the value is the spelling this edge
/// produces. Modifiers are applied in the order they nest, innermost first, so
/// `(prefix (rename (m) (a b)) "p/")` yields `p/b`.
let private defRenaming
    (r: Lexer.Range)
    (moduleLabel: string)
    (surface: ImportSurface)
    (modifiers: ImportModifier list)
    : Map<Name, Name> =

    let where = Lexer.formatPos r

    /// Refuses a name `only`, `except` or `rename` may not touch, and a name
    /// the dependency does not offer at all.
    let checkTouchable (form: string) (visible: Map<Name, Name>) (name: Name) : unit =
        let advice =
            if form = "rename" then
                $"(rename ...) applies to defs and macros. Write (prefix-types ...) to rename a module's types, constructors and traits together, or a local (type (: new-name %s{Name.text name})) for one of them."
            else
                "A trait always arrives with its module, so (only ...) and (except ...) do not name one."

        let refuse (what: string) : unit =
            failwithf $"Invalid (%s{form} ...) at %s{where}: '%s{Name.text name}' %s{what}. %s{advice}"

        // A type may be named by `only` and `except`: they decide whether its
        // bare name arrives (see `keptTypes`). A constructor follows its type
        // and is not named on its own.
        let filtersTypes = form = "only" || form = "except"

        if Map.containsKey name surface.Types && filtersTypes then ()
        elif Map.containsKey name surface.Types then refuse "is a type"
        elif List.exists (fst >> (=) name) surface.Constructors && filtersTypes then
            let owner =
                surface.Constructors
                |> List.tryPick (fun (n, key) -> if n = name then Map.tryFind key surface.TypeOfCase else None)
                |> Option.bind (fun key ->
                    surface.Types |> Name.entriesByText |> List.tryPick (fun (n, k) -> if k = key then Some n else None))

            match owner with
            | Some typeName ->
                failwithf
                    $"Invalid (%s{form} ...) at %s{where}: '%s{Name.text name}' is a constructor of '%s{Name.text typeName}', and a constructor follows its type. Name '%s{Name.text typeName}' in (%s{form} ...) to have or leave out the type and all its constructors."
            | None -> refuse "is a constructor"
        elif List.exists (fst >> (=) name) surface.Constructors then refuse "is a constructor"
        elif Map.containsKey name surface.Traits then refuse "is a trait"
        else
            match Map.tryFind name surface.TraitMethods with
            | Some(_, ownerKey) ->
                let owner = Naming.showTraitName (Name.text ownerKey)

                failwithf
                    $"Invalid (%s{form} ...) at %s{where}: '%s{Name.text name}' is a method of the trait '%s{owner}'. A trait method is dispatched under the name it was declared with, so an individual one cannot be remapped — prefix the module that declares the trait instead, which renames its methods together and still dispatches."
            | None ->
                if not (visible |> Map.exists (fun _ v -> v = name)) then
                    failwithf
                        $"Invalid (%s{form} ...) at %s{where}: '%s{Name.text name}' is not exported by %s{moduleLabel}."

    let step (visible: Map<Name, Name>) (m: ImportModifier) : Map<Name, Name> =
        match m with
        | Only names ->
            for n in names do
                checkTouchable "only" visible n

            let keep = Set.ofList names
            visible |> Map.filter (fun _ v -> Set.contains v keep)

        | Except names ->
            for n in names do
                checkTouchable "except" visible n

            let drop = Set.ofList names
            visible |> Map.filter (fun _ v -> not (Set.contains v drop))

        | Prefix a
        | PrefixDefs a -> visible |> Map.map (fun _ v -> Name.ofString(a + Name.text v))

        | Postfix a
        | PostfixDefs a -> visible |> Map.map (fun _ v -> Name.ofString(Name.text v + a))

        | Rename pairs ->
            for (oldName, _) in pairs do
                checkTouchable "rename" visible oldName

            let byOld = Map.ofList pairs

            visible
            |> Map.map (fun _ v ->
                match Map.tryFind v byOld with
                | Some renamed -> renamed
                | None -> v)

        // Types are a spelling of their own, and are renamed where they are
        // resolved rather than by rewriting the declarations that carry them.
        | PrefixTypes _
        | PostfixTypes _ -> visible

    surface.Defs
    |> Set.toList
    |> List.map (fun n -> n, n)
    |> Map.ofList
    |> fun start -> List.fold step start modifiers

/// What each of a dependency's hash macros is called after one import edge's
/// modifiers, keyed and valued on the bare name: `fl` -> `s/fl` for
/// `(prefix (m) "s/")`, and then `#s/fl(...)` is the call.
///
/// Only `prefix` and `postfix` apply. The three that name things — `only`,
/// `except`, `rename` — name defs, and a hash macro is not one; so every hash
/// macro always arrives, under whatever spelling the affixes give it.
let private hashRenaming (surface: ImportSurface) (modifiers: ImportModifier list) : Map<Name, Name> =
    let step (visible: Map<Name, Name>) (m: ImportModifier) =
        match m with
        | Prefix a
        | PrefixDefs a -> visible |> Map.map (fun _ v -> Name.ofString(a + Name.text v))
        | Postfix a
        | PostfixDefs a -> visible |> Map.map (fun _ v -> Name.ofString(Name.text v + a))
        | _ -> visible

    surface.HashMacros
    |> Set.toList
    |> List.map (fun n -> n, n)
    |> Map.ofList
    |> fun start -> List.fold step start modifiers

/// The extra spellings one import edge gives a dependency's types,
/// constructors, traits and trait methods.
///
/// Additional spellings rather than replacements, which is the difference from
/// `defRenaming`. A type declaration keeps its own name because every registry
/// — implementations, inline templates, associated types, union cases — is
/// keyed on it, and an impl travels unconditionally (rule 2), so renaming the
/// key would leave the impls filed under a name nothing looks up. The prefixed
/// name is resolved back to the original before any of those is consulted.
///
/// What it is resolved back *to* is the key: a type's identity is the module
/// that declared it plus its name, so `(prefix-types "a.bjo" "A/")` beside
/// `(prefix-types "b.bjo" "B/")` gives two spellings of two different types
/// rather than two spellings of one.
///
/// The key comes from the surface rather than being rebuilt here. It used to be
/// `Naming.typeKey moduleName original`, which is right for a type the module
/// declared and wrong for one it re-exported — those carry the key of whoever
/// declared them, and there is nothing in this module's name to derive it from.
///
/// `only`, `except` and `rename` contribute nothing here: they are refused on
/// these names outright, and a type always arrives.
let private typeRenaming
    (surface: ImportSurface)
    (modifiers: ImportModifier list)
    : (Name * Name * AliasKind) list =

    // (key, the name source writes, the spelling this edge gives it, kind).
    // The middle one is only here to answer "did a modifier change anything",
    // which is what decides whether a spelling is produced at all.
    let start =
        (surface.Types |> Name.entriesByText |> List.map (fun (n, key) -> key, n, n, AliasType))
        @ (surface.Constructors |> List.map (fun (n, key) -> key, n, n, AliasConstructor))
        @ (surface.Traits |> Name.entriesByText |> List.map (fun (n, key) -> key, n, n, AliasTrait))
        // A method is prefixed with the trait it belongs to. Dispatch resolves
        // through the original, so a systematic prefix costs nothing — which is
        // the reason rule 4 refuses an individual rename and points here.
        @ (surface.TraitMethods |> Name.entriesByText |> List.map (fun (m, (key, _)) -> key, m, m, AliasMethod))

    // The type's own name, for a type and for one of its constructors: what
    // `only` and `except` name.
    let typeNameOf (key: Name) (kind: AliasKind) =
        let typeKey =
            match kind with
            | AliasConstructor -> Map.tryFind key surface.TypeOfCase
            | _ -> Some key

        typeKey
        |> Option.bind (fun tk -> surface.Types |> Map.tryFindKey (fun _ k -> k = tk))

    let named (names: Name list) (key: Name, _: Name, _: Name, kind: AliasKind) =
        match kind with
        | AliasType
        | AliasConstructor ->
            match typeNameOf key kind with
            | Some n -> Some(List.contains n names)
            | None -> None
        | _ -> None

    let step (visible: (Name * Name * Name * AliasKind) list) (m: ImportModifier) =
        match m with
        | Prefix a
        | PrefixTypes a -> visible |> List.map (fun (key, o, v, k) -> key, o, Name.ofString(a + Name.text v), k)
        | Postfix a
        | PostfixTypes a -> visible |> List.map (fun (key, o, v, k) -> key, o, Name.ofString(Name.text v + a), k)
        | Only names -> visible |> List.filter (fun e -> named names e |> Option.defaultValue true)
        | Except names -> visible |> List.filter (fun e -> named names e |> Option.map not |> Option.defaultValue true)
        | _ -> visible

    List.fold step start modifiers
    |> List.filter (fun (_, original, visible, _) -> original <> visible)
    // A record's name is both its type and its constructor, so it arrives
    // twice, once in each namespace.
    |> List.distinctBy (fun (key, _, visible, kind) -> key, visible, kind)
    |> List.map (fun (key, _, visible, kind) -> key, visible, kind)

/// The types one import edge offers, as keys, after its `only` and `except`.
/// A spelling of a type, bare or prefixed, arrives only for these, and a
/// constructor only with its type.
let private offeredTypes (surface: ImportSurface) (modifiers: ImportModifier list) : Set<Name> =
    let keyOf (n: Name) = Map.tryFind n surface.Types

    modifiers
    |> List.fold
        (fun (kept: Set<Name>) m ->
            match m with
            | Only names -> names |> List.choose keyOf |> Set.ofList |> Set.intersect kept
            | Except names -> Set.difference kept (names |> List.choose keyOf |> Set.ofList)
            | _ -> kept)
        (surface.Types |> Map.toSeq |> Seq.map snd |> Set.ofSeq)

/// Whether an import edge spells the module's types and traits its own way,
/// which replaces their bare names.
let private respells (modifiers: ImportModifier list) : bool =
    modifiers
    |> List.exists (function
        | Prefix _
        | Postfix _
        | PrefixTypes _
        | PostfixTypes _ -> true
        | _ -> false)

/// The types, as keys, whose bare names one import edge keeps.
///
/// A modifier that spells the types differently replaces the bare name, as a
/// prefix replaces a def's name. `(prefix-types m "T/")` gives `T/Crate`, and
/// `Crate` is then no name for it, unless another import of `m` keeps it. A
/// prefix that left the bare name in place did not keep the type out of the
/// way: the bare name still took part in "the later import wins", so a later
/// prefixed import took the bare name from an earlier plain one.
///
/// `only` and `except` decide which types there are to keep (`offeredTypes`).
/// A type a module does not name does not crowd its scope: an imported
/// signature names a type by key, and so does a published body, so neither
/// needs the bare name.
let private keptTypes (surface: ImportSurface) (modifiers: ImportModifier list) : Set<Name> =
    if respells modifiers then Set.empty else offeredTypes surface modifiers

/// The keys whose bare spellings one import edge keeps: the kept types, and
/// the constructors of those types. A constructor whose type is not known
/// here goes with the edge's types as a whole.
///
/// And the traits and their methods, unless the edge spells them its own
/// way. A trait always arrives with its module, so `only` and `except` do not
/// leave one out.
let private keptSpellings (surface: ImportSurface) (modifiers: ImportModifier list) : Set<Name> =
    let kept = keptTypes surface modifiers
    let anyKept = not kept.IsEmpty

    let traits =
        if respells modifiers then
            Set.empty
        else
            Seq.append
                (surface.Traits |> Map.toSeq |> Seq.map snd)
                (surface.TraitMethods |> Map.toSeq |> Seq.map (snd >> fst))
            |> Set.ofSeq

    let constructors =
        surface.Constructors
        |> Seq.map snd
        |> Seq.filter (fun key ->
            match Map.tryFind key surface.TypeOfCase with
            | Some owner -> Set.contains owner kept
            | None -> anyKept)
        |> Set.ofSeq

    Set.unionMany [ kept; constructors; traits ]

/// What one import edge offers its importer, as `(namespace, the name the
/// importer sees, what the name stands for, the module that offers it)`.
///
/// "What it stands for" is the thing, not the name: a def's origin module and
/// name, so that a facade and the module it re-exports offer one thing; a
/// foreign alias's .NET member; a type's or constructor's key. Two offers of a
/// name are an ambiguity only when these differ.
let private offeredNames
    (moduleName: string)
    (decls: Decl list)
    (surface: ImportSurface)
    (renaming: Map<Name, Name>)
    (modifiers: ImportModifier list)
    : (Diagnostics.NameSpace * string * string * string * bool) list =
    let provider = Naming.moduleNameOfPath moduleName

    let origins =
        decls
        |> List.collect (function
            | DExtern(visible, origin, _, _, _) ->
                let home = if origin.OriginModule = "" then moduleName else origin.OriginModule
                [ visible, home + "::" + Name.text origin.OriginalName ]
            | DImportExtern(specs, _) -> specs |> List.map (fun s -> s.Alias, "clr:" + s.ClrTarget)
            | _ -> [])
        |> Map.ofList

    let defs =
        renaming
        |> Name.entriesByText
        |> List.map (fun (original, visible) ->
            let thing = Map.tryFind original origins |> Option.defaultValue (moduleName + "::" + Name.text original)
            Diagnostics.ValueName, Name.text visible, thing, provider, false)

    let kept = keptSpellings surface modifiers

    let bare =
        (surface.Types
         |> Name.entriesByText
         |> List.filter (fun (_, key) -> Set.contains key kept)
         |> List.map (fun (n, key) -> Diagnostics.TypeName, Name.text n, Name.text key, provider, true))
        @ (surface.Constructors
           |> List.filter (fun (_, key) -> Set.contains key kept)
           |> List.map (fun (n, key) -> Diagnostics.ValueName, Name.text n, Name.text key, provider, true))
        // A trait and its methods, which arrive with the module.
        @ (surface.Traits
           |> Name.entriesByText
           |> List.filter (fun (_, key) -> Set.contains key kept)
           |> List.map (fun (n, key) -> Diagnostics.TraitName, Name.text n, Name.text key, provider, true))
        @ (surface.TraitMethods
           |> Name.entriesByText
           |> List.filter (fun (_, (key, _)) -> Set.contains key kept)
           |> List.map (fun (n, (key, _)) -> Diagnostics.ValueName, Name.text n, Name.text key, provider, true))

    let spelled =
        typeRenaming surface modifiers
        |> List.choose (fun (key, visible, kind) ->
            match kind with
            | AliasType -> Some(Diagnostics.TypeName, Name.text visible, Name.text key, provider, true)
            | AliasConstructor
            | AliasMethod -> Some(Diagnostics.ValueName, Name.text visible, Name.text key, provider, true)
            | AliasTrait -> Some(Diagnostics.TraitName, Name.text visible, Name.text key, provider, true)
            | AliasDef
            | AliasMacro -> None)

    defs @ bare @ spelled

/// Returns the names one import edge brings into scope that `re-export`
/// accepts, as this module sees them. Constructors and traits are left out,
/// because a type brings its cases and a trait method brings its trait.
let private reExportableNames
    (surface: ImportSurface)
    (renaming: Map<Name, Name>)
    (modifiers: ImportModifier list)
    : Name list =
    let kept = keptSpellings surface modifiers
    let defs = renaming |> Name.entriesByText |> List.map snd
    let hashes = hashRenaming surface modifiers |> Name.entriesByText |> List.map snd

    let types =
        surface.Types
        |> Name.entriesByText
        |> List.filter (fun (_, key) -> Set.contains key kept)
        |> List.map fst

    let methods =
        surface.TraitMethods
        |> Name.entriesByText
        |> List.filter (fun (_, (key, _)) -> Set.contains key kept)
        |> List.map fst

    let spelled =
        typeRenaming surface modifiers
        |> List.choose (fun (_, visible, kind) ->
            match kind with
            | AliasType -> Some visible
            | _ -> None)

    List.distinct (defs @ hashes @ types @ methods @ spelled)

/// Called before each module is parsed, for tools that check another front
/// end against this one. Receives:
/// - the module's absolute path;
/// - each import edge's path and the names `(everything-from ...)` re-exports
///   from it;
/// - the names the imports bind as something other than a macro.
let importNamesProbe: (string -> (ImportPath * Name list) list -> Name seq -> unit) ref =
    ref (fun _ _ _ -> ())

/// Replaces each `(everything-from path)` inside a top-level `(re-export ...)`
/// with the names that this module's imports of `path` bring into scope.
/// `offered` holds each import edge's path and its re-exportable names.
let private expandEverythingFrom (offered: (ImportPath * Name list) list) (forms: SExpr list) : SExpr list =
    let expandItem (item: SExpr) : SExpr list =
        match item with
        | SList([ SAtom({ Token = Lexer.Symbol (Name.Is "everything-from") } as head); pathForm ], r) ->
            let where = Lexer.formatPos r

            let path =
                match DeclParser.parseDecl (SList([ SAtom { head with Token = Lexer.Symbol (Name.ofString "import") }; pathForm ], r)) with
                | DImport([ { Path = path; Modifiers = [] } ], _) -> path
                | _ ->
                    failwithf
                        $"Invalid (everything-from ...) at %s{where}: it takes a module path, such as (std http client) or \"util.bjo\", with no import modifiers. Put the modifiers on the (import ...) instead."

            let names =
                offered
                |> List.filter (fun (p, _) -> p = path)
                |> List.map snd

            if names.IsEmpty then
                failwithf
                    $"Invalid (everything-from ...) at %s{where}: this module does not import that module. Import it, and (everything-from ...) re-exports what the import brings into scope."

            names
            |> List.concat
            |> List.distinct
            |> List.map (fun name -> SAtom { Token = Lexer.Symbol name; Range = r })
        | SList(SAtom { Token = Lexer.Symbol (Name.Is "everything-from") } :: _, r) ->
            failwithf
                $"Invalid (everything-from ...) at %s{Lexer.formatPos r}: it takes exactly one module path."
        | other -> [ other ]

    forms
    |> List.map (fun form ->
        match form with
        | SList((SAtom { Token = Lexer.Symbol (Name.Is "re-export") } as head) :: items, r) ->
            SList(head :: List.collect expandItem items, r)
        | other -> other)

/// The bare type and constructor names an `only` or an `except` left out of
/// every import of their module, with the module and, for a constructor, the
/// name of its type. A module some import spells its own way is left to
/// `hiddenSpellingNote`, which names that spelling.
let private withheldNames
    (edges: (string * ImportSurface * ImportModifier list) seq)
    : Map<string, string * string option> =
    edges
    |> Seq.groupBy (fun (moduleName, _, _) -> moduleName)
    |> Seq.collect (fun (moduleName, group) ->
        let group = List.ofSeq group
        let respelled = group |> List.exists (fun (_, s, ms) -> (keptTypes s ms).IsEmpty && not (offeredTypes s ms).IsEmpty)

        if respelled then
            Seq.empty
        else
            let (_, surface, _) = List.head group
            let kept = group |> List.map (fun (_, s, ms) -> keptSpellings s ms) |> Set.unionMany
            let provider = Naming.moduleNameOfPath moduleName
            // Each key's spelling, the first by text where a key has several.
            let spellingOfKey =
                lazy
                    surface.Types
                    |> Map.fold
                        (fun acc n key ->
                            match Map.tryFind key acc with
                            | Some other when System.String.CompareOrdinal(Name.text other, Name.text n) <= 0 -> acc
                            | _ -> Map.add key n acc)
                        Map.empty

            let typeName (key: Name) = Map.tryFind key spellingOfKey.Value |> Option.map Name.text

            let types =
                surface.Types
                |> Map.toSeq
                |> Seq.filter (fun (_, key) -> not (Set.contains key kept))
                |> Seq.map (fun (n, _) -> Name.text n, (provider, None))

            let constructors =
                surface.Constructors
                |> Seq.filter (fun (n, key) -> not (Set.contains key kept) && not (Map.containsKey n surface.Types))
                |> Seq.map (fun (n, key) ->
                    Name.text n, (provider, Map.tryFind key surface.TypeOfCase |> Option.bind typeName))

            Seq.append types constructors)
    |> Map.ofSeq

/// The names offered as two or more different things, who offers each, and
/// whether one of them is a type or a constructor.
let private ambiguousNames
    (offers: (Diagnostics.NameSpace * string * string * string * bool) seq)
    : Map<Diagnostics.NameSpace * string, string list * bool> =
    offers
    |> Seq.groupBy (fun (space, name, _, _, _) -> space, name)
    |> Seq.choose (fun (key, group) ->
        let things = group |> Seq.map (fun (_, _, thing, _, _) -> thing) |> Seq.distinct |> List.ofSeq

        // Cases of different unions are told apart by type where they are
        // used (`InferExpr.caseCandidates`), so they are no ambiguity here.
        let onlyCases = things |> List.forall (fun t -> (Naming.unionOfCaseKey t).IsSome)

        if things.Length > 1 && not onlyCases then
            let providers = group |> Seq.map (fun (_, _, _, provider, _) -> provider) |> Seq.distinct |> List.ofSeq
            Some(key, (providers, group |> Seq.exists (fun (_, _, _, _, withModule) -> withModule)))
        else
            None)
    |> Map.ofSeq

/// The names a module's own top-level declarations give, which win over an
/// import's (rule 1).
let private ownNames (decls: Decl list) : Set<Name> =
    decls
    |> List.collect (function
        | DDef(n, _, _)
        | DDefMutable(n, _, _) -> [ n ]
        | DDefun(n, _, _, _, _) -> [ n ]
        | DDefDouble(n, _, _, _, _) -> [ n ]
        | DDefTuple(ns, _, _) -> ns
        | DDefPattern(pattern, _, _) -> patternBinders pattern
        | DType(tds, _)
        | DTypeRec(tds, _) ->
            tds
            |> List.collect (fun td ->
                td.Name
                :: (match td.Kind with
                    | Union cases ->
                        cases
                        |> List.map (function
                            | SimpleCase(n, _) -> n
                            | DataCase(n, _, _) -> n)
                    | _ -> []))
        | DTrait(n, _, _, _, signatures, _, _, _, _) -> n :: (signatures |> List.map (fun (m, _, _) -> m))
        | DAlias(visible, _, _) -> [ visible ]
        | DImportExtern(specs, _) -> specs |> List.map (fun s -> s.Alias)
        | DImportClass(specs, _) -> specs |> List.map (fun s -> s.Alias)
        | _ -> [])
    |> Set.ofList

/// The names one import edge binds as something other than a macro: its
/// bindings and foreign aliases under the names `renaming` gives them, and its
/// types, constructors and trait methods.
let private plainNamesOf (decls: Decl list) (surface: ImportSurface) (renaming: Map<Name, Name>) : Name list =
    let bindings =
        decls
        |> List.collect (function
            | DExtern(visible, _, _, _, _) -> [ visible ]
            | DImportExtern(specs, _) -> specs |> List.map (fun s -> s.Alias)
            | _ -> [])
        |> List.choose (fun n -> Map.tryFind n renaming)

    bindings
    @ (surface.Types |> Map.keys |> Name.sortByText)
    @ (surface.Constructors |> List.map fst)
    @ (surface.TraitMethods |> Map.keys |> Name.sortByText)

/// The imported macros a module's `(export ...)` or `(re-export ...)` names,
/// by kind, and the declarations without them.
///
/// - A name counts for each kind of macro it is bound to by an import, and
///   `own` does not define: a `def/macro`, a `def/pattern`, a
///   `def/hash-extend` (by its bare name, `fl` for `#fl`), a
///   `def/loop-clause` or a `def/acc-clause`. One name can publish several:
///   `map` is a binding and `#map`.
/// - Each is published under its name here, with the module and transformer
///   it had where it was defined, so a chain of re-exports names the
///   original.
/// - The name is taken out of the declaration, which asks each name for a
///   binding or a type. It stays when `plain` has it: an import binds it as a
///   binding or a type too.
/// - Also returns the bindings their templates may name, as (module, name):
///   the defining module's exports (`MacroBinding.Exports`).
let private takeMacroExports (own: Set<Name>) (plain: Set<Name>) (decls: Decl list) =
    let written =
        decls
        |> List.collect (function
            | DExport(names, _)
            | DReExport(names, _) -> names
            | _ -> [])
        |> List.filter (fun name -> not (Set.contains name own))
        |> List.distinct

    let ofKind (tryKind: Name -> Macro.MacroBinding option) =
        written |> List.choose (fun name -> tryKind name |> Option.map (fun binding -> name, binding))

    let macros = ofKind Macro.tryImported
    let patterns = ofKind Macro.tryImportedPattern
    let hashes = ofKind Macro.tryImportedHash
    let clauses = ofKind Macro.tryImportedClause
    let accs = ofKind Macro.tryImportedAcc

    let entriesOf (bindings: (Name * Macro.MacroBinding) list) =
        bindings
        |> List.map (fun (name, binding) ->
            ({ Name = Name.text name
               ModuleName = binding.ModuleName
               Transformer = Name.text binding.Transformer }
            : ModuleMetadata.MacroEntry))

    let scope =
        macros @ patterns @ hashes @ clauses @ accs
        |> List.collect (fun (_, binding) ->
            binding.Exports
            |> Name.entriesByText
            |> List.map (fun (name, home) -> (if home = "" then binding.ModuleName else home), name))
        |> List.distinct

    let taken =
        (macros @ patterns @ hashes @ clauses @ accs)
        |> List.map fst
        |> List.filter (fun name -> not (Set.contains name plain))
        |> Set.ofList

    let decls =
        decls
        |> List.map (function
            | DExport(names, r) -> DExport(names |> List.filter (fun n -> not (Set.contains n taken)), r)
            | DReExport(names, r) -> DReExport(names |> List.filter (fun n -> not (Set.contains n taken)), r)
            | d -> d)

    (entriesOf macros, entriesOf patterns, entriesOf hashes, entriesOf clauses, entriesOf accs), scope, decls

/// A dependency's declarations as every edge that reaches it sees them.
///
/// The spellings are a list rather than one name, which is rule 10: a module
/// imported twice under different modifiers contributes both, and the
/// declaration is duplicated once per spelling.
///
/// A binding no edge keeps under the name it was published as is still bound,
/// under its qualified reference — `BjoMod.std.hashset_Module::seq->hashset` —
/// which source cannot write. A published body may name it: `list->hashset`
/// calls `seq->hashset`, and an importer that took only `list->hashset` still
/// has to be able to check a copy of it, or splice it. The body's
/// qualification map names exactly this spelling, and
/// `AlphaRename.reachHidden` points the body at it before the check.
let private applyDefRenaming (moduleName: string) (renaming: Map<Name, Name list>) (decls: Decl list) : Decl list =
    let visible (n: Name) =
        match Map.tryFind n renaming with
        | Some names -> names
        | None -> []

    // A trait's methods are bound under their keys by the trait, whatever
    // an edge calls them, so a deprecation of one stays under its key.
    let methodKeys =
        decls
        |> List.collect (function
            | DTrait(key, _, _, _, signatures, _, _, _, _) ->
                signatures |> List.map (fun (m, _, _) -> Name.ofString(Naming.traitMethodKey (Name.text key) (Name.text m)))
            | _ -> [])
        |> Set.ofList

    decls
    |> List.collect (fun d ->
        match d with
        | DDeprecated(name, _, _) when Set.contains name methodKeys -> [ d ]
        | DExtern(name, origin, t, constraints, r) ->
            let spellings = visible name

            let hidden =
                if List.contains name spellings then
                    []
                else
                    let home = if origin.OriginModule = "" then moduleName else origin.OriginModule
                    [ Name.ofString(Naming.qualifiedBinding home (Name.text origin.OriginalName)) ]

            spellings @ hidden |> List.map (fun v -> DExtern(v, origin, t, constraints, r))
        // Under each name an edge keeps. A binding no edge keeps is bound only
        // under its qualified reference, which source cannot write, so no use
        // of it can warn.
        | DDeprecated(name, instead, r) -> visible name |> List.map (fun v -> DDeprecated(v, instead, r))
        | DImportExtern(specs, r) ->
            let kept =
                specs
                |> List.collect (fun s ->
                    if (Name.text s.Alias).StartsWith publishedAliasPrefix then
                        [ s ]
                    else
                        visible s.Alias |> List.map (fun v -> { s with Alias = v }))

            if kept.IsEmpty then [] else [ DImportExtern(kept, r) ]
        | other -> [ other ])

// ---------------------------------------------------------------------------
// Making a macro module's dependencies loadable
// ---------------------------------------------------------------------------

/// Every Bjolang assembly this process knows a path for, by assembly name.
/// Concurrent because compilations in contexts of their own
/// (`Compilation.inNew`) can read imports at the same time.
let private assemblyPaths =
    System.Collections.Concurrent.ConcurrentDictionary<string, string>()

/// Nyckeln är modulens assemblynamn, inte filnamnet: två `set.dll` i olika
/// kataloger är två poster.
let private noteAssemblyPath (path: string) =
    let name = Naming.assemblyName path

    assemblyPaths.TryAdd(name, path) |> ignore

/// The file a Bjolang assembly name was found at, if this process has read one
/// by that name. What a load context outside this module resolves a reference
/// between two modules with.
let assemblyPathOf (name: string) : string option =
    match assemblyPaths.TryGetValue name with
    | true, path -> Some path
    | _ -> None

/// The assembly a `.dll`'s metadata and macros are read from, by path, with the
/// timestamp of the file it was loaded from. Read and written under its own
/// lock: compilations in contexts of their own (`Compilation.inNew`) can load
/// imports at the same time, and each file must be loaded once, so that every
/// compilation sees one assembly for it.
let private metadataAssemblies =
    System.Collections.Generic.Dictionary<string, int64 * System.Reflection.Assembly>()

/// Loads a `.dll` to read what it publishes, as the file is now.
///
/// `Assembly.LoadFile` answers every later call for the same path with the
/// assembly it loaded first, so a module rebuilt while the process runs — the
/// REPL rebuilds an imported module whose source was edited — would go on
/// being read as it was. A file whose timestamp has moved is therefore loaded
/// again from its bytes, into a context of its own, and that version is what
/// its exports, macros and inline bodies are read from. The first version of a
/// file still goes through `LoadFile`, which keeps its location for stack
/// traces out of a macro.
/// The loaded assembly of each module, by module key: where a grammar's check
/// is run from when a literal is compiled.
let private assembliesByModule = DotNetInterop.moduleAssemblies

/// Runs a grammar's check, a function of a compiled module, on an atom. See
/// `InferExpr.runGrammarCheck`.
let private runGrammarCheck (moduleKey: string) (name: string) (atom: obj) : Result<unit, string> =
    match assembliesByModule.TryGetValue moduleKey with
    | false, _ ->
        Error $"the module %s{moduleKey} that declares the check %s{name} is not loaded, so the check can not run"
    | true, asm ->
        let className = $"%s{Naming.namespaceOfKey moduleKey}.%s{Naming.moduleClassName moduleKey}"

        match asm.GetType className with
        | null -> Error $"the module %s{moduleKey} has no class %s{className}"
        | clrType ->
            match clrType.GetMethod(Prelude.moduleClrMemberName name) with
            | null ->
                let names = clrType.GetMethods() |> Array.map (fun m -> m.Name) |> String.concat ", "
                Error $"the module %s{moduleKey} has no method for the check %s{name} (%s{Prelude.moduleClrMemberName name}): %s{names}"
            | m ->
                let result =
                    try
                        Ok(m.Invoke(null, [| atom |]))
                    with :? System.Reflection.TargetInvocationException as ex when not (isNull ex.InnerException) ->
                        Error $"the check %s{name} failed: %s{ex.InnerException.Message}"

                match result with
                | Error e -> Error e
                | Ok null -> Error $"the check %s{name} gave no value"
                | Ok value ->
                    let t = value.GetType()
                    let isOk = t.GetField("IsOk").GetValue(value) :?> bool

                    if isOk then
                        Ok()
                    else
                        Error(string (t.GetField("ErrValue").GetValue(value)))

let private loadForMetadata (absPath: string) : System.Reflection.Assembly =
    InferExpr.runGrammarCheck <- runGrammarCheck
    let ticks = File.GetLastWriteTimeUtc(absPath).Ticks

    let asm =
        lock metadataAssemblies (fun () ->
            match metadataAssemblies.TryGetValue absPath with
            | true, (seen, asm) when seen = ticks -> asm
            | known, _ ->
                let asm =
                    if known then
                        System.Reflection.Assembly.Load(File.ReadAllBytes absPath)
                    else
                        System.Reflection.Assembly.LoadFile absPath

                metadataAssemblies[absPath] <- (ticks, asm)
                asm)

    assembliesByModule[Naming.moduleKeyOfPath absPath] <- asm
    asm

/// A compiled module's assembly and the Bjolang metadata it carries.
let private metadataOf (absPath: string) : System.Reflection.Assembly * ModuleMetadata.Metadata<ModuleMetadata.Code> =
    let asm = Timing.phase "import: load assembly" (fun () -> loadForMetadata absPath)
    let attr = asm.GetCustomAttributes(typeof<System.Reflection.AssemblyMetadataAttribute>, false)

    let metadataValue (key: string) : string option =
        attr
        |> Array.choose (fun a ->
            let meta = a :?> System.Reflection.AssemblyMetadataAttribute
            if meta.Key = key then Some meta.Value else None)
        |> Array.tryHead

    // An assembly with no Bjolang metadata at all exports nothing and is a
    // perfectly good thing to link — a hand-written C# library is exactly that.
    // One carrying the attributes an older compiler wrote is a different
    // thing, and saying so beats reporting every name it was meant to export
    // as unbound. So is a Bjolang module whose interface file is missing or of
    // another build.
    let meta =
        match metadataValue Bjolang.Runtime.BjoInterfaceFile.MarkerKey with
        | Some _ ->
            Timing.phase "import: read metadata" (fun () ->
                let interfacePath = Bjolang.Runtime.BjoInterfaceFile.PathFor absPath

                let status, section, _ =
                    Bjolang.Runtime.BjoInterfaceFile.Read(absPath, asm.ManifestModule.ModuleVersionId, false)

                match status with
                | Bjolang.Runtime.BjoInterfaceFile.Status.Ok ->
                    if section.Count = 0 then ModuleMetadata.empty else ModuleMetadata.deserialize absPath section
                | Bjolang.Runtime.BjoInterfaceFile.Status.Missing ->
                    failwithf $"'%s{absPath}' has no interface file '%s{interfacePath}' beside it. Rebuild it."
                | Bjolang.Runtime.BjoInterfaceFile.Status.OtherBuild ->
                    failwithf $"The interface file '%s{interfacePath}' is of another build of '%s{absPath}'. Rebuild it."
                | _ ->
                    failwithf $"'%s{interfacePath}' is not an interface file this compiler reads. Rebuild '%s{absPath}' with this compiler version.")
        | None ->
            let legacyKeys =
                [ "BjolangMetadata"; "BjolangExports"; "BjolangDeps"; "BjolangInlineImpls"; "BjolangMacros" ]

            if legacyKeys |> List.exists (metadataValue >> Option.isSome) then
                failwithf
                    $"'%s{absPath}' was built by an earlier version of the Bjolang compiler, whose metadata format this one does not read. Rebuild it with this compiler version."

            ModuleMetadata.empty

    asm, meta

let mutable private resolverInstalled = false

/// Lets a transformer call into the modules its own module was compiled against.
///
/// `Assembly.LoadFile` resolves the file it is handed and nothing else. A
/// transformer's own code is therefore reachable, and so is anything in the
/// runtime assemblies — `Program.main` loads those by name before any of this
/// runs — but the first call into another Bjolang module used to fail: the CLR
/// asks the default load context for `prelude`, which probes beside the
/// *compiler* and does not find it. One `(string-append a b)` in a transformer
/// was enough to produce "Could not load file or assembly 'prelude'" at the
/// macro's call site, which named neither the cause nor the macro.
///
/// A compiled program installs the same resolver for the same reason
/// (`Program.fs`): a Bjolang assembly does not sit next to whatever is running
/// it.
///
/// Uppslaget sker på assemblynamn, som är det enda CLR frågar med. En modul
/// bär sin katalog i sitt namn, så två `set.dll` svarar var för sig. Namn som
/// inte är en moduls — körtidens assemblies — söks i `Paths.runtimeDir`.
let private installAssemblyResolver () =
    if not resolverInstalled then
        resolverInstalled <- true

        System.AppDomain.CurrentDomain.add_AssemblyResolve (
            System.ResolveEventHandler(fun _ args ->
                let simple = System.Reflection.AssemblyName(args.Name).Name

                let path =
                    match assemblyPaths.TryGetValue simple with
                    | true, p -> Some p
                    | _ ->
                        let probe = Path.Combine(Paths.runtimeDir, simple + ".dll")
                        if File.Exists probe then Some probe else None

                match path with
                | Some p -> System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath p
                | None -> null)
        )

/// What each loaded assembly's metadata says its module's macros see as trait
/// methods. Read from the metadata alone, so it holds across compilations.
/// Concurrent, as `dllCache` is.
let private macroTraitMethods =
    System.Collections.Concurrent.ConcurrentDictionary<System.Reflection.Assembly, Set<Name>>()

/// The exports and trait methods of a module whose macro another module
/// exports again, by its assembly. Concurrent, as `dllCache` is.
let private reExportSources =
    System.Collections.Concurrent.ConcurrentDictionary<System.Reflection.Assembly, Map<Name, string> * Set<Name>>()

/// The assembly that defines a re-exported macro, with what its templates
/// resolve against: the module's exports, as `macroBindingsOf` reads them off
/// declarations, and the trait methods its metadata lists.
///
/// - The assembly is found by module key, which is its assembly name. The
///   module that exported the macro links it, so its path is known.
/// - Raises when no path is known for it.
let private reExportSource (moduleKey: string) (publisher: string) =
    match assemblyPathOf moduleKey with
    | None ->
        failwithf
            $"%s{publisher} exports a macro of the module %s{moduleKey}, but this build has no assembly for it. Rebuild %s{publisher}."
    | Some path ->
        let asm = loadForMetadata path

        match reExportSources.TryGetValue asm with
        | true, (exports, traitMethods) -> asm, exports, traitMethods
        | _ ->
            let _, meta = metadataOf path

            let exports =
                meta.Defs
                |> List.map (fun d ->
                    match d.Origin with
                    | Some(originModule, originalName) -> Name.ofString originalName, originModule
                    | None -> Name.ofString d.Name, "")
                |> Map.ofList

            let traitMethods = meta.MacroTraitMethods |> List.map Name.ofString |> Set.ofList
            reExportSources[asm] <- (exports, traitMethods)
            asm, exports, traitMethods

/// Finds the transformers an imported assembly publishes, as the bindings one
/// import edge registers with the expander: each with the table it goes into,
/// in registration order.
///
/// This is the Template Haskell step: the assembly is already loaded (its
/// metadata was just read off it), and a transformer is an ordinary
/// `public static` method on the module class, so all that is left is to find
/// it. `Exports` comes from the same assembly's declarations, because a
/// template may only name an exported binding of its own module — anything else
/// has nowhere for rule two to resolve to. `TraitMethods` comes from the same
/// place, for the names rule three resolves to the trait rather than merely
/// stripping.
///
/// `renaming` is the importing edge's: a macro is bound under the name
/// *this* import makes it visible as, and one the edge filtered out is not
/// bound at all. Everything else stays the original's — the transformer to
/// invoke, and the module its templates resolve against.
///
/// A macro the assembly exports again names another module (`MacroEntry`).
/// Its transformer, exports and trait methods are read from that module's
/// assembly (`reExportSource`).
///
/// Raises when the class or the method of a transformer is not in its assembly.
let private macroBindingsOf
    (asm: System.Reflection.Assembly)
    (entries: ModuleMetadata.MacroEntry list)
    (patternEntries: ModuleMetadata.MacroEntry list)
    (hashEntries: ModuleMetadata.MacroEntry list)
    (clauseEntries: ModuleMetadata.MacroEntry list)
    (accEntries: ModuleMetadata.MacroEntry list)
    (decls: Decl list)
    (renaming: Map<Name, Name>)
    (hashRenaming: Map<Name, Name>)
    : ((Macro.MacroBinding -> unit) * Macro.MacroBinding) list =

    if not (entries.IsEmpty && patternEntries.IsEmpty && hashEntries.IsEmpty && clauseEntries.IsEmpty && accEntries.IsEmpty) then
        // The name, and the module whose class actually holds it. `""` is this
        // one — the spelling a `.dll`'s metadata uses for a name its own module
        // defined, and the only thing a `DDefun` here can mean.
        //
        // A `DExtern` carries the origin because a module publishes names it
        // did not define. Rule 2 qualifies a template's free name to a module
        // class, and for a re-export that class is the *origin's*: a facade
        // generates no member, so qualifying to the facade names nothing.
        let exports =
            decls
            |> List.choose (function
                | DExtern(_, origin, _, _, _) -> Some(origin.OriginalName, origin.OriginModule)
                | DDefun(n, _, _, _, _) -> Some(n, "")
                | DDef(n, _, _) -> Some(n, "")
                | DDefMutable(n, _, _) -> Some(n, "")
                | _ -> None)
            |> Map.ofList

        // The names rule three *resolves* rather than merely strips: the
        // methods of the traits this module declares, and of the ones it
        // imports, which its metadata lists since its own dependencies are not
        // in this graph.
        let traitMethods =
            decls
            |> List.collect (function
                | DTrait(_, _, _, _, signatures, _, _, _, _) -> signatures |> List.map (fun (n, _, _) -> n)
                | _ -> [])
            |> Set.ofList
            |> Set.union (
                match macroTraitMethods.TryGetValue asm with
                | true, seen -> seen
                | _ -> Set.empty
            )

        // `transformer` is the `defun` the transformer was compiled as: the
        // macro's own name, or `#name` for a hash macro.
        let bindingOf
            (what: string)
            (entry: ModuleMetadata.MacroEntry)
            (transformer: string)
            (visibleName: Name)
            : Macro.MacroBinding =
            // The assembly name is the module key.
            let asm, exports, traitMethods =
                if entry.ModuleName = asm.GetName().Name then
                    asm, exports, traitMethods
                else
                    reExportSource entry.ModuleName (asm.GetName().Name)

            // Modulnyckeln bär sin namnrymd, så klassen går att stava ur
            // den ensam.
            let className =
                $"%s{Naming.namespaceOfKey entry.ModuleName}.%s{Naming.moduleClassName entry.ModuleName}"

            let clrType = asm.GetType className

            if isNull clrType then
                failwithf
                    $"'%s{entry.Name}' is declared a %s{what} by %s{asm.GetName().Name}, but the class '%s{className}' holding it is not in that assembly."

            let method = clrType.GetMethod(Prelude.moduleClrMemberName transformer)

            if isNull method then
                failwithf
                    $"'%s{entry.Name}' is declared a %s{what} by %s{asm.GetName().Name}, but '%s{className}' has no method '%s{Prelude.moduleClrMemberName transformer}'."

            { Name = visibleName
              ModuleName = entry.ModuleName
              Transformer = Name.ofString entry.Transformer
              Exports = exports
              TraitMethods = traitMethods
              Method = method }

        [ for entry in entries do
              match Map.tryFind (Name.ofString entry.Name) renaming with
              | None -> ()
              | Some visibleName -> Macro.register, bindingOf "macro" entry entry.Transformer visibleName

          for entry in patternEntries do
              match Map.tryFind (Name.ofString entry.Name) renaming with
              | None -> ()
              | Some visibleName -> Macro.registerPattern, bindingOf "pattern macro" entry entry.Transformer visibleName

          for entry in clauseEntries do
              match Map.tryFind (Name.ofString entry.Name) renaming with
              | None -> ()
              | Some visibleName -> Macro.registerClause, bindingOf "clause macro" entry entry.Transformer visibleName

          for entry in accEntries do
              match Map.tryFind (Name.ofString entry.Name) renaming with
              | None -> ()
              | Some visibleName -> Macro.registerAcc, bindingOf "collector macro" entry entry.Transformer visibleName

          for entry in hashEntries do
              match Map.tryFind (Name.ofString entry.Name) hashRenaming with
              | None -> ()
              | Some visibleName ->
                  Macro.registerHash, bindingOf "hash macro" entry ("#" + entry.Transformer) visibleName ]
    else
        []

/// One module of the graph, parsed once and cached by path.
///
/// Deliberately modifier-independent. Modifiers belong to the *edge* that
/// reaches a module, and the same module may be reached by several edges with
/// different ones — so what is cached here is what the module says about
/// itself, and each edge derives its own view from it.
type LoadedModule = {
    FilePath: string
    ModuleName: string
    Dependencies: string list
    ParsedDecls: Decl list
    /// Declarations this module brought with it but did not make: the types it
    /// re-exported, each already wrapped in a `DModule` naming whoever
    /// declared it.
    ///
    /// Kept apart from `ParsedDecls` rather than picked back out of them,
    /// because these are placed *beside* this module and before it — a nested
    /// module would have `registerTypeDefs` key its types to this one, which
    /// is the second copy the whole thing exists to avoid.
    Carried: Decl list
    /// The macros the assembly publishes, and the assembly holding them.
    /// Registration is per edge, so it does not happen where this is built.
    Macros: ModuleMetadata.MacroEntry list
    PatternMacros: ModuleMetadata.MacroEntry list
    HashMacros: ModuleMetadata.MacroEntry list
    ClauseMacros: ModuleMetadata.MacroEntry list
    AccMacros: ModuleMetadata.MacroEntry list
    Assembly: System.Reflection.Assembly option
}

/// Whether what reading one `.dll` produced is kept for the next compilation
/// in this process.
///
/// - On for a REPL and for `--batch`, off for a single build.
/// - A REPL entry imports the prelude, and reading the prelude's metadata again
///   was about a third of what an entry cost. A batch file pays the same.
/// - Reading a `.dll` must give the same result in each compilation, or a
///   module's output would depend on what the process compiled before it:
///   - The read reserves the names in the metadata (`Gensym.reserve`). A cache
///     entry keeps them, and each compilation that takes the entry reserves
///     them again.
///   - A read that makes a fresh name is not kept, because the name depends on
///     the counter of the compilation that read it. No read makes one today.
let cacheLoadedModules = Compilation.Per((fun () -> false), true)

/// Whether a cache entry's lazily parsed bodies are shared between
/// compilations. On for a REPL only.
///
/// - The inline templates and constrained bodies of a `.dll` are parsed when
///   first spliced, and the parse makes fresh names. A body forced by one
///   compilation and shared with the next makes no names in the next, so its
///   counter and its output would differ from a compilation of it alone.
/// - Off, a cache hit makes these declarations again, not yet parsed, and
///   module views are not reused, as they hold renamed copies of them.
/// - A REPL entry does not have to match anything, and sharing lets the passes
///   after the parse keep their output per declaration object.
let reuseParsedBodies = Compilation.Per((fun () -> false), true)

/// What a `.dll`'s metadata says about its bindings and traits that is not a
/// declaration, collected for the whole compilation rather than checked.
type private DllFacts =
    { /// Exports whose call parks a thread, each with where it was defined.
      Blocking: (string * (string * string)) list
      /// Exports whose call waits for another thread, each with where it was
      /// defined. A subset of `Blocking`.
      Waiting: (string * (string * string)) list
      /// The type parameters each exported generic function uses at run
      /// time, by the function's origin.
      RunTimeTypeParams: ((string * string) * (int * string) list) list
      /// The parameters each exported function runs on another thread, by
      /// the function's origin.
      Elsewhere: ((string * string) * int list) list
      /// Exports that can raise a condition, each with where it was defined
      /// and the types.
      Raising: (string * (string * string) * string list) list
      /// Exports written with `defbjouble`, each with where it was defined.
      Doubles: (string * (string * string)) list
      /// The bodies of exported constrained generics.
      Bodies: (string * TypedAST.InlineTemplate) list
      /// This module's key, a trait it re-exported, and the module that
      /// declared the trait.
      TraitOrigins: (string * string * string) list }

/// Keyed on the timestamp as well as the path, so that rebuilding a dependency
/// and importing it again in the same process gets the new one.
type private CachedDll =
    { Decls: Decl list
      /// Replayed into each compilation that reads the cached entry, like
      /// `Linked`: the sets they go into belong to one compilation.
      Facts: DllFacts
      Carried: Decl list
      Macros: ModuleMetadata.MacroEntry list
      PatternMacros: ModuleMetadata.MacroEntry list
      HashMacros: ModuleMetadata.MacroEntry list
      ClauseMacros: ModuleMetadata.MacroEntry list
      AccMacros: ModuleMetadata.MacroEntry list
      Assembly: System.Reflection.Assembly
      /// The transitive dependencies its metadata named, as entries: a module
      /// name or a path. Resolved again by each compilation that takes the
      /// entry (`resolveLinked`): in a server, a dependency can be removed or
      /// fall behind between two compilations, and resolving is what reports
      /// the one and builds the other.
      LinkedEntries: string list
      /// The shared frameworks its metadata declared. Replayed with the links
      /// and for the same reason: both are per compilation, and the parse the
      /// cache holds is not.
      Frameworks: string list
      /// The names reading it reserved, reserved again by each compilation that
      /// takes the entry. See `Gensym.startRecording`.
      Reserved: Name list
      /// `Decls` without the inline templates, which are its last
      /// declarations. Also what an edge view of the module is matched on.
      Eager: Decl list
      /// Makes the inline templates and the constrained bodies again, not yet
      /// parsed. See `reuseParsedBodies`.
      Rebuild: unit -> Decl list * (string * TypedAST.InlineTemplate) list }

/// Concurrent because compilations in contexts of their own
/// (`Compilation.inNew`) can read imports at the same time. Two that miss at
/// once both read the `.dll`, and the last one's entry is kept.
let private dllCache =
    System.Collections.Concurrent.ConcurrentDictionary<string * int64, CachedDll>()

/// What one import edge makes of a loaded `.dll`: everything `loadModuleGraph`
/// derives from the module and the import's spec, before it parses the
/// importer. See `edgeViews`.
type private EdgeView =
    { /// The declarations and macro entries the view was made from, compared
      /// by reference on each read.
      Decls: Decl list
      Macros: ModuleMetadata.MacroEntry list
      Surface: ImportSurface
      Renaming: Map<Name, Name>
      /// Empty for an import of the prelude, which the ambiguity check skips.
      Offers: (Diagnostics.NameSpace * string * string * string * bool) list
      ReExportable: Name list
      PlainNames: Name list
      TypeRenaming: (Name * Name * AliasKind) list
      KeptSpellings: Set<Name>
      /// Each binding with the macro table it goes into, in registration
      /// order.
      MacroBindings: ((Macro.MacroBinding -> unit) * Macro.MacroBinding) list }

/// The `EdgeView` of each import of a `.dll` from `dllCache`, by the `.dll`'s
/// path and the import's spec. Kept while `cacheLoadedModules` is on.
///
/// - Every REPL entry imports the prelude, and making the view of that edge
///   was about 2 ms of each entry.
/// - A view is used only while the module's declarations and macro entries
///   are the objects it was made from. A `.dll` read again makes new ones, and
///   its view is made again.
/// - A view is made only after everything in it succeeded: an edge that
///   raises is not kept, and raises again on the next import.
let private edgeViews =
    System.Collections.Concurrent.ConcurrentDictionary<string * ImportSpec, EdgeView>()

/// One import edge as `loadModuleGraph` records it: the renaming, the type
/// spellings, the keys whose bare names it keeps, and the import's position.
type private EdgeRecord =
    Map<Name, Name> * (Name * Name * AliasKind) list * Set<Name> * Lexer.Range

/// An imported module's declarations as its importers see them, with the
/// spellings its edges made visible, apart from the edges' positions. See
/// `moduleViews`.
type private ModuleView =
    { /// The module's declarations and the tables of each edge the view was
      /// made from, compared by reference.
      Decls: Decl list
      Edges: (Map<Name, Name> * (Name * Name * AliasKind) list * Set<Name>) list
      /// Each spelling with the index of the edge whose position it reports.
      Spellings: (Diagnostics.NameSpace * string * string * string * bool * int) list
      /// The type spellings, each with the index of its edge. They become
      /// `DImportAlias` declarations, which carry the position.
      TypeSpellings: (Name * Name * AliasKind * int) list
      /// The renamed declarations, after the `DImportAlias` declarations.
      Renamed: Decl list }

/// The `ModuleView` of each imported `.dll` from `dllCache`, by path. Kept
/// while `cacheLoadedModules` is on.
///
/// - Every REPL entry imports the prelude, whose renamed declarations were
///   about 0.7 ms of each entry.
/// - A view is used only while the declarations and the tables of every edge
///   are those it was made from. The tables are the same objects when each
///   edge comes from `edgeViews`. The positions differ from entry to entry,
///   since each names the entry's file, and are not part of the view.
let private moduleViews =
    System.Collections.Concurrent.ConcurrentDictionary<string, ModuleView>()

/// What `loadModuleGraph` takes from a linked `.dll`. See `linkedCache`.
type private Linked =
    { Traits: Decl option
      Impls: Decl option
      DepCount: int }

/// The trait and impl declarations of a `.dll` that a compilation links and
/// does not import, as `loadModuleGraph` wraps them: the trait group, then the
/// impl group. With them, how many modules it was built against, which the
/// linked traits are ordered by. Keyed and switched like `dllCache`, by
/// `cacheLoadedModules`, and for the same reason: the parse can invent names.
/// - Every REPL entry links the prelude's dependencies. Reading their metadata
///   again to order them was about 1.6 ms of each entry.
/// - Concurrent, as `dllCache` is.
let private linkedCache =
    System.Collections.Concurrent.ConcurrentDictionary<string * int64, Linked * Name list>()

// ---------------------------------------------------------------------------
// Building an imported source module
// ---------------------------------------------------------------------------

/// Compiles a `.bjo` to a `.dll` and returns its path.
///
/// A hook because `Pipeline.fs` is compiled before `Codegen.fs` and
/// `Program.fs`, and the backend is where this lives. Set once, by
/// `Program.main`.
let mutable compileLibrary: string -> string =
    fun path -> failwithf $"No backend is installed to compile '%s{path}'."

/// Builds what a file imports in `--worker` processes, several at a time, and
/// returns whether it ran a build. See `BuildGraph.buildImports`.
/// - A hook because `BuildGraph.fs` is compiled after this file. Set once, by
///   `Program.main`, and not in a worker.
/// - The default builds nothing, and each stale import is then built by
///   `compileLibrary`, one at a time.
let mutable buildImportsInParallel: string -> bool = fun _ -> false

/// The last-write times that the staleness checks of the import resolution in
/// flight have read, by path. `None` for a file that does not exist.
///
/// - Used only inside `withStamps`, which `loadModuleGraph` puts around each
///   import it resolves. Outside it, `stampOf` reads the disk each time.
/// - Emptied when the outermost `withStamps` starts and ends, and after every
///   dependency build, because a build writes files whose times are cached.
/// - Saves the `stat` calls that the checks of one compilation repeat: each
///   module's check reads the compiler and runtime assemblies, and the `.dll`
///   of every module its build linked.
let private stamps = Compilation.PerDictionary<string, DateTime option>()

/// How many `withStamps` calls are in flight in this compilation.
let private stampDepth = Compilation.Per<int>(fun () -> 0)

/// Runs `f` with `stamps` in use. See `stamps`.
let private withStamps (f: unit -> 'T) : 'T =
    if stampDepth.Value = 0 then stamps.Clear()
    stampDepth.Value <- stampDepth.Value + 1

    try
        f ()
    finally
        stampDepth.Value <- stampDepth.Value - 1
        if stampDepth.Value = 0 then stamps.Clear()

/// The last-write time of `path`, or `None` if it does not exist. Cached in
/// `stamps` inside `withStamps`.
let private stampOf (path: string) : DateTime option =
    let read () =
        if File.Exists path then Some(File.GetLastWriteTimeUtc path) else None

    if stampDepth.Value = 0 then
        read ()
    else
        match stamps.TryGetValue path with
        | true, stamp -> stamp
        | _ ->
            let stamp = read ()
            stamps[path] <- stamp
            stamp

/// How many `compileLibrary` calls are running in this process, one inside
/// another. Not reset by `Session`, so a nested compilation sees the count of
/// the one that started it.
let private dependencyBuilds = Compilation.Per<int>(fun () -> 0)

/// The file of the compilation that no dependency build started, while its
/// imports have not been handed to `buildImportsInParallel`. See
/// `buildImportsFirst`.
let private parallelRoot = Compilation.Per<string option>(fun () -> None)

/// Hands the imports of the outermost compilation to `buildImportsInParallel`,
/// once per compilation, and returns whether it ran a build.
/// - Called when a stale import is found and no dependency build is running.
///   After a compiler is rebuilt, every module is stale, and `compileLibrary`
///   would build them one after another.
/// - Only before any dependency build has started, so that no worker writes a
///   `.dll` that this process is building or has loaded.
let private buildImportsFirst () : bool =
    match parallelRoot.Value with
    | Some root when dependencyBuilds.Value = 0 ->
        parallelRoot.Value <- None

        try
            buildImportsInParallel root
        finally
            stamps.Clear()
    | _ -> false

/// `compileLibrary`, counted in `dependencyBuilds`.
let private buildDependency (bjoPath: string) : string =
    parallelRoot.Value <- None
    dependencyBuilds.Value <- dependencyBuilds.Value + 1

    try
        compileLibrary bjoPath
    finally
        dependencyBuilds.Value <- dependencyBuilds.Value - 1
        stamps.Clear()

/// The modules the staleness walk in flight has already decided about.
///
/// Emptied by the walk that started it rather than kept, so that nothing is
/// remembered between two builds in one process: what a `.dll`'s timestamp says
/// is only true until something rebuilds it, and a REPL rebuilds things.
let private walking = Compilation.PerSet<string>()

/// The modules that `ensureLibrary` found current, or built, since the module
/// graph of this compilation started loading.
///
/// - A module found current stays current for the rest of the compilation.
///   Everything it imports was current when it was found, and a compilation
///   builds only a module that is out of date. So nothing that it reaches is
///   rebuilt after it.
/// - Without this, each import of a file started a walk of its own, and a
///   module two imports share was checked again for each, with a `stat` of
///   each file in its closure. An import of 18 modules of one project spent
///   about 15 ms on it in each compile of a server.
/// - Emptied by `loadModuleGraph`, which every compilation runs first. A batch
///   compiles each input whether or not it is current, so what one input found
///   current does not hold for the next. A dependency build empties it too;
///   that costs only walks, and what it then finds current is current for the
///   compilation that started it as well.
let private currentThisCompile = Compilation.PerSet<string>()

/// Whether a standard-library module that a staleness walk found current stays
/// current for the rest of this process. Off for a build, on for a REPL and
/// for a batch that does not compile a standard-library source itself.
///
/// - A REPL entry resolves `(std prelude)`, and the walk then visits the
///   prelude and every module it imports. That was about 5 ms of each entry.
/// - A session loads the standard library into the default load context,
///   where nothing can be unloaded. A standard-library module rebuilt during a
///   session is therefore not loaded again, whether or not this is on.
/// - Modules outside the standard library are walked as before, because the
///   REPL reloads the session when one of them is rebuilt.
/// - A batch traversed the prelude for each file, which was about a third of
///   loading its imports. A standard-library module found current stays
///   current for the batch unless something rebuilds one it imports, and
///   only a batch file that is a standard-library source can: a batch
///   compiles each of its files, current or not, except with `--if-stale`.
let memoStandardLibrary = Compilation.Per((fun () -> false), true)

/// The standard-library sources found current, while `memoStandardLibrary` is
/// on. Per process and concurrent, as `dllCache` is.
let private currentStandardLibrary =
    System.Collections.Concurrent.ConcurrentDictionary<string, unit>()

/// Forgets which standard-library sources were found current. A server calls
/// this before each compile: a source can change between two compiles, and
/// the memo holds only while nothing rebuilds it.
let forgetCurrentStandardLibrary () = currentStandardLibrary.Clear()

/// `(std prelude)`, which every program gets whether it asks or not.
let private preludePath = ModulePath [ "std"; "prelude" ]

/// `(std prelude core)`, the part of the prelude that the modules below
/// `(std prelude)` import in its place.
let private preludeCorePath = ModulePath [ "std"; "prelude"; "core" ]

/// Whether an import path is the prelude or its core. An import of either
/// gives the module the prelude's traits, so either counts as the prelude.
let private isPreludePath (path: ImportPath) =
    path = preludePath || path = preludeCorePath

/// Is this file part of the standard library itself?
///
/// The implicit import is suppressed for the whole of `lib`, not just for
/// `prelude.bjo`. `prelude` imports `maths`, so giving `maths` an implicit
/// `prelude` would be a cycle; and the rest of the library says what it depends
/// on explicitly, which is what building it in dependency order relies on.
/// Asked of the package the file belongs to rather than of its path, so that
/// "the standard library is a `lib` with a `std` in it" is written in `Paths`
/// and nowhere else.
let isStandardLibrary (absPath: string) =
    match Paths.identityOf absPath with
    | Some identity -> identity.Root.IsStandardLibrary
    | None -> false

/// The imports a file declares, read off its S-expressions.
///
/// Read before the file is parsed, and that is the point. A module's
/// dependencies used to be collected from the `DImport`s in its *parsed*
/// declarations, which is too late for macros: parsing a form whose head is a
/// macro needs that macro's module already compiled and loaded. Reading
/// S-expressions needs no macros, so the edges can be found first.
///
/// `DeclParser.parseDecl` is called rather than the shape being re-matched here, so
/// that one place decides what an import path means. An import form contains no
/// expressions and so cannot itself contain a macro call.
///
/// Each spec comes with the range of the form it was written in, which is what
/// a modifier's errors point at.
let importsOf (forms: SExpr list) : (ImportSpec * Lexer.Range) list =
    forms
    |> List.collect (fun form ->
        match form with
        | SList(SAtom { Token = Lexer.Symbol (Name.Is "import") } :: _, _) ->
            match DeclParser.parseDecl form with
            | DImport(specs, r) -> specs |> List.map (fun s -> s, r)
            | _ -> []
        | _ -> [])

/// Adds the implicit `(import (std prelude))`.
///
/// The prelude is *linked*, not imported: `string-append`, `int->string`,
/// `print` and the `Written`, `Displayed`, `Iterable`, `Collector` and `Num` traits are the
/// language as far as a program is concerned, and which side of the
/// compiler/library line they happen to fall on is an implementation detail
/// that should not show up in every file's header.
///
/// Prepended rather than appended so that an explicit import of a user module
/// still shadows a prelude name — later bindings win, and the prelude is the
/// earliest thing there is. A file that already imports the prelude by hand is
/// left alone, so the import graph has one edge rather than two.
///
/// Done to the *forms* rather than to the declarations, because the import
/// graph is now built before parsing and the prelude is one of its edges.
///
/// The comparison is on the path alone, so that
/// `(import (except (std prelude) print))` counts as importing it. Otherwise
/// the implicit edge would be added alongside the explicit one and reinstate
/// exactly the name the modifier was written to remove.
let private withImplicitPrelude (absPath: string) (forms: SExpr list) : SExpr list =
    if
        importsOf forms |> List.exists (fun (s, _) -> s.Path = preludePath)
        || isStandardLibrary absPath
    then
        forms
    else
        let r =
            { Start = { Line = 1; Column = 1 }
              End = { Line = 1; Column = 1 }
              File = absPath
              Module = Naming.moduleKeyOfPath absPath }

        let sym name = SAtom { Token = Lexer.Symbol name; Range = r }
        SList([ sym (Name.ofString "import"); SList([ sym (Name.ofString "std"); sym (Name.ofString "prelude") ], r) ], r) :: forms

/// Det föråldringskollen behöver veta om en `.bjo`, utan att tolka den.
type private SourceFacts =
    { /// Filen själv och allt den drar in med `include`, transitivt.
      Sources: Set<string>
      /// Importerna, med den underförstådda preluden inräknad.
      Imports: (ImportSpec * Lexer.Range) list
      /// The import forms as written, the implicit prelude's not among them:
      /// what `Imports` is read from, and what a build record keeps so that
      /// the facts can be had without reading the source again.
      ImportForms: SExpr list }

/// Vad varje `.bjo` sade om sig själv, och vid vilken tidsstämpel.
///
/// Kollen läser och lexar hela källfilen bara för att få fram två saker som
/// båda är rena funktioner av filens innehåll. Det gjordes om från grunden för
/// varje modul som nådde filen, i varje bygge: i en batch över testsviten lexas
/// `prelude.bjo` omkring tvåhundra gånger och svarar likadant varje gång. Mätt
/// var det en tredjedel av batchens tid.
///
/// Tidsstämpeln sitter i nyckeln, som i `dllCache`, så att en fil som skrivs om
/// mitt i en process läses om. Jämförelserna av tidsstämplar cachas *inte* —
/// det är bara läsningen som sparas, och en `.dll` som byggs om under tiden
/// märks som förut.
///
/// En inkluderad fil som ändras kan inte ge fel svar, trots att stängningen
/// beräknades tidigare. Det enda sättet att sakna en fil i stängningen är att
/// filen som inkluderar den har ändrats — och den filen ligger själv i
/// stängningen och stäms av mot `.dll`:ens tidsstämpel, så modulen döms som
/// föråldrad och byggs om, varvid stängningen räknas om.
/// Keyed by path and timestamp, and that stays right once packages exist: the
/// roots are installed before the first file is read and never change again, so
/// what a path resolved to and what it was called cannot go stale under a cache
/// entry. The same holds for `dllCache` above.
/// Concurrent, as `dllCache` is.
let private sourceFacts =
    System.Collections.Concurrent.ConcurrentDictionary<string * int64, SourceFacts>()

let private factsOf (bjoPath: string) : SourceFacts =
    let key = bjoPath, File.GetLastWriteTimeUtc(bjoPath).Ticks
    // Text a host holds changes without the file's timestamp, so it is read
    // again each time rather than cached under one.
    let held = Paths.sourceOverrides.Value.ContainsKey(Path.GetFullPath bjoPath)

    match sourceFacts.TryGetValue key with
    | true, hit when not held -> hit
    | _ ->
      Timing.phase "import: source facts" (fun () ->
        // Reading makes names (`&1__1` for a placeholder) and reserves the
        // names the text holds. Whether this read happens at all depends on
        // the cache above and on whether imports are built in parallel, so it
        // must not change the names the compilation makes: `Gensym`'s state is
        // put back. The facts hold no name the read made.
        let gensymState = Gensym.snapshot ()

        try
            let forms, _ = Lexer.tokenizeSource bjoPath (Paths.readSource bjoPath) |> read
            let expanded, sources = expandIncludes [ bjoPath ] bjoPath forms

            // The imports of the expanded forms, as `loadModuleGraph` reads them:
            // an import written in an included file is this module's dependency.
            let facts =
                { Sources = sources
                  Imports = importsOf (withImplicitPrelude bjoPath expanded)
                  ImportForms =
                    expanded
                    |> List.filter (function
                        | SList(SAtom { Token = Lexer.Symbol (Name.Is "import") } :: _, _) -> true
                        | _ -> false) }

            // Not under the file's timestamp when the text was the host's: the
            // file on disk says something else.
            if not held then sourceFacts[key] <- facts
            facts
        finally
            Gensym.restore gensymState)

/// An import form on one line, as source writes it, for a build record. `None`
/// for a form holding something other than names, keywords, strings and
/// lists, which no import does today; such a module's record keeps no facts,
/// and its source is read instead.
let rec private importText (s: SExpr) : string option =
    match s with
    | SAtom { Token = Lexer.Symbol n } -> Some(Name.text n)
    | SAtom { Token = Lexer.Keyword k } -> Some("#:" + Name.text k)
    | SAtom { Token = Lexer.StringLit v } ->
        Some("\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"")
    | SList(items, _) ->
        let parts = items |> List.map importText

        if parts |> List.forall Option.isSome then
            Some("(" + (parts |> List.choose id |> String.concat " ") + ")")
        else
            None
    | _ -> None

/// The lines of a build record that carry `bjoPath`'s facts: a `facts` line,
/// a `fact-source` for each file of its closure, and a `fact-import` for each
/// import form. With them the staleness check knows a current module's
/// imports without tokenizing its source, which for the prelude is most of
/// what an import of it costs. Empty when an import form cannot be written on
/// a line.
let factLines (bjoPath: string) : string list =
    let facts = factsOf bjoPath
    let imports = facts.ImportForms |> List.map importText

    if imports |> List.forall Option.isSome then
        [ yield "facts"
          for source in facts.Sources do
              yield "fact-source " + Path.GetFullPath source
          for text in imports |> List.choose id do
              yield "fact-import " + text ]
    else
        []

/// The import forms and imports parsed from the import texts of a build
/// record, keyed on the record's list of texts. `BuildRecord` returns the same
/// list while the record on disk is unchanged, so each record is parsed once.
/// The entry also holds the source path the texts were parsed for.
let private recordedImports =
    System.Runtime.CompilerServices.ConditionalWeakTable<string list, string * SExpr list * (ImportSpec * Lexer.Range) list>()

/// `bjoPath`'s facts as its build record kept them, when the record can be
/// trusted for them: it is the record of the `.dll` on disk, which is `built`,
/// and no file of the closure is newer than it or held by a host. A file of
/// the closure can only change by being written, and a written one is newer,
/// so the closure and its import forms are what they were when it was built.
///
/// The import forms are parsed once per record that `BuildRecord` has cached:
/// `recordedImports` keys them on the record's own list of import texts.
let private recordedFacts (bjoPath: string) (built: DateTime) (record: BuildRecord.Record option) : SourceFacts option =
    match record |> Option.bind (fun r -> r.Facts) with
    | Some(sources, importTexts) when
        not sources.IsEmpty
        && sources
           |> List.forall (fun s ->
               not (Paths.sourceOverrides.Value.ContainsKey s)
               && (match stampOf s with
                   | Some t -> t <= built
                   | None -> false))
        ->
        try
            let forms, imports =
                match recordedImports.TryGetValue importTexts with
                | true, (path, forms, imports) when path = bjoPath -> forms, imports
                | _ ->
                    let forms = importTexts |> List.collect (fun text -> Lexer.tokenize bjoPath text |> read |> fst)
                    let imports = importsOf (withImplicitPrelude bjoPath forms)
                    recordedImports.AddOrUpdate(importTexts, (bjoPath, forms, imports))
                    forms, imports

            Some
                { Sources = Set.ofList sources
                  Imports = imports
                  ImportForms = forms }
        with _ ->
            None
    | _ -> None

/// Every file `bjoPath` is made of: itself and what it pulls in with `include`,
/// transitively.
///
/// The same closure the staleness check below compares against, exposed so that
/// a finished build can write down what it was built from (`Build`'s build
/// record). A driver outside the compiler has no other way to know — an
/// `include` is a path in a form, and finding it means reading the file the way
/// the compiler does.
///
/// - Taken from the build record of `bjoPath`'s `.dll` when `recordedFacts`
///   trusts it, as the staleness check does. A build asks this for every
///   module it links, and the staleness check took their facts from their
///   records, so the cache above does not have them.
/// - Otherwise read from the source, through the cache.
let sourceClosure (bjoPath: string) : string list =
    let dllPath = Path.ChangeExtension(bjoPath, ".dll")

    let recorded =
        if File.Exists dllPath then
            recordedFacts bjoPath (File.GetLastWriteTimeUtc dllPath) (BuildRecord.ofArtefact dllPath)
        else
            None

    match recorded with
    | Some facts -> facts.Sources |> Set.toList
    | None -> (factsOf bjoPath).Sources |> Set.toList

/// Whether `bjoPath`'s `.dll` is current, given what each of its imports
/// resolves to.
///
/// This is the rule `ensureLibrary` uses, separated from the walk so that it
/// can also be checked without building anything. `ensureLibrary` passes a
/// resolver that builds each import first; a graph build passes one that only
/// looks at what is on disk. Both use this function so that the two cannot
/// disagree about what out of date means.
let private upToDateAgainst (resolve: ImportSpec -> Result<string, string>) (bjoPath: string) : bool =
    let dllPath = Path.ChangeExtension(bjoPath, ".dll")

    let compilerBuilt =
        let loc = Paths.compilerAssembly.Value
        if loc <> "" then defaultArg (stampOf loc) DateTime.MinValue else DateTime.MinValue

    /// The runtime assemblies, for the reason the compiler is an input: a
    /// library is compiled against their API, and one rebuilt on its own may
    /// no longer have a member the library calls.
    let runtimeBuilt =
        Paths.runtimeAssemblies |> List.choose stampOf |> List.fold max DateTime.MinValue

    /// What the packages of this build declare. An input like the compiler
    /// itself: a framework taken out of a manifest has to make the modules
    /// that named types from it stale, so that they fail with the naming
    /// error instead of quietly staying built.
    let declarationsWritten =
        match Frameworks.declarationFilePath () with
        | Some path when Frameworks.appliesTo bjoPath -> defaultArg (stampOf path) DateTime.MinValue
        | _ -> DateTime.MinValue

    // The restored NuGet packages, for the same reason.
    let packagesWritten =
        if NuGetRefs.appliesTo bjoPath then
            NuGetRefs.listFiles ()
            |> List.choose stampOf
            |> List.fold max DateTime.MinValue
        else
            DateTime.MinValue

    // Every library has an interface file. Without it, nothing can import it.
    match stampOf dllPath with
    | Some built when (stampOf (Bjolang.Runtime.BjoInterfaceFile.PathFor dllPath)).IsSome ->
        let record = BuildRecord.ofArtefact dllPath

        let facts =
            match recordedFacts bjoPath built record with
            | Some recorded -> recorded
            | None -> factsOf bjoPath

        /// A linked module that was rebuilt after this one is still no reason
        /// to rebuild this one if its interface is the one this build saw.
        let unchanged (dep: string) =
            match stampOf dep with
            | None -> false
            | Some depBuilt ->
                depBuilt <= built
                || (match record with
                    | Some r ->
                        match Map.tryFind (Path.GetFullPath dep) r.InterfaceOf with
                        | Some seen -> BuildRecord.interfaceOf dep = Some seen
                        | None -> false
                    | None -> false)

        // Everything the build linked, not only what it imports: with early
        // cutoff a module between the two can stay as it was while one below
        // it changes, and this module read that one's metadata too.
        let linkedModules =
            match record with
            | Some r ->
                let runtime = Paths.runtimeAssemblies |> List.map Path.GetFullPath |> Set.ofList
                r.Deps |> List.filter (runtime.Contains >> not)
            | None -> []

        // Built against the runtime's assemblies in another directory: the
        // precompiled ones in `bin/compiler` or MSBuild's, which
        // `BJOLANG_NO_R2R` chooses between. Both are older than the module,
        // so the timestamps above can not see the change. A directory counts
        // as the runtime's when it holds `BjolangRuntime.dll`, so that a
        // module of the same file name elsewhere is not mistaken for one.
        let runtimeMoved =
            match record with
            | Some r ->
                let names = Paths.runtimeAssemblies |> List.map Path.GetFileName |> Set.ofList
                let current = Paths.runtimeAssemblies |> List.map Path.GetFullPath |> Set.ofList

                r.Deps
                |> List.exists (fun dep ->
                    names.Contains(Path.GetFileName dep)
                    && not (current.Contains(Path.GetFullPath dep))
                    && File.Exists(Path.Combine(Path.GetDirectoryName dep, "BjolangRuntime.dll")))
            | None -> false

        // The `.dll` holds the module this path names now. A module's key
        // can change while its sources do not: the namespace of a file under
        // no package hashes its directory's identity (`moduleNamespace`).
        // An importer would then look for the module under the new key.
        let sameKey =
            try
                Reflection.AssemblyName.GetAssemblyName(dllPath).Name = Naming.assemblyName bjoPath
            with _ ->
                false

        compilerBuilt <= built
        && sameKey
        && not runtimeMoved
        && runtimeBuilt <= built
        && declarationsWritten <= built
        && packagesWritten <= built
        && not (NuGetRefs.changedSince bjoPath)
        // A declaration *removed* deletes the file rather than
        // touching it, so the comparison above cannot see it. This one
        // reads what the module was built under and compares the sets.
        && not (Frameworks.declarationsChanged bjoPath)
        && facts.Sources |> Set.forall (fun src -> stampOf src |> Option.forall (fun t -> t <= built))
        // The implicit prelude edge counts as much as a written one:
        // a module that never names the prelude is still compiled
        // against its metadata.
        && (facts.Imports
            |> List.forall (fun (spec, _) ->
                match resolve spec with
                // A dependency whose `.dll` does not exist yet makes this
                // module stale. This only happens with a resolver that does
                // not build: `ensureLibrary`'s builds the dependency first.
                | Ok dep -> unchanged dep
                // An import that resolves to nothing makes the module
                // stale rather than current, so the compile runs and
                // reports it against the form that wrote it. Answering
                // "up to date" here would leave a broken import
                // undetected for as long as the stale `.dll` survives.
                | Error _ -> false))
        && linkedModules |> List.forall unchanged
    | _ -> false

/// The `.dll` for an imported `.bjo`, built if there is not a current one.
///
/// `(import "x.bjo")` means a compiled unit, always. Merging the source into
/// the importing assembly is what it used to mean, and it never worked: only
/// the last module was emitted, so the generated C# referenced a class nothing
/// produced. Compiling it separately is also what makes `include` a distinct
/// thing rather than a slower spelling of the same one.
///
/// Staleness is by timestamp against the whole source closure, which is what
/// `expandIncludes` reports alongside the forms — the include walk is the only
/// thing that knows what that closure is, so it is asked rather than repeated.
///
/// The compiler counts as part of that closure. What a `.dll` carries for an
/// importer is this compiler's metadata format, so one built by a different
/// build of the compiler is out of date however new its source is — and the
/// symptom otherwise is not a rebuild but an unbound variable, because
/// unreadable metadata describes a module that exports nothing.
///
/// So do the module's *imports*, and for the same reason: what crosses an
/// import edge is metadata, read once, when the importer was compiled. A
/// dependency that has changed since is a `.dll` describing a module that no
/// longer exists, and the symptom is not an error — the old artefact keeps
/// being linked, and an edit two modules down simply does not happen.
///
/// Each import is *resolved* rather than merely stat-ed, which is what makes
/// this transitive: resolving builds the dependency if it is itself behind, so
/// by the time its timestamp is compared it is current, and a change anywhere
/// in the graph reaches everything above it one edge at a time.
///
/// Except where it changed nothing an importer can see. A linked module newer
/// than this one whose interface digest is the one this module's build record
/// says it was built against leaves this module current — early cutoff, so that
/// an edit to a body rebuilds one module rather than everything above it. With
/// no record to go by, a newer import is a stale module, as it always was.
///
/// Public because a batch wants exactly this question asked about files that
/// nobody imports. `--if-stale` builds a set of libraries by asking
/// about each one, and gets the ordering and skipping for free: one that
/// is already current is not recompiled, and one that is a dependency of
/// another in the set is built when reached rather than when it appears in the list.
let rec ensureLibrary (bjoPath: string) : string =
    let dllPath = Path.ChangeExtension(bjoPath, ".dll")

    // Reached from itself, or reached twice: the answer is the one this walk
    // has already arrived at. A diamond is walked once rather than once per
    // path through it, and a cycle terminates here rather than recurring —
    // an illegal one is `Build.checkNotCyclic`'s to report, and it says so in
    // terms of the import chain rather than as a stack overflow.
    match Paths.builtBy bjoPath with
    | Some owner -> builtElsewhere owner bjoPath
    | None ->
    if memoStandardLibrary.Value && currentStandardLibrary.ContainsKey bjoPath then
        dllPath
    elif currentThisCompile.Contains bjoPath then
        dllPath
    elif not (walking.Add bjoPath) then
        dllPath
    else

    let root = walking.Count = 1

    try
        // `resolveDependency` builds each import that is out of date before
        // its timestamp is compared, so a change anywhere below this module
        // reaches it.
        let built =
            if upToDateAgainst (resolveDependency bjoPath) bjoPath then
                dllPath
            // The imports of this module were checked before it, so asking
            // again only compares the `.dll`s on disk.
            elif buildImportsFirst () && upToDateAgainst (resolveDependency bjoPath) bjoPath then
                dllPath
            else
                buildDependency bjoPath

        if memoStandardLibrary.Value && isStandardLibrary bjoPath then
            currentStandardLibrary.TryAdd(bjoPath, ()) |> ignore

        currentThisCompile.Add bjoPath |> ignore
        built
    finally
        // Only the walk that started it forgets, so that everything one build
        // decided stays decided for the whole of it — including for the
        // compilation this is about to start, which resolves the same imports
        // again from `loadModuleGraph`.
        if root then walking.Clear()

/// The `.dll` of a module whose package another project builds.
/// - Linked as it is: its staleness is judged by that project's build, under
///   that project's roots, frameworks and packages.
/// - Raises when it has not been built.
and private builtElsewhere (owner: string) (bjoPath: string) : string =
    let dllPath = Path.ChangeExtension(bjoPath, ".dll")

    if File.Exists dllPath then
        dllPath
    else
        failwithf
            $"Import Error: %s{bjoPath} is built by the project at %s{owner}, and has no .dll. Build that project first."

/// The path an import resolves to, which is always an assembly, or why it
/// resolves to nothing.
///
/// Where a source file exists it is the truth, and the `.dll` beside it may be
/// behind it — so the `.bjo` is what this looks for first, and `ensureLibrary`
/// decides whether the built artefact is still current. A `.dll` with no source
/// is a prebuilt library and is taken as given.
///
/// A module path anchors to a package, never to the working directory: a module
/// import means the same file no matter where the compiler is invoked from, so
/// the compiled standard library is the one that gets linked instead of being
/// rebuilt from source per caller.
///
/// An import that resolves to nothing used to answer with the path as written,
/// which meant a mistyped module failed much later under a name nobody wrote —
/// as an unbound variable, or as a missing assembly at run time. The failure is
/// here, where the spelling that caused it is still in hand.
and private resolveDependency (basePath: string) (spec: ImportSpec) : Result<string, string> =
    resolveImport true basePath spec

/// `resolveDependency`, with a choice of whether an imported `.bjo` is built
/// first.
///
/// With `build = false` it answers the `.dll` beside the `.bjo` as it is on
/// disk, whether or not it exists or is current. A graph build plans with this.
/// Both cases share this function so that a graph build resolves imports to
/// exactly the files the compiler would.
and private resolveImport (build: bool) (basePath: string) (spec: ImportSpec) : Result<string, string> =
    /// The artefact a candidate source path names, if any of the three shapes
    /// is on disk.
    let artefactOf (raw: string) : string option =
        let bjoPath = if raw.EndsWith ".bjo" then raw else raw + ".bjo"
        let dllPath = Path.ChangeExtension(bjoPath, ".dll")

        if File.Exists bjoPath then Some(if build then ensureLibrary bjoPath else dllPath)
        elif File.Exists dllPath then Some dllPath
        // `(import "x.dll")` names an artefact outright: the two probes above
        // looked for `x.dll.bjo` and `x.dll.dll` and found neither, and the
        // file as written is the answer. This is the only spelling that reaches
        // a prebuilt assembly with no source beside it.
        elif File.Exists raw then Some raw
        else None

    match spec.Path with
    | RelativePath p ->
        let raw = Path.GetFullPath(Path.Combine(Path.GetDirectoryName basePath, p))

        match artefactOf raw with
        | Some artefact -> Ok artefact
        | None -> Error $"no such file: %s{p} (looked for %s{raw})."
    | ModulePath parts ->
        let shown = Paths.showPackageName parts

        match Paths.findModule parts with
        | Paths.NoPackage owner ->
            Error
                $"no module %s{shown}: no package named %s{Paths.showPackageName owner} is known to this build."
        | Paths.PackageItself root ->
            let example = Paths.showPackageName (parts @ [ "name" ])

            Error
                $"no module %s{shown}: %s{shown} is a package, not a module in one. Its modules are the files under %s{root.Directory}, imported as %s{example}."
        | Paths.ModuleFile(root, file) ->
            match artefactOf file with
            | Some artefact -> Ok artefact
            | None ->
                Error
                    $"no module %s{shown}: package %s{Paths.showPackageName root.Name} at %s{root.Directory} has no %s{Paths.moduleFileName root parts}."

// ---------------------------------------------------------------------------
// Asking about the graph without building it
// ---------------------------------------------------------------------------

/// The `.bjo` files `bjoPath` imports, as absolute paths, whether built or not.
///
/// These are the edges of a graph build, including the implicit prelude.
/// Imports that resolve to a prebuilt `.dll` are left out because there is
/// nothing to build. Imports that resolve to nothing are left out too; the
/// compiler reports them when the module itself is compiled.
let importedSources (bjoPath: string) : string list =
    (factsOf bjoPath).Imports
    |> List.choose (fun (spec, _) ->
        match resolveImport false bjoPath spec with
        | Ok artefact ->
            let source = Path.ChangeExtension(artefact, ".bjo")

            if File.Exists source && (Paths.builtBy source).IsNone then
                Some(Path.GetFullPath source)
            else
                None
        | Error _ -> None)
    |> List.distinct

/// Whether `bjoPath`'s `.dll` is current, without building anything.
///
/// It compares against the `.dll`s of the imports as they are on disk now. It
/// cannot know that an import is about to be rebuilt, so a graph build also
/// counts a module stale when anything it imports will be rebuilt.
let isCurrent (bjoPath: string) : bool =
    upToDateAgainst (resolveImport false bjoPath) bjoPath

/// How a library records one of the assemblies it links.
///
/// A module name where the dependency has a source under a package, so that an
/// importer resolves it the way it resolves an import — against its own roots,
/// in its own project. A path only where there is no name to write: a prebuilt
/// assembly with no source beside it, or a file under no package at all.
///
/// The name is derived from the `.bjo`, not from the `.dll`: they share a
/// directory and a stem, so either answers, and the source is the thing the
/// package actually contains.
let dependencyEntry (dllPath: string) : string =
    let full = Path.GetFullPath dllPath
    let bjoPath = Path.ChangeExtension(full, ".bjo")

    if File.Exists bjoPath then
        match Paths.identityOf bjoPath with
        | Some identity -> Paths.showPackageName identity.ModuleName
        | None -> full
    else
        full

/// Whether a recorded dependency is a module name rather than a path.
///
/// A module name is written the way source writes one, and no absolute path
/// begins with a parenthesis.
let private isModuleEntry (entry: string) = entry.StartsWith "("

/// The segments of a recorded module name.
let private moduleEntryParts (entry: string) : string list =
    entry.Trim([| '('; ')' |]).Split(' ')
    |> Array.filter (fun s -> s <> "")
    |> List.ofArray

/// The transitive dependencies a library's metadata names, without the empty
/// entries.
let private linkedEntriesOf (meta: ModuleMetadata.Metadata<'c>) : string list =
    meta.Deps |> List.filter (fun entry -> entry <> "")

/// The path of each dependency `dllPath` links, as this build resolves it.
///
/// - Raises when a module cannot be resolved, or when the file is not there.
/// - Resolving can build a module that is behind.
let private resolveLinked (absPath: string) (entries: string list) : string list =
    entries
    |> List.map (fun entry ->
        // A module name is resolved exactly as an import of it written inside
        // this library would be: the same function, so a dependency that is
        // behind is built here too. There is no second rule for what a module
        // name means.
        let depPath =
            if isModuleEntry entry then
                let spec = plainImport (ModulePath(moduleEntryParts entry))

                match resolveDependency absPath spec with
                | Ok path -> Path.GetFullPath path
                | Error why ->
                    failwithf
                        $"'%s{absPath}' links the module %s{entry}, which this build cannot resolve: %s{why}"
            else
                entry

        // Skipping a missing one is what this used to do, and it produced a
        // link that was quietly short a module: the names it re-exported were
        // reported as unbound in the importer, naming neither the library that
        // recorded the dependency nor the file that had gone.
        if not (File.Exists depPath) then
            failwithf
                $"'%s{absPath}' links '%s{depPath}', which is not there. Rebuild the library, or restore the assembly it was built against."

        depPath)

/// The one parameter an entry point has: the arguments, a `(Vec string)`.
///
/// `main` is called by the generated entry point rather than by anything in the
/// program, so what it takes is the runtime's to say and not inference's to
/// work out from a body:
///
/// - a `main` with no parameter is given one. The arguments exist whether or
///   not the program wants them, and the entry point then has a single call to
///   emit rather than a case analysis over what it may hand over.
/// - a `main` with no signature has that parameter declared `(Vec string)`,
///   rather than typed by whatever its body happened to constrain.
///   `(println (vec-ref args 0))` alone leaves the element type open, and a
///   generic entry point is one nothing can call. What it returns is
///   inferred; the entry point exits with it if it is an int, and with 0 if
///   it is not.
///
/// A signature written by hand is left as written and checked afterwards, by
/// `checkEntryPoint`, which can compare types rather than syntax.
///
/// Applied to the file being compiled and to nothing else: an imported module's
/// `main`, if it has one, is an ordinary function of that module's.
let private shapeEntryPoint (decls: Decl list) : Decl list =
    let entryPoint =
        decls
        |> List.tryPick (function
            | DDefun((Name.Is "main"), args, _, colour, r) -> Some(args, colour, r)
            | _ -> None)

    match entryPoint with
    | None -> decls
    | Some(args, colour, r) ->
        // Invented rather than named, because the source that would refer to it
        // is the source that did not write it.
        let withParameter =
            if not (mandatoryNames args).IsEmpty then
                decls
            else
                let received = MandatoryArg(Gensym.fresh "args", None)

                decls
                |> List.map (function
                    | DDefun((Name.Is "main"), args, body, colour, r) -> DDefun(Name.ofString "main", received :: args, body, colour, r)
                    | d -> d)

        // The parameter is declared rather than the whole type, so that what
        // `main` returns is inferred. The entry point returns 0 for a `main`
        // that does not return an int.
        if decls |> List.exists (function DSignature((Name.Is "main"), _, _, _) -> true | _ -> false) then
            withParameter
        else
            let argsType = TApp(Name.ofString "Vec", [ TName(Name.ofString "string", r) ], r)

            withParameter
            |> List.map (function
                | DDefun((Name.Is "main"), MandatoryArg(n, None) :: rest, body, colour, r) ->
                    DDefun(Name.ofString "main", MandatoryArg(n, Some argsType) :: rest, body, colour, r)
                | d -> d)

/// The type `main` ended up with, once the whole program has been checked.
///
/// `shapeEntryPoint` gives an unsignatured `main` the right signature, so the
/// only way to arrive here with a different type is to have written one — and
/// the mistake deserves a message naming the shape rather than a C# error
/// inside a generated entry point nobody wrote.
///
/// The effect is not compared: `main` may be a bjoroutine, and the entry point
/// drives the fiber.
let private checkEntryPoint (env: TypedAST.Env) (decls: Decl list) : unit =
    let definedHere =
        match List.tryLast decls with
        | Some(DModule(_, inner, _)) ->
            inner
            |> List.tryPick (function
                | DDefun((Name.Is "main"), _, _, _, r)
                | DDef((Name.Is "main"), _, r)
                | DDefMutable((Name.Is "main"), _, r) -> Some r
                | _ -> None)
        | _ -> None

    match definedHere, NameMap.tryFind (Name.ofString "main") env.Bindings with
    | Some r, Some binding ->
        let (TypedAST.Scheme(_, constraints, t)) = binding.Scheme
        let actual = Unification.prune env.Registry t

        match actual with
        | TypedAST.TFun([ TypedAST.TCon((Name.Is "Vec"), [ TypedAST.TCon((Name.Is TypedAST.TypeConstants.StringName), []) ]) ], _, _) when
            constraints.IsEmpty
            ->
            ()
        | _ ->
            failwithf
                $"Type Error at %s{Lexer.formatPos r}: 'main' is a program's entry point and takes the arguments, a (Vec string). This one is %s{DotNetInterop.showType actual}. A main written without a parameter is given the arguments anyway, and one that does not return an int exits with 0 — so the way to a different type is a signature or a parameter type, and there is nothing the entry point could pass it."
    | _ -> ()

let wrapInModule (moduleName: string) (filePath: string) (decls: Decl list) : Decl list =
    // Find the first and last range to represent the module range
    let r = 
        match decls with
        | [] ->
            { Start = { Line = 1; Column = 1 }
              End = { Line = 1; Column = 1 }
              File = filePath
              Module = moduleName }
        | first :: _ ->
            let last = List.last decls
            unionLexerRanges (Ast.declRange first) (Ast.declRange last)
    
    [ DModule(Name.ofString moduleName, decls, r) ]

let loadModuleGraph
    (mainFilePath: string)
    : Decl list
      * string list
      * Set<Name * (string * Name)>
      * Set<Name * (string * Name)>
      * ((Name * (string * Name)) * string list) list
      * Map<string * Name, (int * Name) list>
      * Map<string * Name, int list>
      * Set<Name * (string * Name)>
      * Map<Name, TypedAST.InlineTemplate>
      * (string * Name * string) list
      * Docs.Entry list =
    // A stale import found before any dependency build starts builds every
    // import of this file in parallel. See `buildImportsFirst`.
    if dependencyBuilds.Value = 0 then
        parallelRoot.Value <- Some(Path.GetFullPath mainFilePath)

    currentThisCompile.Clear()

    // Unconditionally, not only when something publishes a macro: the expander
    // is also what reports a macro used in the module that defines it.
    Macro.install ()

    // Before the first `Assembly.LoadFile` below, since it is the assemblies
    // loaded there whose dependencies would otherwise not resolve.
    installAssemblyResolver ()

    let resolvedModules = System.Collections.Generic.Dictionary<string, LoadedModule>()

    /// The `(:doc ...)` forms of the file being compiled, read but not checked.
    let mainDocs = ResizeArray<Docs.Entry>()

    /// Which file each module key belongs to, for the length of one build.
    let claimedKeys = System.Collections.Generic.Dictionary<string, string>()
    let currentPath = System.Collections.Generic.HashSet<string>()
    let dllDeps = System.Collections.Generic.HashSet<string>()

    /// Imported definitions whose call parks the thread it runs on.
    ///
    /// Collected here because this is the only place a dependency's metadata is
    /// read, and carried out whole rather than turned into declarations: it is a
    /// fact about a binding's *body*, and there is no declaration form that says
    /// one. Under the names the origin published — a module that renamed the
    /// import is resolved back through `ImportAliases` when the set is asked.
    /// Each with where it was defined, for the reason `doubleDefs` below is.
    let blockingDefs = System.Collections.Generic.HashSet<string * (string * string)>()

    /// Imported definitions whose call waits for another thread, as
    /// `blockingDefs` holds them.
    let waitingDefs = System.Collections.Generic.HashSet<string * (string * string)>()

    /// Imported definitions that can raise a condition, as `blockingDefs`
    /// holds them, with the types.
    let raisingDefs =
        System.Collections.Generic.Dictionary<string * (string * string), string list>()

    /// The type parameters imported generic functions use at run time, by
    /// origin.
    let runTimeTypeParams =
        System.Collections.Generic.Dictionary<string * string, (int * string) list>()

    /// The parameters imported functions run on another thread, by origin.
    let elsewhereParams = System.Collections.Generic.Dictionary<string * string, int list>()

    /// Imported definitions written with `defbjouble`, under the names their
    /// origin published. The suspending copy is an ordinary imported binding
    /// like any other; what this adds is that the two are a pair.
    ///
    /// Each with the module that defined it and its name there, the origin
    /// `checkExtern` records for the binding: another import may take the name
    /// over with a plain definition, and then the name is no longer a pair.
    let doubleDefs = System.Collections.Generic.HashSet<string * (string * string)>()

    /// The bodies of imported constrained generics, under the names their
    /// origin published — which is what an importer's `DExtern` points back to
    /// through `ImportAliases`, whatever an import modifier renamed it to here.
    let constrainedBodies =
        System.Collections.Generic.Dictionary<string, TypedAST.InlineTemplate>()

    /// The traits a dependency re-exported: the module whose metadata
    /// published each, and the module that declared it.
    let reExportedTraits = System.Collections.Generic.HashSet<string * string * string>()

    /// A fact's origin, as the module that defined it and the name there.
    let namedOrigin (moduleKey: string, name: string) = moduleKey, Name.ofString name

    /// A fact's binding name and origin, as Names.
    let namedFact (name: string, origin: string * string) = Name.ofString name, namedOrigin origin

    let noteFacts (facts: DllFacts) =
        for entry in facts.Blocking do
            blockingDefs.Add entry |> ignore

        for entry in facts.Waiting do
            waitingDefs.Add entry |> ignore

        for (name, origin, types) in facts.Raising do
            raisingDefs[(name, origin)] <- types

        for (origin, ps) in facts.RunTimeTypeParams do
            runTimeTypeParams[origin] <- ps

        for (origin, positions) in facts.Elsewhere do
            elsewhereParams[origin] <- positions

        for entry in facts.Doubles do
            doubleDefs.Add entry |> ignore

        for (name, body) in facts.Bodies do
            constrainedBodies[name] <- body

        for entry in facts.TraitOrigins do
            reExportedTraits.Add entry |> ignore

    /// Every import edge that reaches a given module, as the renaming it
    /// produces, the type spellings it adds, the keys of the types and
    /// constructors whose bare names it keeps, and the position of the form
    /// that wrote it.
    ///
    /// Keyed by path, like the module cache, but a *list* — the cache holds
    /// what a module says about itself, and this holds what each importer made
    /// of it.
    let edges =
        System.Collections.Generic.Dictionary<
            string,
            ResizeArray<EdgeRecord>
         >()

    /// The modules each `.dll` was built against, which it links but does not
    /// offer. See the sort below.
    let linkedOf = System.Collections.Generic.Dictionary<string, string list>()

    /// The declarations an edge view of each module taken from `dllCache` is
    /// matched on: the cache entry's `Eager`, which stays the same object
    /// while the declarations made from it do not. See `reuseParsedBodies`.
    let viewKeys = System.Collections.Generic.Dictionary<string, Decl list>()

    /// What an edge view of `m` is matched on.
    let viewKeyOf (m: LoadedModule) : Decl list =
        match viewKeys.TryGetValue m.FilePath with
        | true, key -> key
        | _ -> m.ParsedDecls

    let rec load (filePath: string) : unit =
        let absPath = Path.GetFullPath(filePath)
        if currentPath.Contains(absPath) then
            failwithf "Cyclic dependency detected: %s" absPath
        if not (resolvedModules.ContainsKey(absPath)) then
            currentPath.Add(absPath) |> ignore
            
            let cacheKey = absPath, File.GetLastWriteTimeUtc(absPath).Ticks

            let cached =
                if cacheLoadedModules.Value && absPath.EndsWith ".dll" then
                    match dllCache.TryGetValue cacheKey with
                    | true, hit -> Some hit
                    | _ -> None
                else
                    None

            let parsedDecls, carriedDecls, deps, macros, patternMacros, hashMacros, clauseMacros, accMacros, assembly =
                match cached with
                | Some hit ->
                  Timing.phase "graph: cached dll" (fun () ->
                    // A body parsed in one compilation is not shared with the
                    // next: see `reuseParsedBodies`.
                    let decls, facts =
                        if reuseParsedBodies.Value then
                            hit.Decls, hit.Facts
                        else
                            let templates, bodies = Timing.phase "graph: rebuild templates" hit.Rebuild
                            hit.Eager @ templates, { hit.Facts with Bodies = bodies }

                    viewKeys[absPath] <- hit.Eager

                    // The link set is per compilation and the parse is not, so
                    // what was linked is replayed rather than remembered.
                    let linkedDeps = Timing.phase "graph: resolve links" (fun () -> resolveLinked absPath hit.LinkedEntries)

                    for path in absPath :: linkedDeps do
                        dllDeps.Add path |> ignore
                        noteAssemblyPath path

                    linkedOf[absPath] <- linkedDeps |> List.filter ((<>) absPath)

                    Frameworks.noteImported hit.Frameworks
                    noteFacts facts

                    for name in hit.Reserved do
                        Gensym.reserve name

                    InferExpr.runGrammarCheck <- runGrammarCheck
                    assembliesByModule[Naming.moduleKeyOfPath absPath] <- hit.Assembly
                    decls, hit.Carried, [], hit.Macros, hit.PatternMacros, hit.HashMacros, hit.ClauseMacros, hit.AccMacros, Some hit.Assembly)
                | None ->

                if absPath.EndsWith(".dll") then
                    dllDeps.Add(absPath) |> ignore

                    // What reading the `.dll` reserves goes into the cache
                    // entry. See `CachedDll.Reserved`.
                    let recording =
                        if cacheLoadedModules.Value then Some(Gensym.startRecording ()) else None
                    // Before the assembly is loaded: a transformer this one
                    // publishes may call into any of these, and the resolver is
                    // what makes that possible.
                    noteAssemblyPath absPath
                    let asm, meta = metadataOf absPath

                    // A transitive dependency is *linked*, not *imported*. Its
                    // assembly has to be referenced, because that is where the
                    // code of anything re-exported through this DLL actually
                    // lives. However, we intentionally hide its internal
                    // dependencies from the current module's scope. This ensures
                    // that you can only see the things the DLL explicitly chose to export.
                    let linkedDeps = resolveLinked absPath (linkedEntriesOf meta)

                    for depPath in linkedDeps do
                        dllDeps.Add(depPath) |> ignore
                        noteAssemblyPath depPath

                    linkedOf[absPath] <- linkedDeps

                    // What this import was built against is what the importing
                    // module is compiled against too — calling a function whose
                    // signature mentions a framework type can make the emitted
                    // C# mention it — and is part of what the importer records,
                    // because a program linking this assembly has to load the
                    // frameworks it uses.
                    Frameworks.noteImported meta.Frameworks

                    if not meta.MacroTraitMethods.IsEmpty then
                        macroTraitMethods[asm] <- meta.MacroTraitMethods |> List.map Name.ofString |> Set.ofList

                    // Where a name this DLL publishes was defined, as its
                    // extern's origin says: a facade's entry names the module
                    // it passes the name on from.
                    let originOf (name: string) =
                        meta.Defs
                        |> List.tryFind (fun d -> d.Name = name)
                        |> Option.bind (fun d -> d.Origin)
                        |> Option.defaultValue (Naming.moduleKeyOfPath absPath, name)

                    // The macros as they are here, where the bodies below used
                    // to be read: they are read when they are first used, and
                    // with these (see `withMacrosOf`).
                    let macrosHere =
                        if meta.InlineTemplates.IsEmpty && meta.ConstrainedBodies.IsEmpty then
                            Macro.emptyState
                        else
                            Macro.snapshot ()

                    // Transitive, unlike the exports above: a name re-exported
                    // through this DLL is bound here, and whether calling it
                    // parks a thread is a fact about the body it still reaches.
                    let facts =
                        { Blocking = meta.BlockingDefs |> List.map (fun name -> name, originOf name)
                          Waiting = meta.WaitingDefs |> List.map (fun name -> name, originOf name)
                          Raising =
                            meta.RaisingDefs
                            |> List.map (fun entry ->
                                let bar = entry.IndexOf '|'
                                let name = entry.Substring(0, bar)
                                name, originOf name, entry.Substring(bar + 1).Split(',') |> List.ofArray)
                          RunTimeTypeParams =
                            meta.RunTimeTypeParams
                            |> List.map (fun entry ->
                                let bar = entry.IndexOf '|'
                                let name = entry.Substring(0, bar)

                                let ps =
                                    entry.Substring(bar + 1).Split(',')
                                    |> Array.map (fun p ->
                                        let eq = p.IndexOf '='
                                        int (p.Substring(0, eq)), p.Substring(eq + 1))
                                    |> List.ofArray

                                originOf name, ps)
                          Elsewhere =
                            meta.ElsewhereParams
                            |> List.map (fun entry ->
                                let bar = entry.IndexOf '|'
                                let name = entry.Substring(0, bar)
                                originOf name, entry.Substring(bar + 1).Split(',') |> Array.map int |> List.ofArray)
                          Doubles = meta.DoubleDefs |> List.map (fun name -> name, originOf name)
                          // Transitive for the same reason `BlockingDefs` is: a
                          // name re-exported through this DLL is bound here, and
                          // the body a copy would be made from is still the one
                          // it reaches.
                          Bodies =
                            Timing.phase "import: constrained bodies" (fun () ->
                                meta.ConstrainedBodies
                                |> List.map (fun entry -> entry.Name, constrainedBodyTemplate macrosHere absPath entry))
                          TraitOrigins =
                            meta.TraitOrigins
                            |> List.map (fun (t, origin) -> Naming.moduleKeyOfPath absPath, t, origin) }

                    noteFacts facts

                    // Inlineable method bodies, if this assembly published any.
                    // Without them everything that would have been inlined
                    // calls the landing pad instead.
                    let inlineImplDecls =
                        Timing.phase "import: inline templates" (fun () ->
                            meta.InlineTemplates |> List.map (inlineImplDecl macrosHere absPath))

                    // Foreign imports precede the traits: a trait's own
                    // signature may name a type an `import/class` alias
                    // introduced, and an impl's inline template may call an
                    // `import/extern` one. Impls follow the traits they belong
                    // to, because reading one back needs the trait registered.
                    let declCode =
                        meta.UnitDecls @ meta.TypeDecls @ meta.ExternDecls @ meta.TraitDecls @ meta.ImplDecls

                    let declsFromText =
                        if declCode.IsEmpty then
                            []
                        else
                            // A trait's default bodies are in here, and are
                            // code: they are spliced at every impl that leaves
                            // the method out.
                            Timing.phase "import: declarations" (fun () ->
                                ModuleMetadata.formsOf declCode
                                |> List.map (readOrigins (Naming.moduleKeyOfPath absPath))
                                |> DeclParser.parseModule)

                    // The traits of the standard library that an assembly
                    // outside it re-exported, each in a `DModule` of the module
                    // that declared it, as a re-exported type is
                    // (`reExportedGroups`). Their key is their bare name, so
                    // read as this module's, `keyTraits` would key them to this
                    // module and make each a second trait. A trait of another
                    // module has a prefixed key, and a module of the standard
                    // library keeps bare keys: `keyTraits` changes neither.
                    let traitOrigins = meta.TraitOrigins |> List.map (fun (k, m) -> Name.ofString k, m) |> Map.ofList
                    let rekeys = not (Naming.isStdModuleKey (Naming.moduleKeyOfPath absPath))

                    let isCarriedTrait (d: Decl) =
                        match d with
                        | DTrait(key, _, _, _, _, _, _, _, _) ->
                            rekeys && Map.containsKey key traitOrigins && Naming.bareTraitName (Name.text key) = Name.text key
                        | _ -> false

                    let carriedTraitDecls = declsFromText |> List.filter isCarriedTrait

                    let carriedTraits =
                        carriedTraitDecls
                        |> List.groupBy (function
                            | DTrait(key, _, _, _, _, _, _, _, _) -> Map.find key traitOrigins
                            | _ -> "")
                        |> List.map (fun (originModule, decls) ->
                            DModule(Name.ofString originModule, decls, Ast.declRange (List.head decls)))

                    let declsFromText = declsFromText |> List.filter (isCarriedTrait >> not)

                    // The bare spellings of the types this assembly declares.
                    //
                    // A type name in metadata is a *key*: the module that
                    // declared it and the name it was declared under, which
                    // resolves to itself wherever it is read. That is what a
                    // signature naming a type from a link-only dependency
                    // needs, and it is why nothing here re-derives anything.
                    // What source writes is still the bare name, so it is
                    // offered back as a spelling — the same mechanism an import
                    // modifier's spellings use, and the reason a plain import
                    // goes on meaning what it meant.
                    let typeSpellingDecls =
                        let bare = Naming.bareTypeName (Naming.moduleKeyOfPath absPath)

                        let spellingOf (kind: AliasKind) (r: Lexer.Range) (keyed: Name) =
                            let name = Name.ofString(bare (Name.text keyed))
                            if name = keyed then [] else [ DImportAlias(name, keyed, kind, r) ]

                        declsFromText
                        |> List.collect (function
                            | DType(tds, r)
                            | DTypeRec(tds, r) ->
                                tds
                                |> List.collect (fun td ->
                                    spellingOf AliasType r td.Name
                                    @ (match td.Kind with
                                       | Union cases ->
                                           cases
                                           |> List.collect (function
                                               | SimpleCase(n, _)
                                               | DataCase(n, _, _) -> spellingOf AliasConstructor r n)
                                       | Record _
                                       | Newtype _ -> spellingOf AliasConstructor r td.Name
                                       | Alias _ -> []))
                            | _ -> [])

                    // The bare spellings of the traits this assembly declares or
                    // passes on, and of their methods, as for its types. A
                    // trait in metadata is named by its key, and a method's key
                    // is made from it.
                    let traitSpellingDecls =
                        declsFromText
                        |> List.collect (function
                            | DTrait(key, _, _, _, signatures, _, _, _, r) when Naming.bareTraitName (Name.text key) <> Name.text key ->
                                DImportAlias(Name.ofString(Naming.bareTraitName (Name.text key)), key, AliasTrait, r)
                                :: (signatures
                                    |> List.map (fun (m, _, _) ->
                                        DImportAlias(m, Name.ofString(Naming.traitMethodKey (Name.text key) (Name.text m)), AliasMethod, r)))
                            | _ -> [])

                    // The types this assembly re-exported: declarations another
                    // module made, arriving under that module's key.
                    //
                    // They are kept in a `DModule` of the module that declared
                    // them, and that module is placed beside this one rather
                    // than inside it. `registerTypeDefs` keys a declaration to
                    // whichever module it is being read in, idempotently for a
                    // key that module already made — so read as this one's they
                    // would be keyed twice over and become a second type, which
                    // is exactly what a re-export must not produce.
                    //
                    // The spellings are the point of the exercise. The type's
                    // is published, because a facade may call it something of
                    // its own; every case's is derived from the declaring
                    // module's name, because a case follows its type and two
                    // spellings of one fact would be a pair that can disagree.
                    // Exporting a union exports its cases, and this is the same
                    // rule one module further along: a union that arrived
                    // without them would be a type nothing could take apart.
                    let reExportedGroups =
                        meta.ReExportedTypes
                        |> List.map (fun (entry: ModuleMetadata.ReExportedType<ModuleMetadata.Code>) ->
                            entry, DeclParser.parseModule (entry.Decl.Forms 0))
                        |> List.filter (fun (_, decls) -> not decls.IsEmpty)

                    let reExportedSpellings =
                        reExportedGroups
                        |> List.collect (fun (entry, decls) ->
                            let bare (n: Name) = Name.ofString(Naming.bareTypeName entry.OriginModule (Name.text n))
                            let r = Ast.declRange (List.head decls)

                            // The cases, and the type itself for a record or
                            // a newtype, which is constructed by its name.
                            let constructors =
                                decls
                                |> List.collect (function
                                    | DType(tds, _)
                                    | DTypeRec(tds, _) ->
                                        tds
                                        |> List.collect (fun td ->
                                            match td.Kind with
                                            | Union cs ->
                                                cs
                                                |> List.map (function
                                                    | SimpleCase(n, _) -> bare n, n
                                                    | DataCase(n, _, _) -> bare n, n)
                                            | Record _
                                            | Newtype _ when Name.text td.Name = entry.Key -> [ Name.ofString entry.Name, Name.ofString entry.Key ]
                                            | Record _
                                            | Newtype _
                                            | Alias _ -> [])
                                    | _ -> [])

                            DImportAlias(Name.ofString entry.Name, Name.ofString entry.Key, AliasType, r)
                            :: (constructors
                                |> List.map (fun (visible, n) -> DImportAlias(visible, n, AliasConstructor, r))))

                    // Declarations of other modules' types this assembly's
                    // signatures name, read the way a re-exported one is and
                    // offered under no spelling at all: what they are for is
                    // a value of the type, not a name for it.
                    let carriedGroups =
                        meta.CarriedTypes
                        |> List.map (fun (entry: ModuleMetadata.ReExportedType<ModuleMetadata.Code>) ->
                            entry, DeclParser.parseModule (entry.Decl.Forms 0))
                        |> List.filter (fun (_, decls) -> not decls.IsEmpty)

                    let carriedDecls =
                        (reExportedGroups @ carriedGroups
                         |> List.groupBy (fun (entry, _) -> entry.OriginModule)
                         |> List.map (fun (originModule, group) ->
                             let decls = group |> List.collect snd
                             DModule(Name.ofString originModule, decls, Ast.declRange (List.head decls))))
                        @ carriedTraits

                    // An exported binding becomes an extern: a name with a type
                    // and no body, which is exactly what an importer can say
                    // about it. The signature is a declaration
                    // (`ModuleMetadata.signatureText`) because a type is stored
                    // as the syntax it was written in, and there is one parser
                    // for that.
                    let externDecls =
                      Timing.phase "import: signatures" (fun () ->
                        meta.Defs
                        |> List.collect (fun d ->
                            d.Signature.Forms 0
                            |> DeclParser.parseModule
                            |> List.map (function
                                // The visible name is the one this module
                                // publishes, and that is the point of parsing
                                // once per path: the module as it describes
                                // itself, before any importer's modifiers.
                                //
                                // The origin is elsewhere only when this module
                                // was a facade for the name — it then generated
                                // no code for it, and an importer has to be
                                // pointed at the module that did.
                                | DSignature(name, t, constraints, r) ->
                                    let origin =
                                        match d.Origin with
                                        | Some(originModule, originalName) ->
                                            { OriginModule = originModule
                                              OriginalName = Name.ofString originalName
                                              Kind = AliasDef
                                              IsMethod = d.IsMethod
                                              IsMutable = d.IsMutable }
                                        | None ->
                                            { OriginModule = ""
                                              OriginalName = name
                                              Kind = AliasDef
                                              IsMethod = d.IsMethod
                                              IsMutable = d.IsMutable }

                                    // An implicit export is declared under its
                                    // qualified reference, which no import edge
                                    // offers and source cannot write: it is
                                    // there for the published bodies naming it,
                                    // and `AlphaRename.reachHidden` points them
                                    // at it, whatever the importer calls its
                                    // own things.
                                    let declared =
                                        if d.IsImplicit then
                                            let home =
                                                if origin.OriginModule = "" then
                                                    Naming.moduleKeyOfPath absPath
                                                else
                                                    origin.OriginModule

                                            Name.ofString(Naming.qualifiedBinding home (Name.text origin.OriginalName))
                                        else
                                            name

                                    DExtern(declared, origin, t, constraints, r)
                                | other -> other)
                            // After the extern, as a `(:deprecated ...)` comes
                            // after the definition it names.
                            |> List.collect (fun decl ->
                                match decl with
                                | DExtern(declared, _, _, _, r) when d.Deprecated <> "" ->
                                    [ decl; DDeprecated(declared, d.Deprecated, r) ]
                                | _ -> [ decl ])))

                    let parsedDecls =
                        typeSpellingDecls @ traitSpellingDecls @ reExportedSpellings @ declsFromText @ externDecls
                    // Macros are registered per import *edge*, not here: which
                    // name a transformer answers to is the importer's to say.
                    //
                    // No module dependencies: a DLL's transitive deps are
                    // link-only and never enter the module graph. Inline
                    // templates come last: registering one is meaningless
                    // until the trait and impl it belongs to exist.
                    let decls = parsedDecls @ inlineImplDecls

                    match recording |> Option.map Gensym.stopRecording with
                    | Some recorded when not recorded.MadeNames ->
                        dllCache[cacheKey] <-
                            { Decls = decls
                              Facts = facts
                              Carried = carriedDecls
                              Macros = meta.Macros
                              PatternMacros = meta.PatternMacros
                              HashMacros = meta.HashMacros
                              ClauseMacros = meta.ClauseMacros
                              AccMacros = meta.AccMacros
                              Assembly = asm
                              LinkedEntries = linkedEntriesOf meta
                              Frameworks = meta.Frameworks
                              Reserved = recorded.Reserved
                              Eager = parsedDecls
                              Rebuild =
                                fun () ->
                                    meta.InlineTemplates |> List.map (inlineImplDecl macrosHere absPath),
                                    meta.ConstrainedBodies
                                    |> List.map (fun entry -> entry.Name, constrainedBodyTemplate macrosHere absPath entry) }

                        viewKeys[absPath] <- parsedDecls
                    | _ -> ()

                    decls, carriedDecls, [], meta.Macros, meta.PatternMacros, meta.HashMacros, meta.ClauseMacros, meta.AccMacros, Some asm
                else
                    // Reported rather than left to `File.ReadAllText`, whose
                    // `FileNotFoundException` is not a diagnostic and so prints
                    // a compiler stack trace at whoever mistyped a path.
                    if not (File.Exists absPath) then
                        failwithf
                            "Import Error: cannot find '%s'. Paths in an (import \"...\") resolve relative to the file doing the importing."
                            absPath

                    let sourceCode = Paths.readSource absPath
                    let forms, _ = Timing.phase "graph: read source" (fun () -> Lexer.tokenizeSource absPath sourceCode |> read)
                    // Includes are spliced before anything looks at the forms, so
                    // an included file's own imports are picked up as this
                    // module's dependencies below.
                    let forms, _ = expandIncludes [ absPath ] absPath forms
                    // The implicit `(import (std prelude))` goes on *after*
                    // includes are spliced: an included file's forms land in
                    // this module, so this module's one import covers them.
                    let forms = withImplicitPrelude absPath forms

                    // After the includes, so that an included file's code is
                    // this module's.
                    let forms = forms |> List.map (stampModule (Naming.moduleKeyOfPath absPath))

                    // The docs leave here, and no parser sees them. Only the
                    // file being compiled has its docs checked: everything it
                    // imports is a `.dll`, whose docs were checked when it was
                    // built.
                    let docForms, forms = forms |> List.partition Docs.isDocForm

                    if absPath = Path.GetFullPath mainFilePath then
                        for f in docForms do
                            Diagnostics.recover "parse" (Some(getRange f)) () (fun () ->
                                mainDocs.Add(Docs.parseEntry f))

                    // Which of this module's own names are macros. Read off the
                    // S-expressions, like the imports: a `def/macro` is
                    // recognizable without parsing, and using one here has to
                    // be reported as what it is rather than as an unbound name.
                    let declaredHere (definer: string) =
                        forms
                        |> List.choose (function
                            | SList(SAtom { Token = Lexer.Symbol d }
                                    :: SList(SAtom { Token = Lexer.Symbol name } :: _, _)
                                    :: _,
                                    _) when Name.text d = definer -> Some name
                            | _ -> None)
                        |> Set.ofList

                    let localMacros = declaredHere "def/macro"
                    let localPatternMacros = declaredHere "def/pattern"
                    let localHashMacros = declaredHere "def/hash-extend"
                    let localClauseMacros = declaredHere "def/loop-clause"
                    let localAccMacros = declaredHere "def/acc-clause"

                    // Resolved *and built*: an imported `.bjo` becomes a `.dll`
                    // here, so every edge in the graph names a compiled unit and
                    // the topological sort below keys on the same paths.
                    //
                    // A module under a `_` directory is refused before it is
                    // built (`Paths.importRefusal`). A REPL entry may import
                    // anything: it is for looking around.
                    let importEdges =
                        importsOf forms
                        |> List.map (fun (spec, r) ->
                            if not TypeEnv.compilingReplEntry.Value then
                                match resolveImport false absPath spec with
                                | Ok p ->
                                    match Paths.importRefusal absPath p with
                                    | Some why -> failwithf $"Import Error at %s{Lexer.formatPos r}: %s{why}"
                                    | None -> ()
                                | Error _ -> ()

                            match Timing.phase "graph: resolve imports" (fun () -> withStamps (fun () -> resolveDependency absPath spec)) with
                            | Ok p -> Path.GetFullPath p, spec, r
                            | Error why -> failwithf $"Import Error at %s{Lexer.formatPos r}: %s{why}")

                    // Dependencies are loaded *before* this module is parsed.
                    //
                    // This is the whole reordering: a dependency's `.dll` is
                    // what says which of its names are macros, and the parser
                    // has to know that at the moment it meets one in head
                    // position. Parsing first and collecting `DImport`s
                    // afterwards cannot work, however the expander is written.
                    // What each import offers this module under each name, as
                    // the thing the name stands for. For the ambiguity check.
                    let offers = ResizeArray<Diagnostics.NameSpace * string * string * string * bool>()
                    // Each edge's module, surface and modifiers, for the names
                    // an `only` or an `except` leaves out.
                    let edgeSurfaces = ResizeArray<string * ImportSurface * ImportModifier list>()

                    // The names the imports bind as something other than a
                    // macro: a binding, a type, a constructor or a trait
                    // method. Read by `takeMacroExports`.
                    let plainImports = System.Collections.Generic.HashSet<Name>()
                    // Each edge's path and the names `(everything-from ...)`
                    // re-exports from it.
                    let reExportable = ResizeArray<ImportPath * Name list>()

                    for (dep, spec, r) in importEdges do
                        load dep

                        // The modifiers belong to this edge, so the renaming is
                        // computed here rather than inside `load`, which is
                        // keyed by path and shared by every importer.
                        let m = resolvedModules[dep]

                        let makeView () : EdgeView =
                            let surface =
                                surfaceOf m.ModuleName m.ParsedDecls m.Carried m.Macros m.PatternMacros m.HashMacros m.ClauseMacros m.AccMacros
                            let renaming = defRenaming r (Path.GetFileName dep) surface spec.Modifiers

                            { Decls = viewKeyOf m
                              Macros = m.Macros
                              Surface = surface
                              Renaming = renaming
                              Offers =
                                if isPreludePath spec.Path then
                                    []
                                else
                                    offeredNames m.ModuleName m.ParsedDecls surface renaming spec.Modifiers
                              ReExportable = reExportableNames surface renaming spec.Modifiers
                              PlainNames = plainNamesOf m.ParsedDecls surface renaming
                              TypeRenaming = typeRenaming surface spec.Modifiers
                              KeptSpellings = keptSpellings surface spec.Modifiers
                              MacroBindings =
                                match m.Assembly with
                                | Some asm ->
                                    macroBindingsOf
                                        asm
                                        m.Macros
                                        m.PatternMacros
                                        m.HashMacros
                                        m.ClauseMacros
                                        m.AccMacros
                                        m.ParsedDecls
                                        renaming
                                        (hashRenaming surface spec.Modifiers)
                                | None -> [] }

                        let view =
                          Timing.phase "graph: edge views" (fun () ->
                            if cacheLoadedModules.Value && m.Assembly.IsSome then
                                match edgeViews.TryGetValue((dep, spec)) with
                                | true, kept when obj.ReferenceEquals(kept.Decls, viewKeyOf m)
                                                  && obj.ReferenceEquals(kept.Macros, m.Macros) -> kept
                                | _ ->
                                    // Kept only if making it changed no
                                    // names: a view has nothing to replay.
                                    let made, recorded = Gensym.recording makeView

                                    if recorded.Reserved.IsEmpty && not recorded.MadeNames then
                                        edgeViews[(dep, spec)] <- made

                                    made
                            else
                                makeView ())

                        for offer in view.Offers do
                            offers.Add offer

                        edgeSurfaces.Add((m.ModuleName, view.Surface, spec.Modifiers))
                        reExportable.Add((spec.Path, view.ReExportable))

                        for name in view.PlainNames do
                            plainImports.Add name |> ignore

                        if not (edges.ContainsKey dep) then
                            edges[dep] <- ResizeArray()

                        edges[dep].Add(view.Renaming, view.TypeRenaming, view.KeptSpellings, r)

                        // A macro has to be in the table under the name this
                        // import gives it before the form using it is read.
                        for register, binding in view.MacroBindings do
                            register binding

                    // `(:alias new old)` where `old` is a macro, for the same
                    // reason: the parser decides what a head symbol means at the
                    // moment it meets it, and by inference time every use has
                    // already been read as an ordinary call. An alias of an
                    // ordinary binding is not one of these and is left to the
                    // type checker.
                    for form in forms do
                        match form with
                        | SList([ SAtom { Token = Lexer.Keyword (Name.Is "alias") }
                                  SAtom { Token = Lexer.Symbol newName }
                                  SAtom { Token = Lexer.Symbol oldName } ],
                                _) ->
                            Macro.alias newName oldName |> ignore
                            Macro.aliasPattern newName oldName |> ignore
                            Macro.aliasHash newName oldName |> ignore
                            Macro.aliasClause newName oldName |> ignore
                            Macro.aliasAcc newName oldName |> ignore
                        | _ -> ()

                    // Set immediately before parsing, and not earlier: loading a
                    // dependency parses *that* module, whose own macros are a
                    // different set.
                    Macro.setLocalMacros localMacros
                    Macro.setLocalPatternMacros localPatternMacros
                    Macro.setLocalHashMacros localHashMacros
                    Macro.setLocalClauseMacros localClauseMacros
                    Macro.setLocalAccMacros localAccMacros
                    // Saved and put back: parsing a module can load and parse
                    // another, and each answers `(current-module)` for itself.
                    let outerModuleKey = Parser.currentModuleKey.Value
                    Parser.currentModuleKey.Value <- Naming.moduleKeyOfPath absPath

                    // The names two imports offer as different things, before
                    // parsing, because a macro is expanded while the module is
                    // parsed. This module's own macros are its own.
                    let ownKey = Naming.moduleKeyOfPath absPath

                    // At the prompt a name that an earlier entry offers is no
                    // ambiguity: the entry's definition wins.
                    // - An entry imports the session's imports first and the
                    //   entries it links after them (`Repl.entrySource`), so
                    //   an entry's spelling is filed last, and the later
                    //   import wins.
                    // - Of two entries, the later one's definition takes the
                    //   place of the earlier one's. Two are linked at once when
                    //   both are linked unconditionally, as an entry declaring
                    //   a trait is.
                    // - A definition that reuses a name an import of the
                    //   session offers therefore shadows it, as a module's own
                    //   definition does in a file.
                    let ambiguous =
                        let fromEntry (providers: string list) =
                            providers |> List.exists (fun p -> p.StartsWith Naming.replEntryModulePrefix)

                        ambiguousNames offers
                        |> Map.filter (fun _ (providers, _) ->
                            not (TypeEnv.compilingReplEntry.Value && fromEntry providers))

                    let setAmbiguous (own: Set<Name>) =
                        let own = own |> Set.map Name.text

                        let kept =
                            ambiguous |> Map.filter (fun (_, name) _ -> not (Set.contains name own))

                        Diagnostics.ambiguousImports.Value <-
                            if kept.IsEmpty then
                                Map.remove ownKey Diagnostics.ambiguousImports.Value
                            else
                                Map.add ownKey kept Diagnostics.ambiguousImports.Value

                    setAmbiguous (Set.unionMany [ localMacros; localPatternMacros; localHashMacros; localClauseMacros; localAccMacros ])

                    Diagnostics.withheldNames.Value <-
                        match withheldNames edgeSurfaces with
                        | w when w.IsEmpty -> Map.remove ownKey Diagnostics.withheldNames.Value
                        | w -> Map.add ownKey w Diagnostics.withheldNames.Value

                    importNamesProbe.Value absPath (List.ofSeq reExportable) plainImports
                    let forms = Timing.phase "graph: expand macros" (fun () -> expandEverythingFrom (List.ofSeq reExportable) forms)

                    let parsed =
                        try
                            Timing.phase "graph: parse declarations" (fun () -> DeclParser.parseModule forms)
                        finally
                            Parser.currentModuleKey.Value <- outerModuleKey

                    // And a name this module defines wins over an import (rule
                    // 1), so it is no ambiguity.
                    setAmbiguous (Set.unionMany [ localMacros; localPatternMacros; localHashMacros; localClauseMacros; localAccMacros; ownNames parsed ])

                    // `(export name)` or `(re-export name)` of an imported
                    // macro publishes the macro again
                    // (`ModuleMetadata.reExportedMacros`). Taken out of the
                    // declaration, which asks each name for a binding. Read
                    // while the macro table is this module's.
                    let parsed =
                        if absPath = Path.GetFullPath mainFilePath then
                            let own =
                                Set.unionMany
                                    [ localMacros; localPatternMacros; localHashMacros; localClauseMacros; localAccMacros; ownNames parsed ]

                            let (macros, patterns, hashes, clauses, accs), scope, parsed =
                                takeMacroExports own (Set.ofSeq plainImports) parsed

                            ModuleMetadata.reExportedMacros.Value <- macros
                            ModuleMetadata.reExportedPatternMacros.Value <- patterns
                            ModuleMetadata.reExportedHashMacros.Value <- hashes
                            ModuleMetadata.reExportedClauseMacros.Value <- clauses
                            ModuleMetadata.reExportedAccMacros.Value <- accs
                            ModuleMetadata.reExportedMacroScope.Value <- scope |> List.map (fun (m, n) -> m, Name.text n)
                            parsed
                        else
                            parsed

                    Macro.setLocalMacros Set.empty
                    Macro.setLocalPatternMacros Set.empty
                    Macro.setLocalHashMacros Set.empty
                    Macro.setLocalClauseMacros Set.empty
                    Macro.setLocalAccMacros Set.empty

                    // Only the file being compiled has an entry point. A `main`
                    // in a module this one imports is one of its functions.
                    let parsed =
                        if absPath = Path.GetFullPath mainFilePath then
                            shapeEntryPoint parsed
                        else
                            parsed

                    // Every type is written, where `Written` can be seen: in a
                    // module of the prelude's, and in the prelude itself.
                    let parsed =
                        let dir = Path.GetDirectoryName absPath

                        let isPrelude =
                            isStandardLibrary absPath
                            && ((Path.GetFileName absPath = "prelude.bjo" && Path.GetFileName dir = "std")
                                || (Path.GetFileName absPath = "core.bjo"
                                    && Path.GetFileName dir = "prelude"
                                    && Path.GetFileName(Path.GetDirectoryName dir) = "std"))

                        if isPrelude || importsOf forms |> List.exists (fun (s, _) -> isPreludePath s.Path) then
                            TypeSyntax.withWrittenImpls parsed
                        else
                            parsed

                    parsed, [], (importEdges |> List.map (fun (dep, _, _) -> dep)), [], [], [], [], [], None

            // Dependencies were loaded above, before this module was parsed. A
            // `.dll` has none to load: its transitive deps are link-only and
            // never enter the module graph.

            let moduleName = Naming.moduleKeyOfPath absPath

            // Two files, one identity. It is what a shadowing package produces
            // when neither file is under the other's root, and what two
            // directories whose names differ only in `-` against `_` produce —
            // `identSegment` folds both to the same segment. Either way the
            // second module's declarations would be registered under the first
            // one's key, and the error is about names nobody wrote.
            match claimedKeys.TryGetValue moduleName with
            | true, other when other <> absPath ->
                failwithf
                    $"'%s{absPath}' and '%s{other}' are both the module %s{Naming.showTypeName moduleName}. Two files cannot share one module name: rename one, or take one of them out of the package that claims it."
            | _ -> claimedKeys[moduleName] <- absPath

            resolvedModules.[absPath] <- {
                FilePath = absPath
                ModuleName = moduleName
                Dependencies = deps
                ParsedDecls = parsedDecls
                Carried = carriedDecls
                Macros = macros
                PatternMacros = patternMacros
                HashMacros = hashMacros
                ClauseMacros = clauseMacros
                AccMacros = accMacros
                Assembly = assembly
            }
            currentPath.Remove(absPath) |> ignore

    load mainFilePath
    
    // Sort topologically
    let sorted = System.Collections.Generic.List<LoadedModule>()
    let visited = System.Collections.Generic.HashSet<string>()
    let rec visit (path: string) =
        if not (visited.Contains(path)) then
            visited.Add(path) |> ignore
            let m = resolvedModules.[path]
            for dep in m.Dependencies do
                visit dep
            // A `.dll` comes after the modules of this graph it was built
            // against, though it does not import them here: what it publishes
            // may name their traits, as every type's `Written` implementation
            // names the prelude's, whatever order the importer wrote.
            match linkedOf.TryGetValue path with
            | true, linked ->
                for dep in linked do
                    if resolvedModules.ContainsKey dep then visit dep
            | _ -> ()
            sorted.Add(m)

    visit (Path.GetFullPath(mainFilePath))

    // Every spelling an import made visible: its namespace, the name, where it
    // came from, whether a modifier invented it, and the import that did.
    // Rule 5 is decided over this once every module's edges are known.
    let spellings =
        ResizeArray<Diagnostics.NameSpace * string * string * string * bool * Lexer.Range>()

    /// The view of `m` reached by `edgeList`. See `ModuleView`.
    let makeView (m: LoadedModule) (edgeList: EdgeRecord list) : ModuleView =
        let merged, typeSpellings, byOriginal, keptKeys =
            match edgeList with
            | [ (renaming, types, kept, _) ] ->
                let entries = Name.entriesByText renaming
                let merged = entries |> List.map (fun (original, visible) -> original, visible, 0)

                let typeSpellings =
                    let seen = System.Collections.Generic.HashSet<struct (Name * Name * AliasKind)>()
                    let out = ResizeArray<Name * Name * AliasKind * int>(types.Length)

                    for (original, visible, kind) in types do
                        if seen.Add(struct (original, visible, kind)) then
                            out.Add(original, visible, kind, 0)

                    Seq.toList out

                let byOriginal = renaming |> Map.map (fun _ visible -> [ visible ])
                merged, typeSpellings, byOriginal, kept
            | _ ->
                let seenVals = System.Collections.Generic.HashSet<struct (Name * Name)>()
                let mergedAcc = ResizeArray<Name * Name * int>()
                let grouped = System.Collections.Generic.Dictionary<Name, ResizeArray<Name>>()
                let seenTypes = System.Collections.Generic.HashSet<struct (Name * Name * AliasKind)>()
                let typeAcc = ResizeArray<Name * Name * AliasKind * int>()
                let mutable keptKeys = Set.empty
                let mutable i = 0

                for (renaming, types, kept, _) in edgeList do
                    for (original, visible) in Name.entriesByText renaming do
                        if seenVals.Add(struct (original, visible)) then
                            mergedAcc.Add(original, visible, i)

                            match grouped.TryGetValue original with
                            | true, list -> list.Add visible
                            | false, _ ->
                                let list = ResizeArray<Name>(2)
                                list.Add visible
                                grouped[original] <- list

                    for (original, visible, kind) in types do
                        if seenTypes.Add(struct (original, visible, kind)) then
                            typeAcc.Add(original, visible, kind, i)

                    if not kept.IsEmpty then
                        keptKeys <- Set.union keptKeys kept

                    i <- i + 1

                let mutable byOriginal = Map.empty

                for KeyValue(original, visibles) in grouped do
                    byOriginal <- Map.add original (Seq.toList visibles) byOriginal

                Seq.toList mergedAcc, Seq.toList typeAcc, byOriginal, keptKeys

        let valueSpellings =
            [ for (original, visible, i) in merged ->
                  Diagnostics.ValueName, Name.text visible, m.ModuleName, Name.text original, visible <> original, i ]

        // Reported under the name source writes rather than the key, which
        // is what the reader of the collision message is looking at. A key
        // this module did not make is one it re-exported, and there is no
        // prefix of this module's to take off it — what a reader can act on
        // is then the whole thing, module and all.
        let otherSpellings =
            [ for (key, visible, kind, i) in typeSpellings do
                  let readable =
                      match kind with
                      | AliasTrait
                      | AliasMethod -> Naming.showTraitName (Name.text key)
                      | _ ->
                          let key = Name.text key
                          let bare = Naming.bareTypeName m.ModuleName key
                          if bare = key then Naming.showTypeName key else bare

                  let nameSpace =
                      match kind with
                      | AliasType -> Diagnostics.TypeName
                      | AliasTrait -> Diagnostics.TraitName
                      | AliasDef
                      | AliasMacro
                      | AliasConstructor
                      | AliasMethod -> Diagnostics.ValueName

                  yield nameSpace, Name.text visible, m.ModuleName, readable, true, i ]

        let keptDecls =
            m.ParsedDecls
            |> List.filter (function
                | DImportAlias(_, key, (AliasType | AliasConstructor | AliasTrait | AliasMethod), _) ->
                    Set.contains key keptKeys
                | _ -> true)

        { Decls = m.ParsedDecls
          Edges = edgeList |> List.map (fun (renaming, types, kept, _) -> renaming, types, kept)
          Spellings = valueSpellings @ otherSpellings
          TypeSpellings = typeSpellings
          Renamed = applyDefRenaming m.ModuleName byOriginal keptDecls }

    /// A module's declarations as its importers see them.
    ///
    /// The main module has no importer and is left exactly as parsed.
    let viewOf (m: LoadedModule) : Decl list =
      Timing.phase "graph: module views" (fun () ->
        match edges.TryGetValue m.FilePath with
        | true, edgeList ->
            let edgeList = List.ofSeq edgeList

            let sameEdge (a1, b1, c1) ((a2, b2, c2, _): EdgeRecord) =
                obj.ReferenceEquals(a1, a2) && obj.ReferenceEquals(b1, b2) && obj.ReferenceEquals(c1, c2)

            let view =
                // Not in a batch: the view holds renamed copies of the bodies. See
                // `reuseParsedBodies`.
                if cacheLoadedModules.Value && reuseParsedBodies.Value && m.Assembly.IsSome then
                    match moduleViews.TryGetValue m.FilePath with
                    | true, kept when
                        obj.ReferenceEquals(kept.Decls, m.ParsedDecls)
                        && kept.Edges.Length = edgeList.Length
                        && List.forall2 sameEdge kept.Edges edgeList
                        ->
                        kept
                    | _ ->
                        // Kept only if making it changed no names, as an
                        // edge view is.
                        let made, recorded = Gensym.recording (fun () -> makeView m edgeList)

                        if recorded.Reserved.IsEmpty && not recorded.MadeNames then
                            moduleViews[m.FilePath] <- made

                        made
                else
                    makeView m edgeList

            let positions = edgeList |> List.map (fun (_, _, _, r) -> r) |> Array.ofList

            for (nameSpace, visible, moduleName, original, renamed, i) in view.Spellings do
                spellings.Add(nameSpace, visible, moduleName, original, renamed, positions[i])

            let aliasDecls =
                view.TypeSpellings
                |> List.map (fun (original, visible, kind, i) -> DImportAlias(visible, original, kind, positions[i]))

            aliasDecls @ view.Renamed
        | _ -> m.ParsedDecls)

    // The implementations of the modules this compilation links and does not
    // import. A type reaches a module through one that passes it on, and its
    // implementations live with it or with their traits (see
    // `CheckDecl.refuseOrphan`): a module holding a value of the type, and
    // importing neither, would take the trait's blanket at it. They are read
    // just before the module being compiled, once every trait and type they
    // could name is registered. The linked modules' names stay out of scope.
    //
    // Their traits come too, ahead of every implementation, and only into the
    // registry (see `CheckDecl`'s `DLinked`). A body published by an imported
    // module may call a method of a trait that this module does not import,
    // and an importer checks its copy of the body here (`Monomorphise`,
    // `TraitInline`). Without the trait, the method was an unbound name there,
    // and the trait's implementations were refused for want of their trait.
    let loaded = resolvedModules.Keys |> Set.ofSeq

    let linkedGroups =
        let groupOf (dll: string) (code: ModuleMetadata.Code list) =
            let moduleKey = Naming.moduleKeyOfPath dll

            let decls =
                if code.IsEmpty then
                    []
                else
                    ModuleMetadata.formsOf code
                    |> List.map (readOrigins moduleKey)
                    |> DeclParser.parseModule
                    |> List.map DLinked

            match decls with
            | [] -> None
            | first :: _ -> Some(DModule(Name.ofString moduleKey, decls, declRange first))

        let linkedOf (dll: string) =
            let read () =
                let meta = snd (metadataOf dll)

                { Traits = groupOf dll meta.TraitDecls
                  Impls = groupOf dll meta.ImplDecls
                  DepCount = meta.Deps |> List.filter ((<>) "") |> List.length }

            if cacheLoadedModules.Value then
                let key = Path.GetFullPath dll, File.GetLastWriteTimeUtc(dll).Ticks

                match linkedCache.TryGetValue key with
                | true, (linked, reserved) ->
                    for name in reserved do
                        Gensym.reserve name

                    linked
                | _ ->
                    let linked, recorded = Gensym.recording read

                    if not recorded.MadeNames then
                        linkedCache[key] <- (linked, recorded.Reserved)

                    linked
            else
                read ()

        // Once per `.dll` in a compilation: the linked traits are ordered by
        // it and then read from it, and `linkedImpls` reads it too.
        let read = System.Collections.Generic.Dictionary<string, Linked>()

        fun (dll: string) ->
            let dll = Path.GetFullPath dll

            match read.TryGetValue dll with
            | true, linked -> linked
            | _ ->
                let linked = linkedOf dll
                read[dll] <- linked
                linked

    let linkedImpls =
      Timing.phase "graph: linked declarations" (fun () ->
        let linked =
            dllDeps
            |> Seq.filter (fun dll -> not (Set.contains (Path.GetFullPath dll) loaded))
            |> Seq.distinctBy Path.GetFullPath
            |> List.ofSeq

        let groups = linked |> List.map linkedGroups

        (groups |> List.choose _.Traits) @ (groups |> List.choose _.Impls))

    // The traits of the linked modules an imported assembly was built
    // against, read before its own declarations. One of its traits may
    // require a trait of such a module, and its declaration is checked again
    // here. They are registered as `linkedImpls` registers them; reading them
    // there again changes nothing.
    // - A module's `Deps` hold everything it was built against, so one that
    //   needs another lists more: fewer first is a dependency order.
    // - Each is read once, before the first module that needs it.
    let linkedTraitsBefore =
        let placed = System.Collections.Generic.HashSet<string>()

        fun (m: LoadedModule) ->
            match linkedOf.TryGetValue m.FilePath with
            | true, deps ->
                deps
                |> List.map Path.GetFullPath
                |> List.filter (fun dll -> not (Set.contains dll loaded) && placed.Add dll)
                |> List.sortBy (fun dll -> (linkedGroups dll).DepCount)
                |> List.choose (fun dll -> (linkedGroups dll).Traits)
            | _ -> []

    let allDecls =
        let groups =
            sorted
            |> Seq.map (fun m ->
                // What a module carried stands beside it and ahead of it: those
                // declarations belong to the module that made them, so they are
                // registered as its, and the module re-exporting them is checked
                // after they exist. A module reached both directly and through a
                // facade therefore has its types registered twice, under one key
                // and with one meaning, which is the whole point of the key.
                m.Carried @ linkedTraitsBefore m @ wrapInModule m.ModuleName m.FilePath (viewOf m))
            |> List.ofSeq

        // The module being compiled is the last one sorted.
        match List.rev groups with
        | compiled :: dependencies -> List.concat (List.rev dependencies) @ linkedImpls @ compiled
        | [] -> linkedImpls

    // Rule 5. Only a spelling a modifier *invented* is checked: two plain
    // imports offering the same name is the older shadowing rule, where the
    // later import wins, and widening this to cover it would reject programs
    // that have always compiled.
    //
    // A group with no invented spelling passes, so only the groups of the
    // names a modifier invented are made.
    let invented =
        spellings
        |> Seq.filter (fun (_, _, _, _, renamed, _) -> renamed)
        |> Seq.map (fun (ns, v, _, _, _, _) -> ns, v)
        |> System.Collections.Generic.HashSet

    let candidates =
        if invented.Count = 0 then
            Seq.empty
        else
            spellings |> Seq.filter (fun (ns, v, _, _, _, _) -> invented.Contains((ns, v)))

    for ((_, visible), group) in candidates |> Seq.groupBy (fun (ns, v, _, _, _, _) -> ns, v) do
        let origins =
            group
            |> Seq.map (fun (_, _, originModule, original, _, _) -> originModule, original)
            |> Seq.distinct
            |> List.ofSeq

        if origins.Length > 1 && group |> Seq.exists (fun (_, _, _, _, renamed, _) -> renamed) then
            let (_, _, _, _, _, r) = group |> Seq.find (fun (_, _, _, _, renamed, _) -> renamed)
            let describe (m: string, n: string) = $"'%s{n}' from %s{Naming.moduleNameOfPath m}"
            let both = origins |> List.map describe |> String.concat " and "

            failwithf
                $"Import collision at %s{Lexer.formatPos r}: '%s{visible}' would name %s{both}. A modifier or (:alias ...) that produces a name another import already produces is an error, not a shadowing."

    allDecls,
    dllDeps |> Seq.toList,
    blockingDefs |> Seq.map namedFact |> Set.ofSeq,
    waitingDefs |> Seq.map namedFact |> Set.ofSeq,
    raisingDefs |> Seq.map (fun kv -> namedFact kv.Key, kv.Value) |> List.ofSeq,
    runTimeTypeParams
    |> Seq.map (fun kv ->
        namedOrigin kv.Key, kv.Value |> List.map (fun (i, p) -> i, Name.ofString p))
    |> Map.ofSeq,
    elsewhereParams |> Seq.map (fun kv -> namedOrigin kv.Key, kv.Value) |> Map.ofSeq,
    doubleDefs |> Seq.map namedFact |> Set.ofSeq,
    constrainedBodies |> Seq.map (fun kv -> Name.ofString kv.Key, kv.Value) |> Map.ofSeq,
    reExportedTraits
    |> Seq.map (fun (facade, traitName, origin) -> facade, Name.ofString traitName, origin)
    |> List.ofSeq,
    List.ofSeq mainDocs

/// Which module each top-level name belongs to.
///
/// Built from the typed program rather than from the environment, because the
/// environment says only *that* a name is bound. A name reached through an
/// imported `.dll` arrives as a `TExtern` inside that dll's module, which is
/// exactly the answer wanted for a helper the origin module itself imported
/// from a third module.
///
/// The answer is the module *and* the name that module knows it by, which
/// differ for an import brought in under a modifier: the qualified reference
/// has to spell the original, since that is what the origin's class defines.
///
/// An `import/extern` alias takes its name over from an import, so it removes
/// the name: the alias has no module class of its own, and a copy of a body
/// that calls it has to leave the name as written. Qualified to the import, the
/// copy called the import's function.
let private moduleOfName (decls: TypedAST.TDecl list) : Map<Name, string * Name> =
    decls
    |> TypedAST.collectDecls (function
        | TypedAST.TModule(modName, inner, _) ->
            let modName = Name.text modName

            inner
            |> List.collect (function
                | TypedAST.TDef(n, _, _, _) -> [ n, Some(modName, n) ]
                | TypedAST.TDefMutable(n, _, _, _) -> [ n, Some(modName, n) ]
                | TypedAST.TDefun(n, _, _, _, _, _, _, _, _) -> [ n, Some(modName, n) ]
                | TypedAST.TExtern(visible, origin, _, _) ->
                    [ visible, Some(origin.OriginModule, origin.OriginalName) ]
                | TypedAST.TImportExtern(infos, _) -> infos |> List.map (fun info -> info.Alias, None)
                | _ -> [])
        | _ -> [])
    |> List.fold
        (fun acc (name, origin) ->
            match origin with
            | Some o -> Map.add name o acc
            | None -> Map.remove name acc)
        Map.empty

/// Works out what each local inline template's free variables should be emitted
/// as, now that the whole program has been checked.
///
/// This cannot be done before inference — `infer` fails hard on unbound names
/// and `Origin_Module::helper` is not one — and it cannot be skipped for local
/// impls either. Without it, a body that calls a module-level `helper`, inlined
/// into a caller that happens to have a local named `helper`, emits a bare
/// `helper` that binds to the local.
let private qualifyInlineTemplates (moduleOf: Map<Name, string * Name>) (env: TypedAST.Env) : TypedAST.Env =
    let qualified =
        env.Registry.InlineMethods
        |> ChampMap.map (fun _ (tpl: TypedAST.InlineTemplate) ->
            // A template read back from a `.dll` was qualified where it was
            // written, by a compilation that could see its module's imports,
            // and its body is not read for this: it is read when it is used.
            if tpl.Imported || not (Map.isEmpty tpl.Qualification) then
                tpl
            else
                { tpl with Qualification = AlphaRename.qualificationOf moduleOf tpl.Params tpl.Body.Value })

    { env with
        Registry = { env.Registry with InlineMethods = qualified } }

/// What each name an import binds ends up bound to, before inference: the
/// origin of the last extern for it, in the order the modules are checked,
/// which is the entry `checkExtern` leaves in `ImportAliases`. The module
/// being compiled is last and imports nothing of its own, so it is left out.
let private importOrigins (decls: Decl list) : Map<Name, string * Name> =
    let dependencies = decls |> List.truncate (max 0 (List.length decls - 1))

    dependencies
    |> List.fold
        (fun acc d ->
            match d with
            | DModule(moduleName, inner, _) ->
                inner
                |> List.fold
                    (fun acc d ->
                        match d with
                        | DExtern(visible, origin, _, _, _) ->
                            let m = if origin.OriginModule = "" then Name.text moduleName else origin.OriginModule
                            Map.add visible (m, origin.OriginalName) acc
                        | _ -> acc)
                    acc
            | _ -> acc)
        Map.empty

/// The frontend, from the source file to the tree code generation emits.
///
/// `codegen` false is a check, which wants the diagnostics and not the tree:
/// the passes that only make the tree fit to emit, which cannot report
/// anything, are left out. Every pass that can report is still run, the
/// lowerings included, since the colour check reads the program as it will be
/// emitted.
let runFrontend (codegen: bool) (mainFilePath: string) =
    try
        Diagnostics.progress "=== Step 1: Parsing & Module Resolution ==="
        let parsedModuleDecls, dllDeps, importedBlocking, importedWaiting, importedRaising, importedRunTime, importedElsewhere, importedDoubles, importedBodies, reExportedTraits, docEntries =
            Timing.phase "parse + module graph" (fun () -> loadModuleGraph mainFilePath)

        // A dependency compiled while the graph was loaded has published its
        // own docs and emitted them; nothing of them belongs to this module.
        Docs.published.Value <- ""

        // The macros *this* compilation publishes. The main module is last, and
        // is the only one being compiled — everything before it arrived as a
        // `.dll` and already declared its own macros in its own metadata.
        //
        // Read here rather than after type checking, because `DMacro` does not
        // survive it: a macro is checked as the `defun` it also produced.
        let declaredMacros, declaredPatternMacros, declaredHashMacros, declaredClauseMacros, declaredAccMacros =
            match List.tryLast parsedModuleDecls with
            | Some(DModule(_, decls, _)) ->
                decls |> List.choose (function DMacro(n, _) -> Some n | _ -> None),
                decls |> List.choose (function DPatternMacro(n, _) -> Some n | _ -> None),
                decls |> List.choose (function DHashMacro(n, _) -> Some n | _ -> None),
                decls |> List.choose (function DClauseMacro(n, _) -> Some n | _ -> None),
                decls |> List.choose (function DAccMacro(n, _) -> Some n | _ -> None)
            | _ -> [], [], [], [], []

        // The parse gate. A form that failed to parse contributed no
        // declarations, so what follows would type check a module with holes in
        // it and report an unknown name for every use of everything that was
        // dropped. Those reports would be about the parse error, and would not
        // say so.
        if Diagnostics.hasErrors () then
            Diagnostics.report ()
            None
        else

        // Before any pass rewrites the module: a binding is then the one the
        // program wrote.
        match List.tryLast parsedModuleDecls with
        | Some(DModule(_, decls, _)) ->
            Timing.phase "unused names" (fun () ->
                Unused.rejectNames decls
                Unused.warn (not TypeEnv.compilingReplEntry.Value) decls)
        | _ -> ()

        Diagnostics.progress "=== Step 2: Normalization ==="
        // First of the source-to-source passes, and before `LetRecify` on
        // purpose: an applied lambda reduced into a `let` chain here is one
        // fewer closure for every pass after it to carry, and the bindings it
        // leaves behind are what `LetRecify` orders.
        let normalizedDecls =
            Timing.phase "normalize" (fun () -> Normalize.normalizeModuleWith Prelude.builtinNames parsedModuleDecls)

        let letrecifiedDecls = Timing.phase "letrecify" (fun () -> letrecifyModule normalizedDecls)

        Diagnostics.progress "=== Step 3: Type Checking ==="

        // A dependency's `defbjouble`s have to be in the registry *before*
        // inference, not after: generating a suspending copy for every `defun`
        // that reaches one is a pass over the declarations, and the port surface
        // it reaches lives entirely behind this module boundary. An empty seed
        // set here would mean no module but the prelude ever generated a copy.
        //
        // The twin's name is derived rather than published — one function
        // decides it on both sides, so the two cannot drift.
        //
        // A claim an import makes about a name — that it is a pair, or that it
        // parks — holds only while the name ends up bound to what the claim is
        // about: a later import's plain `read-line` takes the name over from
        // the prelude's, and a call to it is neither to be pointed at the
        // prelude's `read-line__bjo` nor reported as parking.
        let origins = Timing.phase "import origins" (fun () -> importOrigins parsedModuleDecls)

        let stillBound (name: Name, origin: string * Name) =
            match Map.tryFind name origins with
            | Some bound -> bound = origin
            | None -> true

        let importedDoublePairs =
            importedDoubles
            |> Seq.filter stillBound
            |> Seq.map (fun (name, _) -> name, Naming.suspendingCopyOf name)
            |> Map.ofSeq

        // Which of the dependencies' exports park a thread goes in here too,
        // joined to what the builtins say about themselves. Nothing in
        // inference reads it, but `checkModule` drops the names this module
        // takes over with definitions of its own, as it drops their
        // `DoubleDefs` entries: a claim about an import's body is not one about
        // this module's.
        // Each registry field set here is part of `Inference.startKey`.
        let startEnv =
            { Prelude.prelude with
                Registry =
                    { Prelude.prelude.Registry with
                        DoubleDefs =
                            importedDoublePairs
                            |> Map.fold (fun acc k v -> Map.add k v acc) Prelude.prelude.Registry.DoubleDefs
                        BlockingNames =
                            importedBlocking
                            |> Set.filter stillBound
                            |> Set.map fst
                            |> Set.union Prelude.prelude.Registry.BlockingNames
                        WaitingNames =
                            importedWaiting
                            |> Set.filter stillBound
                            |> Set.map fst
                            |> Set.union Prelude.prelude.Registry.WaitingNames
                        RaisingNames =
                            importedRaising
                            |> List.filter (fst >> stillBound)
                            |> List.map (fun ((name, _), types) -> name, types)
                            |> Map.ofList
                        RunTimeTypeParams = importedRunTime
                        ElsewhereParams = importedElsewhere } }

        let env, typedAst =
            Timing.phase "type check" (fun () -> Inference.checkProgram startEnv letrecifiedDecls)

        // The dependencies' constrained bodies, added after inference because
        // nothing in inference reads a body's source, and `Monomorphise` below
        // is the only thing that does. The pairs and the blocking names came in
        // with `startEnv` and are not joined again: that would put back the
        // names this module took over.
        //
        // A trait a dependency re-exported was registered as that dependency's,
        // because its declaration was read from there; it is put back with the
        // module that declared it. Only an entry still naming the re-exporter
        // is touched: a trait of that name declared since is somebody else's.
        // Nothing in inference minds the interim answer, since the one question
        // it asks is whether a trait is the module being compiled's own, and
        // that module never reads its own metadata.
        let env =
            { env with
                Registry =
                    { env.Registry with
                        ConstrainedBodies =
                            importedBodies
                            |> Map.fold (fun acc k v -> Map.add k v acc) env.Registry.ConstrainedBodies
                        TraitOrigins =
                            reExportedTraits
                            |> List.fold
                                (fun acc (facade, traitName, origin) ->
                                    if Map.tryFind traitName acc = Some facade then
                                        Map.add traitName origin acc
                                    else
                                        acc)
                                env.Registry.TraitOrigins } }

        // Before anything reads `main`: the entry point is generated code's
        // caller, and a type it cannot call is a diagnostic here rather than a
        // C# error in a file nobody wrote.
        Timing.phase "entry point" (fun () -> checkEntryPoint env parsedModuleDecls)

        // Which module each top-level name belongs to. Read once: both a spliced
        // trait method and a specialised constrained body have to keep meaning
        // what they meant where they were written, and both ask this the same
        // question.
        let moduleOf = moduleOfName typedAst

        let env = Timing.phase "qualify templates" (fun () -> qualifyInlineTemplates moduleOf env)

        // Before inlining, and deliberately: `spliceTemplate` is best-effort, so
        // a check after it would report on a spliced body but not on the same
        // body reached through a landing pad — the same program, different
        // errors depending on inliner luck. See the module docstring and §8.3.
        Timing.phase "must use" (fun () -> MustUse.run env.Registry typedAst)

        // Beside `MustUse` and for its reason: the program as written is what
        // the reader is owed a report about, and a monomorphised copy would be
        // reported on once per instantiation under a name nobody wrote.
        Timing.phase "exhaustiveness" (fun () -> Exhaustiveness.run env.Registry typedAst)

        // Beside them and for their reason: a hoisted form is reported on once,
        // as written, with every reason it cannot be hoisted.
        Timing.phase "hoist check" (fun () -> HoistCheck.run env.Registry env.Bindings typedAst)

        // After type checking, which is when what a name is — and whether a
        // name in `(see ...)` exists at all — can be asked; before the gate,
        // so that a doc that does not match its definition stops the build.
        //
        // Published here rather than by `Exports`, which only a library runs:
        // a program's docs are its own and go into its assembly too.
        RaiseGraph.checkedDecls.Value <- typedAst

        match List.tryLast parsedModuleDecls with
        | Some(DModule(moduleKey, mainDecls, _)) ->
            // What each function can raise: checked against the doc's
            // `(raises ...)` clauses, and published as its "Raises:" line.
            let raised =
                if docEntries.IsEmpty then Map.empty else RaiseGraph.bySourceName env.Registry typedAst

            Timing.phase "docs" (fun () -> Docs.check env (Name.text moduleKey) mainDecls docEntries raised)
            Docs.published.Value <- if codegen then Docs.publish mainDecls docEntries raised else ""
        | _ -> Docs.published.Value <- ""

        // A function that returns a kind of failure in its `Err` and raises the
        // same kind as well: the rule is that a failure a caller can rescue is
        // a value. A deprecated function is skipped: its deprecation names
        // what to use instead.
        for name, err, set, r in Timing.phase "mixed raises" (fun () -> RaiseGraph.mixedFunctions env.Registry typedAst) do
            if not (Map.containsKey (Name.ofString name) env.DeprecatedNames) then
                let types = set |> Map.toList |> List.map fst |> String.concat ", "
                let first = set |> Map.toList |> List.head |> snd
                let errName = DotNetInterop.showType err

                Diagnostics.warn
                    $"%s{name} at %s{Lexer.formatPos r} returns a failure as an Err of %s{errName}, and raises %s{types}, which that Err holds, as well: by %s{RaiseGraph.pathText first}. Return it in the Err, or rescue it in %s{name}."

        // The type-check gate. Everything from here down rewrites the checked
        // tree, and a declaration that failed to check contributed none of it:
        // `Monomorphise` reads bodies it would not find, and the placeholder
        // bindings a failure leaves behind make the declarations after it agree
        // with something nobody wrote. Neither is worth a second diagnostic,
        // and neither may reach codegen.
        if Diagnostics.hasErrors () then
            Diagnostics.report ()
            None
        else

        // `BJOLANG_NO_OPT` turns off what only makes the program faster:
        // `Monomorphise`'s copies, `TraitInline`'s optional splices, and
        // `SeqFusion` and `Simplify` entirely. The program must mean the same
        // without them, and `run_tests.py --no-opt` checks that it does.
        let optimize = isNull (System.Environment.GetEnvironmentVariable "BJOLANG_NO_OPT")

        Diagnostics.progress "=== Step 3.5: Monomorphisation ==="
        // Before trait inlining, and for the sake of it: a copy checked at a
        // concrete type has its trait calls resolved, so the inliner splices
        // them where the generic original would have dispatched through a
        // dictionary. After `MustUse`, so that a copy is not reported on twice
        // under a name nobody wrote.
        //
        // It takes the untyped declarations as well as the checked ones,
        // because the copy is generated as source. See the module docstring.
        let env, typedAst =
            Timing.phase "monomorphise" (fun () -> Monomorphise.run optimize env moduleOf letrecifiedDecls typedAst)

        // Units end here: nothing after this emits or optimizes by them.
        let typedAst = Timing.phase "erase units" (fun () -> EraseUnits.run typedAst)

        // After `Monomorphise`, so that a copy at a concrete type has its
        // drivers marked too, and before `TraitInline`, which removes the trait
        // calls that the marks are found by.
        let typedAst = Timing.phase "vector marks" (fun () -> VectorMarks.run env typedAst)

        // Before `TraitInline`, which would splice a spawned trait call into a
        // block, and after `Monomorphise`, so that its copies are split too.
        // Not an optimization: it decides what a spawn runs in the parent.
        let typedAst = Timing.phase "spawn operands" (fun () -> SpawnSplit.run typedAst)

        Diagnostics.progress "=== Step 4: Trait Inlining ==="
        // Before dictionary lowering, so that the dictionary pass sees the
        // inlined result and handles any interface-trait dispatch inside it with
        // no changes; and before loop lowering, because a `TRecur` carries an
        // index into its enclosing loop and cannot be spliced elsewhere.
        //
        // The bodies of this module's functions that take a function are
        // published first, so that a call in this module can be inlined too,
        // and so that `Exports` publishes them to importers.
        let env = Timing.phase "publish bodies" (fun () -> TraitInline.publishBodies env moduleOf letrecifiedDecls typedAst)
        let inlinedAst =
            Timing.phase "trait inline" (fun () -> TraitInline.run optimize env moduleOf typedAst)

        Diagnostics.progress "=== Step 5: Seq Fusion ==="
        // Runs after trait inlining because that is what puts a `seql` default
        // where the loop walking it can be fused with it, and before both
        // lowerings because a fused loop is still a letrec of tail calls,
        // which is what `LoopLowering` needs in order to emit it inline.
        let fusedAst =
            if not optimize then
                inlinedAst
            else
                Timing.phase "seq fusion" (fun () -> SeqFusion.run inlinedAst)

        // Before dictionary lowering, which turns a match into type tests that
        // no longer name the case they test for.
        let simplifiedAst =
            if not optimize then
                fusedAst
            else
                Timing.phase "simplify" (fun () -> Simplify.run env fusedAst)

        // Not an optimization: what `iterable-end` a stopped `seql` gets
        // depends on it. After `Simplify`, which removes the guards whose
        // flags would go unread.
        let simplifiedAst = Timing.phase "yield flags" (fun () -> Simplify.markYieldFlags simplifiedAst)

        Diagnostics.progress "=== Step 6: Dictionary Lowering ==="
        let loweredAst = Timing.phase "dictionary lowering" (fun () -> Lowering.lowerProgram env simplifiedAst)

        Diagnostics.progress "=== Step 7: Loop Lowering ==="
        let loopLoweredAst = Timing.phase "loop lowering" (fun () -> LoopLowering.lowerProgram loweredAst)

        // A `(loop ...)` is a loop by construction, but promotion is a silent
        // optimization and a desugaring bug would leave real calls behind —
        // correct, and unable to iterate deeply. Checked rather than assumed.
        Timing.phase "loop checks" (fun () -> LoopLowering.assertLoopsPromoted loopLoweredAst)

        // Only now is it known which named `let`s stayed functions, and an
        // escape out of one of those cannot be emitted.
        Timing.phase "loop checks" (fun () -> LoopLowering.checkEscapesFromFunctions loopLoweredAst)

        // After loop lowering, and for that reason: whether a yield point sits
        // inside a C# member of its own is only decided once a named `let` has
        // either become a `while` or stayed a local function. See the module
        // docstring.
        // Before `ColourCheck`, because it is what decides which copy of a
        // `defbjouble` each call means — and after loop lowering, because
        // whether a call sits somewhere it may await is the same question
        // `ColourCheck` asks and has the same answer.
        let loopLoweredAst = Timing.phase "select doubles" (fun () -> EffectGraph.selectDoubles env.Registry loopLoweredAst)

        // Before anything reads the registry's doubles: an idle copy is neither
        // emitted nor published, so importers are not copied for it.
        let loopLoweredAst, idleCopies =
            Timing.phase "prune idle copies" (fun () -> EffectGraph.pruneIdleCopies env.Registry loopLoweredAst)

        let env =
            if idleCopies.IsEmpty then
                env
            else
                { env with
                    Registry =
                        { env.Registry with
                            DoubleDefs = env.Registry.DoubleDefs |> Map.filter (fun _ copy -> not (Set.contains copy idleCopies))
                            GeneratedCopies = Set.difference env.Registry.GeneratedCopies idleCopies
                            InferredCopies = Set.difference env.Registry.InferredCopies idleCopies } }

        Timing.phase "colour check" (fun () -> ColourCheck.run env.Registry loopLoweredAst)

        // Beside `ColourCheck`: whether a span is captured or held across a
        // yield point is decided by the same lowering.
        Timing.phase "span check" (fun () -> SpanCheck.run env.Registry loopLoweredAst)

        // The constraints of .NET generics, at the types Bjolang settled on:
        // a call or a type that breaks one is found here, not by the C#
        // compiler.
        Timing.phase "constraint check" (fun () -> ClrConstraints.run env.Registry loopLoweredAst)
        Timing.phase "undecided constraints" (fun () -> ClrConstraints.checkUndecided env.Registry loopLoweredAst)

        // Beside `ColourCheck` and for the same reason: both are about what a
        // body does with the thread it is on, and both want the program as it
        // will be emitted. This one only warns — parking is legal, and the
        // point is that it is otherwise invisible.
        Timing.phase "effect lint" (fun () -> EffectGraph.lint env.Registry loopLoweredAst)

        // `bjo raises`: what each definition can raise, for the files it names.
        if RaiseGraph.reportFor.Contains(System.IO.Path.GetFullPath mainFilePath) then
            printf "%s" (RaiseGraph.report env.Registry RaiseGraph.checkedDecls.Value)

        // A module's initialiser that waits for a thread which uses the module
        // is a deadlock, because .NET stops the thread until the initialiser
        // ends. An error, not a warning: the program cannot run.
        Timing.phase "initialiser check" (fun () -> EffectGraph.checkInitialisers env.Registry loopLoweredAst)

        // After the checks, which describe the program as written: the
        // objects that spans are made from are kept alive while the spans
        // are used. See SpanCheck, "The owners of spans".
        let loopLoweredAst =
            if codegen then
                Timing.phase "span owners" (fun () -> SpanCheck.keepSpanOwners env.Registry loopLoweredAst)
            else
                loopLoweredAst

        // After inlining, which can leave a lambda as a local's value, and
        // after the checks, so that their messages describe the program as
        // written. Before the renaming below, which removes any shadowing that
        // moving a local out of a binding's value makes.
        let loopLoweredAst =
            if codegen then
                Timing.phase "local function promotion" (fun () -> LocalFunPromotion.run loopLoweredAst)
            else
                loopLoweredAst

        // Last, and a cleanup pass only: C# rejects a local that shadows an
        // enclosing one, and every pass above is free to produce that. A check
        // emits no C#.
        let uniquifiedAst =
            if codegen then
                let renamed =
                    Timing.phase "alpha rename" (fun () -> AlphaRename.uniquifyProgram Prelude.builtinNames loopLoweredAst)

                // After the renaming, so that each name is bound once and the
                // names a pass assigns are exactly the bindings it assigns.
                Timing.phase "copy propagation" (fun () -> Simplify.propagateCopies env renamed)
            else
                loopLoweredAst

        Diagnostics.progress "=== Frontend pipeline complete ==="
        // The gates above answer `None` for a program that had an error, so a
        // program arriving here with a placeholder binding in its environment is
        // one that got past them.
        Diagnostics.assertNoPoison ()
        // On the way out of every path, including this one: a compilation that
        // succeeded still has warnings to pass on, and they are collected now
        // rather than printed where they were raised.
        Timing.phase "report diagnostics" (fun () -> Diagnostics.report ())
        Some (env, uniquifiedAst, dllDeps, declaredMacros, declaredPatternMacros, declaredHashMacros, declaredClauseMacros, declaredAccMacros)
    with ex ->
        // Whatever ended the compilation joins what the phase gates already
        // collected, so that one report answers for the whole of it. A bug is
        // not a diagnostic and keeps its trace.
        if Diagnostics.isDiagnostic ex then
            Diagnostics.record (Diagnostics.ofException "frontend" None ex)
        else
            Diagnostics.reportFailure ex

        Diagnostics.report ()
        None

/// The frontend for code generation, every pass run.
let runFullFrontendPipeline (mainFilePath: string) = runFrontend true mainFilePath
