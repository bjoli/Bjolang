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

namespace Bjolang

module Lexer =
    open System

    /// A place in a source text.
    ///
    /// - `Line` counts from 1.
    /// - `Column` counts code points from 0: a character above U+FFFF is one
    ///   column, and so is `\r`. `utf16Index` converts it to an index into
    ///   the line's .NET string.
    type Position = { Line: int; Column: int }

    /// The UTF-16 index in `line` of the code point at column `col`. A column
    /// past the end of `line` adds its distance to `line.Length`.
    let utf16Index (line: string) (col: int) : int =
        let mutable i = 0
        let mutable c = 0

        while c < col && i < line.Length do
            i <- i + (if Char.IsHighSurrogate line[i] && i + 1 < line.Length && Char.IsLowSurrogate line[i + 1] then 2 else 1)
            c <- c + 1

        i + (col - c)

    /// `File` is the source the range came from. It matters because `include`
    /// splices one file's forms into another, so a line number on its own is
    /// ambiguous.
    ///
    /// `Module` is the key of the module whose code this is, which `File` does
    /// not say: an included file's code is the including module's, a macro
    /// template's code is the macro module's although its range is the call
    /// site's, and a library body read back from metadata has the `.dll` as its
    /// file. Access to an `#:opaque` type's representation is decided by it.
    /// Empty until a form is assigned to a module (`Ast.stampModule`).
    type Range =
        { Start: Position
          End: Position
          File: string
          Module: string }

    let private fileLabel (file: string) =
        if String.IsNullOrEmpty file then "<unknown>" else IO.Path.GetFileName file

    /// The range behind each location that `formatPos` wrote, by the text it
    /// wrote. A message holds a location as text, which has the file's name
    /// and where the range starts. An editor needs the file's path and where
    /// the range ends, and reads them here (`writtenRange`).
    ///
    /// - Two ranges with one text: the one written last is kept. A message is
    ///   made just before it is raised, so that is the range of the message.
    /// - `forgetWritten` empties it. It also empties itself at 20000
    ///   locations, so that a process that compiles many files does not keep
    ///   them all.
    let private written = Compilation.PerDictionary<string, Range>()

    /// A location for a diagnostic, as `file.bjo:12:5`: the line, and the
    /// column counted from 1, as editors and Emacs' compilation mode read it.
    /// A `Range` counts columns from 0.
    let formatPos (r: Range) =
        let text = $"%s{fileLabel r.File}:%d{r.Start.Line}:%d{r.Start.Column + 1}"

        lock written (fun () ->
            if written.Count >= 20000 then
                written.Clear()

            written[text] <- r)

        text

    /// The range that `formatPos` wrote as `text`, `file.bjo:12:5`, since the
    /// last `forgetWritten`. `None` for a location that another function
    /// wrote, such as `formatAt`.
    let writtenRange (text: string) : Range option =
        lock written (fun () ->
            match written.TryGetValue text with
            | true, r -> Some r
            | _ -> None)

    /// Forgets the ranges of `writtenRange`.
    let forgetWritten () = lock written (fun () -> written.Clear())

    /// The same, inside the tokenizer, where there is no `Range` to hand yet.
    /// `col` counts from 0, as a `Range` does.
    let formatAt (file: string) (line: int) (col: int) = $"%s{fileLabel file}:%d{line}:%d{col + 1}"

    type Token =
        | Hash
        | Quote
        | LParen
        | RParen
        | LBracket
        | RBracket
        | LBrace
        | RBrace
        | Comma
        /// `,@` — unquote-splicing, inside a `#'` template. A token of its own
        /// because `,@x` would otherwise lex as `Comma` followed by a symbol
        /// literally named `@x`.
        | CommaAt
        /// `#'` — syntax-quote. Distinct from `Quote` because the two build
        /// different things: `'(a b)` is a homogeneous list literal and
        /// `#'(a b)` is a `Syntax` tree. Deciding between them by whether the
        /// enclosing form is a `def/macro` would make the meaning of a helper
        /// function's quote depend on which file it sits in.
        | SynQuote
        | Colon
        | Dot
        | Spread
        | StringLit of string
        /// A Unicode scalar value, not a UTF-16 code unit.
        ///
        /// `BjoChar` is a 32-bit codepoint, so this cannot be a C# `char`: an
        /// astral character written literally in source arrives as a surrogate
        /// pair and has to be recombined into the one codepoint it stands for.
        | CharLit of int
        /// `#t` and `#f`.
        ///
        /// A token of its own rather than a symbol, because a binder position
        /// matches a symbol: spelled `Symbol "#t"` a boolean could be bound,
        /// and `(let ((#t 1)) ...)` was accepted.
        | BoolLit of bool
        /// A name the reader itself wrote, which the parser turns into an
        /// `EResolved` rather than an ordinary reference.
        ///
        /// String interpolation expands to tokens rather than to a syntax tree
        /// — that is what makes it a *reader* feature — so it has no node to
        /// emit and needs a token to say "this `str` or `displayed` is mine".
        ///
        /// No spelling reads as one, so a program cannot write what would
        /// capture it. A macro's input or template may contain one; it crosses
        /// into `Syntax` as an `SSym` with the `Resolved` origin and comes back
        /// as this token.
        | ResolvedSymbol of string
        | NumberLit of string
        | Keyword of string
        | Symbol of string
        | TypeVar of string
        | QuotedSymbol of string

    type LexedToken = { Token: Token; Range: Range }

    /// The escape whose backslash is at `i` of `s`, which has a character
    /// after it: the text it stands for, and the index just past it.
    ///
    /// - `\n`, `\t`, `\r`, `\"` and `\\`.
    /// - `\$`, in an interpolated string only (`allowDollar`): `$` is special
    ///   only where a hole can open.
    /// - `\u{H}`: the character of 1 to 6 hex digits, a Unicode scalar value.
    /// - Raises for any other escape. `at ()` is the backslash's position.
    ///
    /// One reader for both string syntaxes, so that they cannot drift apart.
    /// A line continuation is not an escape: the callers handle it first.
    /// `read-escape!` in lib/text/bjodat-core.bjo reads the same escapes, and
    /// TestFiles/381_bjodat_reader_edges.bjo reads strings with both.
    let private readEscape (s: string) (i: int) (allowDollar: bool) (at: unit -> string) : string * int =
        let fail (what: string) : 'a = failwith $"Syntax error at %s{at ()}: %s{what}"

        match s[i + 1] with
        | 'n' -> "\n", i + 2
        | 't' -> "\t", i + 2
        | 'r' -> "\r", i + 2
        | '"' -> "\"", i + 2
        | '\\' -> "\\", i + 2
        | '$' when allowDollar -> "$", i + 2
        | 'u' ->
            let shape =
                "\\u is written \\u{...}, with 1 to 6 hex digits between the braces, as in \\u{E9} or \\u{1F600}."

            let first = i + 3

            if first >= s.Length || s[i + 2] <> '{' then
                fail shape

            let mutable j = first

            while j < s.Length && j - first <= 6 && Char.IsAsciiHexDigit s[j] do
                j <- j + 1

            let digits = s.Substring(first, j - first)

            if digits.Length = 0 || digits.Length > 6 || j >= s.Length || s[j] <> '}' then
                fail shape

            let value = Convert.ToInt32(digits, 16)

            if value > 0x10FFFF || (value >= 0xD800 && value <= 0xDFFF) then
                fail
                    $"\\u{{%s{digits}}} is not a Unicode scalar value. A surrogate, D800 to DFFF, is half of a UTF-16 pair, and nothing is above 10FFFF."

            Char.ConvertFromUtf32 value, j + 1
        | '$' -> fail "\\$ escapes nothing in a plain string: $ opens a hole only in #\"...\". Write the $ alone."
        | c when Char.IsWhiteSpace c ->
            fail
                "a backslash before a space is an escape only at the end of a line, where it continues the string on the next. For a backslash, write \\\\."
        | _ ->
            let written = Globalization.StringInfo.GetNextTextElement(s, i + 1)

            fail
                $"\\%s{written} is not an escape. A string's escapes are \\n, \\t, \\r, \\\", \\\\ and \\u{{...}}, and \\$ in #\"...\". For a backslash, write \\\\, or write the text as a raw string, \"\"\"...\"\"\"."

    /// A line continuation: a backslash at `i` that ends its line, perhaps
    /// with spaces or tabs between it and the line break. It stands for
    /// nothing, and neither does the next line's indentation up to `textCol`,
    /// the column the string's text starts at on the line it opens on, which
    /// is where a continued line is written to line up with it. Indentation
    /// beyond that column is kept, as spaces of the text:
    ///
    ///     (f "one \
    ///         two")      ; "one two"
    ///
    /// The index just past what the continuation stands for, or `None` when
    /// the backslash at `i` is not one.
    let private continuationEnd (s: string) (i: int) (textCol: int) : int option =
        let mutable k = i + 1
        while k < s.Length && (s[k] = ' ' || s[k] = '\t') do
            k <- k + 1

        let afterBreak =
            if k < s.Length && s[k] = '\n' then Some(k + 1)
            elif k + 1 < s.Length && s[k] = '\r' && s[k + 1] = '\n' then Some(k + 2)
            else None

        afterBreak
        |> Option.map (fun start ->
            let mutable j = start
            while j < s.Length && j - start < textCol && (s[j] = ' ' || s[j] = '\t') do
                j <- j + 1
            j)

    /// Decode the escapes in a string literal's body, left to right.
    ///
    /// One pass, and that is the whole point. This was a chain of `Replace`
    /// calls, which is order-dependent: `\n` was substituted before `\\` was, so
    /// an escaped backslash could not protect the character after it and
    /// `"\\n"` came out as a backslash followed by a newline. A literal
    /// backslash before an `n`, a `t` or a quote was unwritable.
    ///
    /// `at k` is the position of the character at `k` of `raw`, for an error.
    let private unescapeString (raw: string) (textCol: int) (at: int -> string) : string =
        let sb = Text.StringBuilder(raw.Length)
        let mutable i = 0

        while i < raw.Length do
            if raw[i] = '\\' && i + 1 < raw.Length then
                match continuationEnd raw i textCol with
                | Some past -> i <- past
                | None ->
                    let k = i
                    let text, past = readEscape raw k false (fun () -> at k)
                    sb.Append(text) |> ignore
                    i <- past
            else
                sb.Append(raw[i]) |> ignore
                i <- i + 1

        sb.ToString()

    /// A raw string, `"""..."""`, starting at `start`: its text, and the index
    /// just past its closing quotes.
    ///
    /// Three or more quotes open it and the same number close it, and nothing
    /// in it is an escape. On one line, the text is what lies between the
    /// quotes. Over several lines, the opening quotes end their line, the
    /// closing ones stand on a line of their own, and the whitespace before
    /// the closing ones is the margin: it is removed from every line, and a
    /// line with text that does not begin with it is refused. Lines are joined
    /// with `\n` whatever the file used. Docs/Syntax.org describes it, and
    /// `read-raw-text` in lib/text/bjodat-core.bjo reads the same syntax and
    /// must agree with this.
    let private readRawString (file: string) (input: string) (start: int) (line: int) (col: int) : string * int =
        let length = input.Length

        let posOf (i: int) =
            let mutable l = line
            let mutable c = col

            for k = start to i - 1 do
                if input[k] = '\n' then
                    l <- l + 1
                    c <- 0
                elif not (Char.IsLowSurrogate input[k]) then
                    c <- c + 1

            formatAt file l c

        let quotesAt (i: int) =
            let mutable k = i
            while k < length && input[k] = '"' do
                k <- k + 1
            k - i

        // A line break is `\n`, or `\r\n`.
        let breakAt (i: int) =
            i < length && (input[i] = '\n' || (input[i] = '\r' && i + 1 < length && input[i + 1] = '\n'))

        let afterBreak (i: int) = if input[i] = '\r' then i + 2 else i + 1

        let n = quotesAt start
        let delimiter = String('"', n)
        let opened = start + n

        let tooMany (i: int) (k: int) =
            failwithf
                $"A raw string opened with %d{n} quotes has %d{k} in a row at %s{posOf i}. Open and close it with more quotes than it holds in a row."

        let mutable afterOpening = opened
        while afterOpening < length && (input[afterOpening] = ' ' || input[afterOpening] = '\t') do
            afterOpening <- afterOpening + 1

        if afterOpening >= length then
            failwithf $"Unterminated raw string at %s{formatAt file line col}"

        if not (breakAt afterOpening) then
            // One line: the text runs to the closing quotes.
            let sb = Text.StringBuilder()
            let mutable p = opened
            let mutable result = None

            while result.IsNone do
                if p >= length then
                    failwithf $"Unterminated raw string at %s{formatAt file line col}"
                elif breakAt p then
                    failwithf
                        $"The raw string at %s{formatAt file line col} begins on the line of its opening quotes, so it ends on that line, and it does not. A raw string over several lines begins on the line after its opening %s{delimiter}."
                elif input[p] = '"' then
                    let k = quotesAt p
                    if k = n then result <- Some(sb.ToString(), p + k)
                    elif k > n then tooMany p k
                    else
                        sb.Append('"', k) |> ignore
                        p <- p + k
                else
                    sb.Append(input[p]) |> ignore
                    p <- p + 1

            result.Value
        else
            // Several lines, up to the one holding only the closing quotes.
            let lines = ResizeArray<int * string>()
            let mutable p = afterBreak afterOpening
            let mutable closing = None

            while closing.IsNone do
                if p >= length then
                    failwithf $"Unterminated raw string at %s{formatAt file line col}: it closes with %s{delimiter} on a line of its own."

                let lineStart = p
                let mutable w = p
                while w < length && (input[w] = ' ' || input[w] = '\t') do
                    w <- w + 1

                let lead = quotesAt w

                if lead = n then
                    closing <- Some(input.Substring(lineStart, w - lineStart), w + n)
                elif lead > n then
                    tooMany w lead
                else
                    let mutable e = w + lead
                    while e < length && not (breakAt e) do
                        if input[e] = '"' then
                            let k = quotesAt e
                            if k > n then tooMany e k
                            elif k = n then
                                failwithf
                                    $"The raw string at %s{formatAt file line col} has %s{delimiter} inside a line at %s{posOf e}. It closes only on a line of its own; for %s{delimiter} in the text, open and close it with more quotes."
                            e <- e + k
                        else
                            e <- e + 1

                    if e >= length then
                        failwithf $"Unterminated raw string at %s{formatAt file line col}: it closes with %s{delimiter} on a line of its own."

                    lines.Add(lineStart, input.Substring(lineStart, e - lineStart))
                    p <- afterBreak e

            let margin, past = closing.Value

            let text =
                lines
                |> Seq.map (fun (at, s) ->
                    if s.StartsWith(margin, StringComparison.Ordinal) then
                        s.Substring(margin.Length)
                    elif s |> Seq.forall (fun c -> c = ' ' || c = '\t') then
                        ""
                    else
                        failwithf
                            $"A line of the raw string at %s{formatAt file line col} does not begin with its margin, at %s{posOf at}. The whitespace before the closing %s{delimiter} is removed from every line, so every line with text in it begins with that whitespace.")
                |> String.concat "\n"

            text, past

    /// One piece of a `#"..."` string: literal text, or the source of a
    /// `${ ... }` hole together with where it starts in the enclosing file.
    ///
    /// The hole is kept as *source* rather than tokenized on the spot because
    /// tokenizing it is a recursive call to the whole reader — which is what
    /// makes a hole an arbitrary expression, nested interpolations included.
    type private InterpSegment =
        | InterpText of string
        | InterpHole of string * int * int

    /// Whether a character may appear inside a symbol.
    ///
    /// At module level because an import prefix has to be checkable against the
    /// same answer the tokenizer would give: a prefix that does not lex as part
    /// of a symbol produces a name nothing can write.
    let isSymbolChar c =
        not (Char.IsWhiteSpace c)
        && not (List.contains c [ '('; ')'; '['; ']'; '{'; '}'; ','; ':'; '"'; ';'; '\'' ])

    /// The number at the start of a quantity literal: `9.81`, `-2`, `1e-3`,
    /// `1|3`, `.5`. `quantity-number` in lib/std/read.bjo is the same pattern.
    let private quantityNumber =
        System.Text.RegularExpressions.Regex(@"^-?(\d+(\.\d*)?|\.\d+)([eE][-+]?\d+)?(\|\d+)?")

    /// What a number literal may be spelled as: the shapes and suffixes
    /// `TypedAST.NumericLiteral` reads. `number-spelling` in lib/std/read.bjo
    /// is the same pattern.
    ///
    /// Hexadecimal, octal and binary digits take only the `u` and `l` suffixes, since
    /// the others are hex digits. A real has a digit after its point, and an
    /// exponent may have a sign, `1e-3` or `1e+3`. A real takes `d` for a
    /// double and `M` for a decimal; an integer also takes `I` for a bigint.
    let private numberSpelling =
        System.Text.RegularExpressions.Regex(
            "^-?(?:"
            + "0[xX][0-9a-fA-F]+(?:[uU][lL]?|[lL])?"
            + "|0[bB][01]+(?:[uU][lL]?|[lL])?"
            + "|0[oO][0-7]+(?:[uU][lL]?|[lL])?"
            + "|[0-9]+(?:uy|us|[uU][lL]?|s|[lL]|[dD]|[mM]|I)?"
            + "|[0-9]+(?:\\.[0-9]+(?:[eE][-+]?[0-9]+)?|[eE][-+]?[0-9]+)[dDmM]?"
            + ")$",
            System.Text.RegularExpressions.RegexOptions.Compiled
        )

    /// An octal literal, `0o755` or `-0o17L`, as decimal text with its sign and
    /// suffix: `493`, `-15L`. C# has no octal literal, so nothing after the
    /// lexer sees one. Any other text is returned as it is.
    let private octalToDecimal (text: string) : string =
        let negative = text.StartsWith "-"
        let bare = if negative then text.Substring 1 else text

        if bare.Length > 2 && bare[0] = '0' && (bare[1] = 'o' || bare[1] = 'O') then
            let mutable i = 2
            let mutable v = System.Numerics.BigInteger.Zero

            while i < bare.Length && bare[i] >= '0' && bare[i] <= '7' do
                v <- v * System.Numerics.BigInteger 8 + System.Numerics.BigInteger(int bare[i] - int '0')
                i <- i + 1

            (if negative then "-" else "") + v.ToString() + bare.Substring i
        else
            text

    /// The tokens of `input`, whose first character is at line `startLine` and
    /// column `startCol`. A `${...}` hole is read from the line and column it
    /// is at, so that its tokens and its errors have the positions of the file,
    /// and a string in it lines its continuations up with the right column.
    let rec private tokenizeFrom (file: string) (input: string) (startLine: int) (startCol: int) : LexedToken list =
        let length = input.Length

        let rec following charList pos =
            if List.isEmpty charList then
                true
            elif pos >= String.length input then
                false
            elif (List.head charList) = input[pos] then
                following (List.tail charList) (pos + 1)
            else
                false


        let rec readSymbol p =
            if p < length && isSymbolChar input[p] then
                readSymbol (p + 1)
            else
                p

        // The line and column after `text`, which starts at `startLine` and
        // `startCol`. A low surrogate adds no column.
        let advance (text: string) startLine startCol =
            let mutable l = startLine
            let mutable c = startCol

            for i = 0 to text.Length - 1 do
                if text[i] = '\n' then
                    l <- l + 1
                    c <- 0
                elif not (Char.IsLowSurrogate text[i]) then
                    c <- c + 1

            l, c

        let rec loop pos line col tokens =
            if pos >= length then
                // A written name of the shape `Gensym.fresh` makes is one it
                // must not make again: see `Gensym.reserve`.
                for t in tokens do
                    match t.Token with
                    | Symbol s -> Gensym.reserve s
                    | _ -> ()

                List.rev tokens
            else
                let c = input[pos]

                // Helper to emit a token and automatically calculate its range
                let emit t len =
                    let text = input.Substring(pos, len)
                    let endLine, endCol = advance text line col

                    let range =
                        { Start = { Line = line; Column = col }
                          End = { Line = endLine; Column = endCol }
                          File = file
                          Module = "" }

                    loop (pos + len) endLine endCol ({ Token = t; Range = range } :: tokens)




                match c with
                // Whitespace tracking
                | '\n' -> loop (pos + 1) (line + 1) 0 tokens
                | _ when Char.IsWhiteSpace c -> loop (pos + 1) line (col + 1) tokens

                // Comments
                | ';' ->
                    let rec skipLine p =
                        if p >= length || input[p] = '\n' then
                            p
                        else
                            skipLine (p + 1)

                    let nextPos = skipLine pos
                    let len = nextPos - pos
                    let text = input.Substring(pos, len)
                    let endLine, endCol = advance text line col
                    loop nextPos endLine endCol tokens


                // `<9.81 m/s^2>`: a quantity literal, read as
                // `(quantity "9.81" "m/s^2")`. `<` followed by a digit, or by
                // `.` or `-` and a digit; `(< 1 2)` and `<=` are untouched.
                | '<' when
                    pos + 1 < length
                    && (Char.IsDigit(input, pos + 1)
                        || ((input[pos + 1] = '.' || input[pos + 1] = '-')
                            && pos + 2 < length
                            && Char.IsDigit(input, pos + 2)))
                    ->
                    let close = input.IndexOf('>', pos + 1)
                    let lineEnd = input.IndexOf('\n', pos + 1)

                    if close < 0 || (lineEnd >= 0 && lineEnd < close) then
                        failwithf
                            $"Syntax error at %s{formatAt file line col}: a quantity literal starting with '<' has no '>' on its line. Write it as <9.81 m/s^2>; a comparison is (< a b), with a space."

                    let body = input.Substring(pos + 1, close - pos - 1)
                    let number = (quantityNumber.Match body).Value
                    let unitText = body.Substring(number.Length).Trim()
                    let len = close + 1 - pos
                    let text = input.Substring(pos, len)
                    let endLine, endCol = advance text line col

                    let range =
                        { Start = { Line = line; Column = col }
                          End = { Line = endLine; Column = endCol }
                          File = file
                          Module = "" }

                    let token t = { Token = t; Range = range }

                    loop
                        (pos + len)
                        endLine
                        endCol
                        (token RParen
                         :: token (StringLit unitText)
                         :: token (StringLit number)
                         :: token (Symbol "quantity")
                         :: token LParen
                         :: tokens)

                // Delimiters
                | '(' -> emit LParen 1
                | ')' -> emit RParen 1
                | '[' -> emit LBracket 1
                | ']' -> emit RBracket 1
                // Braces open a comprehension. They are delimiters rather than
                // symbol characters, which is a change: `{listing` would
                // otherwise lex as one symbol. Nothing in the language used a
                // brace before this.
                | '{' -> emit LBrace 1
                | '}' -> emit RBrace 1
                | ',' when pos + 1 < length && input[pos + 1] = '@' -> emit CommaAt 2
                | ',' -> emit Comma 1
                // There are two types of keywords right now...
                | ':' when pos + 1 < length && isSymbolChar input[pos + 1] ->
                    let nextPos = readSymbol (pos + 1)
                    let len = nextPos - pos
                    emit (Keyword(input.Substring(pos + 1, len - 1))) len
                | ':' -> emit Colon 1

                // Spread Operator
                | '.' when pos + 2 < length && input[pos + 1] = '.' && input[pos + 2] = '.' -> emit Spread 3

                // A dot *joined* to what follows it is part of a symbol, not a
                // separator: `.Write` and `.-Length` are the names of an
                // instance method and a property, and they have to survive as
                // single symbols. `Pipeline.read` turns any form containing a
                // bare `Dot` into a tuple, so lexing `(.Write w "x")` as
                // `Dot Symbol Symbol String` did not fail — it silently read
                // the call as `(Tuple Write w "x")`.
                //
                // A dotted pair still writes its dot with space around it, so
                // `(a . b)` is unaffected.
                | '.' when pos + 1 < length && isSymbolChar input[pos + 1] ->
                    let nextPos = readSymbol (pos + 1)
                    let len = nextPos - pos
                    emit (Symbol(input.Substring(pos, len))) len

                | '.' -> emit Dot 1

                // Strings
                | '"' when following [ '"'; '"'; '"' ] pos ->
                    let text, nextPos = readRawString file input pos line col
                    emit (StringLit text) (nextPos - pos)

                | '"' ->
                    let rec readString p =
                        if p >= length then
                            failwithf $"Unterminated string at %s{formatAt file line col}"
                        elif input[p] = '"' then
                            p + 1
                        elif input[p] = '\\' && p + 1 < length then
                            readString (p + 2)
                        else
                            readString (p + 1)

                    let nextPos = readString (pos + 1)
                    let len = nextPos - pos
                    let rawStr = input.Substring(pos + 1, len - 2)

                    let escapeAt (k: int) =
                        let l, c = advance (input.Substring(pos, k + 1)) line col
                        formatAt file l c

                    let unescaped = unescapeString rawStr (col + 1) escapeAt

                    let text = input.Substring(pos, len)
                    let endLine, endCol = advance text line col

                    let range =
                        { Start = { Line = line; Column = col }
                          End = { Line = endLine; Column = endCol }
                          File = file
                          Module = "" }

                    loop
                        nextPos
                        endLine
                        endCol
                        ({ Token = StringLit unescaped
                           Range = range }
                         :: tokens)

                // Type variables use % prefix: %a, %b, etc.
                | '%' when pos + 1 < length && isSymbolChar input[pos + 1] ->
                    let nextPos = readSymbol (pos + 1)
                    let len = nextPos - pos
                    let varName = input.Substring(pos + 1, len - 1)
                    emit (QuotedSymbol varName) len

                // Quote: '(1 2 3) for list literals, 'symbol for quoted symbols
                | '\'' ->
                    if pos + 1 < length && input[pos + 1] = '(' then
                        // Standalone quote before a paren — the S-expression reader handles the rest
                        emit Quote 1
                    elif pos + 1 < length && isSymbolChar input[pos + 1] then
                        // Quoted symbol: 'foo
                        let nextPos = readSymbol (pos + 1)
                        let len = nextPos - pos
                        let varName = input.Substring(pos + 1, len - 1)
                        emit (QuotedSymbol varName) len
                    else
                        emit Quote 1
                // Numbers
                | _ when Char.IsDigit(input, pos) || (c = '-' && pos + 1 < length && Char.IsDigit(input, pos + 1)) ->
                    let rec readNumber p =
                        if
                            p < length
                            && (Char.IsLetterOrDigit(input, p)
                                || input[p] = '.'
                                || input[p] = '-'
                                // An exponent's sign, `1e+3`, and no other `+`.
                                || (input[p] = '+' && (input[p - 1] = 'e' || input[p - 1] = 'E')))
                        then
                            // A letter above U+FFFF is a surrogate pair.
                            readNumber (if Char.IsHighSurrogate input[p] then p + 2 else p + 1)
                        else
                            p

                    let nextPos = readNumber pos
                    let len = nextPos - pos
                    let text = input.Substring(pos, len)

                    // The run takes letters, digits, `.` and `-` so that suffixes,
                    // hex digits and an exponent's sign are part of it, which also
                    // lets in runs that are no number, such as `3-1` or `5abc`.
                    // Their digits are what C# is given.
                    if not (numberSpelling.IsMatch text) then
                        failwithf
                            $"Syntax error at %s{formatAt file line col}: '%s{text}' is not a number. A number is digits, with a fraction and an exponent if it is a real, as in 1.5 or 2e-3, or 0x, 0o or 0b and hex, octal or binary digits, and one of the type suffixes. Separate it from what follows with a space."

                    emit (NumberLit(octalToDecimal text)) len

                // Hashtag prefixes (#:, #\, #(, #[, etc.)
                | '#' when pos + 1 < length ->
                    match input[pos + 1] with
                    | '(' -> emit Hash 1
                    | '[' -> emit Hash 1

                    | '"' when following [ '"'; '"'; '"' ] (pos + 1) ->
                        failwithf
                            $"An interpolated string cannot be a raw one, at %s{formatAt file line col}. Write the raw string, and join the values to it with str."

                    // `#"a ${x} b"` — an interpolated string. The reader
                    // expands it; `readInterpolatedString` below says what it
                    // expands to and why.
                    | '"' ->
                        let expansion, nextPos, nextLine, nextCol =
                            readInterpolatedString file input pos line col

                        loop nextPos nextLine nextCol (List.rev expansion @ tokens)

                    | '\'' -> emit SynQuote 2
                    | ':' -> // Keywords (#:keyword)
                        let nextPos = readSymbol (pos + 2)
                        let len = nextPos - pos
                        emit (Keyword(input.Substring(pos + 2, len - 2))) len

                    | '\\' -> // Scheme character literals (#\c, #\space, #\x41)
                        let rec readCharLiteral p =
                            if p < length && isSymbolChar input[p] then
                                readCharLiteral (p + 1)
                            else
                                p

                        let nameEnd = readCharLiteral (pos + 2)

                        // A surrogate pair is *one* character spelled with two
                        // UTF-16 units, and it has to be recognised before the
                        // name rule below: both halves pass `isSymbolChar`, so
                        // an emoji would otherwise be read as a two-character
                        // name and rejected.
                        let isAstral =
                            pos + 3 < length
                            && Char.IsHighSurrogate input[pos + 2]
                            && Char.IsLowSurrogate input[pos + 3]

                        // A name is only a name if it is longer than one
                        // character. Otherwise the literal is whatever single
                        // character follows the backslash — including one that
                        // is not a symbol character at all, so `#\(`, `#\;` and
                        // `#\ ` all lex, as R7RS requires. Reading the name run
                        // first and falling back is what lets both spellings
                        // share one rule.
                        if isAstral then
                            emit (CharLit(Char.ConvertToUtf32(input[pos + 2], input[pos + 3]))) 4
                        elif nameEnd - (pos + 2) > 1 then
                            let name = input.Substring(pos + 2, nameEnd - (pos + 2))
                            let len = nameEnd - pos

                            let codepoint =
                                match name.ToLowerInvariant() with
                                | "space" -> 0x20
                                | "newline" | "linefeed" -> 0x0A
                                | "tab" -> 0x09
                                | "return" -> 0x0D
                                | "null" | "nul" -> 0x00
                                | "alarm" -> 0x07
                                | "backspace" -> 0x08
                                | "delete" | "rubout" -> 0x7F
                                | "escape" | "esc" -> 0x1B
                                | hex when hex.StartsWith "x" && hex.Length > 1 ->
                                    match System.Int32.TryParse(
                                              hex.Substring 1,
                                              Globalization.NumberStyles.HexNumber,
                                              Globalization.CultureInfo.InvariantCulture) with
                                    | true, value when
                                        value >= 0 && value <= 0x10FFFF && not (value >= 0xD800 && value <= 0xDFFF)
                                        ->
                                        value
                                    | _ ->
                                        failwithf
                                            $"Invalid character literal #\\%s{name} at %s{formatAt file line col}: not a Unicode scalar value."
                                | _ ->
                                    failwithf
                                        $"Unknown character name #\\%s{name} at %s{formatAt file line col}."

                            emit (CharLit codepoint) len
                        elif pos + 2 < length then
                            emit (CharLit(int input[pos + 2])) 3
                        else
                            failwithf $"Unterminated character literal at %s{formatAt file line col}."

                    // `#` introduces a reader form; it is not a name character.
                    // What can follow it here is one of the two booleans, or
                    // a hash macro's name — `#map(`, `#fl[` — which is a name
                    // only when the bracket comes right after it. The reader
                    // consumes the two together. `#t(` and `#f(` are booleans
                    // first, so `t` and `f` are not names a hash macro can
                    // take.
                    //
                    // Anything else used to be read as a symbol and became an
                    // ordinary identifier. Bjolang accepted it all the way
                    // through and C# refused it, because `#` there begins a
                    // preprocessor directive — so `(def #banana 5)` was a
                    // CS1040 about a generated file.
                    | _ ->
                        let nextPos = readSymbol pos
                        let len = nextPos - pos
                        let text = input.Substring(pos, len)

                        let bracketFollows =
                            nextPos < length && (input[nextPos] = '(' || input[nextPos] = '[')

                        match text with
                        | "#t" -> emit (BoolLit true) len
                        | "#f" -> emit (BoolLit false) len
                        | _ when len > 1 && bracketFollows -> emit (Symbol text) len
                        | _ ->
                            failwithf
                                $"Unknown reader syntax '%s{text}' at %s{formatAt file line col}. '#' begins a reader form — #t, #f, #\\c, #:keyword, #'template, #(...), #[...], #name(...) or #\"...\" — and is not part of a name."
                | '#' -> emit Hash 1

                // Symbols
                | _ ->
                    let nextPos = readSymbol pos
                    let len = nextPos - pos
                    emit (Symbol(input.Substring(pos, len))) len

        loop 0 startLine startCol []

    /// Reads `#"a ${x} b"` and returns the tokens it stands for, followed by
    /// the position just past its closing quote.
    ///
    /// The expansion is `(str "a " (displayed x) " b")`. Doing it in the reader is
    /// what a reader macro is, and it is what makes the feature cost nothing
    /// anywhere else: there is no new token for the parser, no new node for
    /// inference, nothing for the emitter, and a `#"..."` inside a macro
    /// template is a template of the expansion without anyone arranging for it.
    ///
    /// `displayed` around every hole is what lets the parts have different types. A
    /// `#:rest` parameter has one element type, so `str` can only be variadic
    /// over `string`, and each part has to be converted while it still has a
    /// type of its own. It is the trait, so a type with an impl of its own is
    /// formatted by that impl.
    ///
    /// A function of its own rather than an arm of the tokenizer's loop, which
    /// is only about size: a hole is delimited by brace *depth* rather than by
    /// a token, so this is a cursor and a `while` where everything around it is
    /// a fold over tokens.
    ///
    /// Mutually recursive with the reader, which is what makes a hole an
    /// arbitrary expression — nested interpolations included.
    and private readInterpolatedString
        (file: string)
        (input: string)
        (pos: int)
        (line: int)
        (col: int)
        : LexedToken list * int * int * int =

        let length = input.Length
        let segments = ResizeArray<InterpSegment>()
        let literal = Text.StringBuilder()

        let mutable p = pos + 2
        let mutable l = line
        let mutable c = col + 2
        let mutable closed = false

        let step (ch: char) =
            if ch = '\n' then
                l <- l + 1
                c <- 0
            elif not (Char.IsLowSurrogate ch) then
                c <- c + 1

            p <- p + 1

        let flush () =
            if literal.Length > 0 then
                segments.Add(InterpText(literal.ToString()))
                literal.Clear() |> ignore

        while not closed do
            if p >= length then
                failwithf $"Unterminated interpolated string at %s{formatAt file line col}"

            match input[p] with
            | '"' ->
                step '"'
                closed <- true

            // `\$` is how a dollar that opens nothing is written. Everything
            // else escapes as it does in an ordinary string, a line
            // continuation included, lined up with the text after `#"`.
            | '\\' when p + 1 < length ->
                match continuationEnd input p (col + 2) with
                | Some past ->
                    while p < past do
                        step input[p]
                | None ->
                    let escLine, escCol = l, c
                    let text, past = readEscape input p true (fun () -> formatAt file escLine escCol)
                    literal.Append(text) |> ignore

                    while p < past do
                        step input[p]

            | '$' when p + 1 < length && input[p + 1] = '{' ->
                flush ()
                step '$'
                step '{'

                let holeStart = p
                let holeLine = l
                let holeCol = c
                let mutable depth = 1

                while depth > 0 do
                    if p >= length then
                        failwithf $"Unterminated ${{ ... }} in the interpolated string at %s{formatAt file line col}"

                    match input[p] with
                    // A brace inside a nested string literal is not a brace of
                    // the hole, so the string is skipped whole. Without this,
                    // `${(f "}")}` ends in the wrong place.
                    | '"' when p + 2 < length && input[p + 1] = '"' && input[p + 2] = '"' ->
                        let _, past = readRawString file input p l c
                        while p < past do
                            step input[p]

                    | '"' ->
                        step '"'
                        let mutable inString = true

                        while inString do
                            if p >= length then
                                failwithf
                                    $"Unterminated string inside ${{ ... }} at %s{formatAt file holeLine holeCol}"
                            elif input[p] = '\\' && p + 1 < length then
                                let a = input[p]
                                let b = input[p + 1]
                                step a
                                step b
                            elif input[p] = '"' then
                                step '"'
                                inString <- false
                            else
                                step input[p]

                    // And neither is one written as a character literal: `#\{`
                    // is a value, not a nesting.
                    | '#' when p + 2 < length && input[p + 1] = '\\' ->
                        step '#'
                        step '\\'
                        step input[p]

                    | '{' ->
                        depth <- depth + 1
                        step '{'
                    | '}' ->
                        depth <- depth - 1
                        step '}'
                    | ch -> step ch

                // `p` is one past the closing brace, which is therefore at
                // `p - 1`.
                segments.Add(InterpHole(input.Substring(holeStart, p - 1 - holeStart), holeLine, holeCol))

            | ch ->
                literal.Append ch |> ignore
                step ch

        flush ()

        let range =
            { Start = { Line = line; Column = col }
              End = { Line = l; Column = c }
              File = file
              Module = "" }

        // The synthesized tokens all carry the whole form's range: `str` and
        // `displayed` were written by nobody, and the nearest true thing to say
        // about where they are is "here". A hole's own tokens keep their real
        // positions, so a type error inside one is reported against the source
        // that caused it.
        let mk t = { Token = t; Range = range }

        let parts =
            segments
            |> Seq.map (fun segment ->
                match segment with
                | InterpText text -> [ mk (StringLit text) ]
                | InterpHole(source, hl, hc) ->
                    let inner = tokenizeFrom file source hl hc

                    if inner.IsEmpty then
                        failwithf
                            $"Empty ${{}} in the interpolated string at %s{formatAt file hl hc}: there is nothing to interpolate."

                    [ mk LParen; mk (ResolvedSymbol "displayed") ] @ inner @ [ mk RParen ])
            |> List.ofSeq

        // One part is already a string, and no parts is the empty one. Neither
        // is a special case in the language — both are what `(str ...)` of them
        // would produce — so this is only about not emitting a call with
        // nothing to concatenate.
        //
        // `str` is resolved for the reason `displayed` is: a local of that name
        // must not capture what the reader wrote.
        let expansion =
            match parts with
            | [] -> [ mk (StringLit "") ]
            | [ single ] -> single
            | many -> [ mk LParen; mk (ResolvedSymbol "str") ] @ List.concat many @ [ mk RParen ]

        expansion, p, l, c

    /// The tokens of a file's text, or of any text read as one.
    let tokenize (file: string) (input: string) : LexedToken list = tokenizeFrom file input 1 0

    /// Tokenizes the text of a real source file, and records every identifier
    /// in it as user-written for that file (`Gensym.isUserWritten`).
    ///
    /// Use this only for source the user wrote. Text the compiler produced,
    /// such as module metadata, goes through `tokenize`.
    let tokenizeSource (file: string) (input: string) : LexedToken list =
        let tokens = tokenize file input

        for t in tokens do
            match t.Token with
            | Symbol s -> Gensym.noteUserWritten t.Range.File s
            | _ -> ()

        tokens

    /// `A::b` as one symbol, for text the compiler wrote: a qualified binding
    /// (`Naming.qualifiedBinding`) in a published body. The lexer reads it as
    /// `A`, `:` and the keyword `:b`; written with nothing between them, the
    /// three are joined. Source never spells `::`, and keeps not reading it.
    let joinQualified (tokens: LexedToken list) : LexedToken list =
        let rec go (acc: LexedToken list) (rest: LexedToken list) =
            match rest with
            | ({ Token = Symbol a } as first) :: { Token = Colon; Range = colon } :: ({ Token = Keyword b } as last) :: tail when
                first.Range.End = colon.Start && colon.End = last.Range.Start
                ->
                let joined =
                    { Token = Symbol(a + "::" + b)
                      Range = { first.Range with End = last.Range.End } }

                go acc (joined :: tail)
            | t :: tail -> go (t :: acc) tail
            | [] -> List.rev acc

        go [] tokens
