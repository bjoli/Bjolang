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

/// The unit of an interned name's id. See `Name`.
[<Measure>]
type name

/// A name in the compiler: a binding, a type, a trait, a field or a module.
///
/// - A name is an `int<name>`: the id of its text in a process-wide table.
///   Two names are equal when their ids are. F# rejects every place where a
///   name and a string are mixed.
/// - `Name.ofString` interns a text and `Name.text` returns it.
/// - The unit is erased at run time, so `{name}` in an interpolated string,
///   `string name` and `+` on two names compile and work on the id. Write
///   `%s{Name.text name}`, which does not compile with a name.
/// - Names compare and hash by id, so a `Map` or `Set` keyed by names
///   iterates in the order the names were interned, not in text order. No
///   output may depend on that order: an output site that iterates names
///   sorts them by text (`Name.entriesByText`, `Name.sortByText`).
///   `BJOLANG_NAME_ORDER=scrambled` checks this (see `scramble` below).
type Name = int<name>

/// Converts between names and their text.
[<RequireQualifiedAccess>]
module Name =
    open System.Collections.Concurrent
    open System.Threading

    /// The multiplier that turns a dense index into an id, and its inverse
    /// modulo 2^32.
    ///
    /// - Normally both are 1: the id is the index.
    /// - With `BJOLANG_NAME_ORDER=scrambled`, the id is the index times an odd
    ///   constant. That is a bijection, so ids stay distinct and 0 stays 0, but
    ///   their order, and their hash, are unrelated to intern order. Output
    ///   that differs between the two modes depends on id order.
    /// - Read once per process. The server treats the variable as part of its
    ///   identity, so a server never mixes the two modes.
    let private scramble, private unscramble =
        if System.Environment.GetEnvironmentVariable "BJOLANG_NAME_ORDER" = "scrambled" then
            0x9E3779B1u, 0x0E8B2F51u
        else
            1u, 1u

    /// The id of each text interned so far.
    let private ids = ConcurrentDictionary<string, Name>(System.StringComparer.Ordinal)

    /// The text of each index. Index 0 has no text, so that a zeroed name is
    /// never a real one.
    ///
    /// - Written only under `gate`. Replaced by a larger copy when full, and
    ///   the copy is published with a volatile write.
    /// - Read without a lock: an id is published in `ids` only after its text
    ///   is in the array, and every later copy keeps it.
    let private texts = ref (Array.zeroCreate<string> 4096)

    let private gate = obj ()
    let mutable private next = 1

    /// Returns the name whose text is `text`, interning it if it is new.
    ///
    /// - A lookup takes no lock. Only a new text takes `gate`, so that the
    ///   indexes stay dense.
    /// - Safe to call from any thread.
    let ofString (text: string) : Name =
        match ids.TryGetValue text with
        | true, id -> id
        | _ ->
            lock gate (fun () ->
                match ids.TryGetValue text with
                | true, id -> id
                | _ ->
                    let index = next
                    let current = texts.Value

                    let table =
                        if index < current.Length then
                            current
                        else
                            let grown = Array.zeroCreate<string> (current.Length * 2)
                            Array.blit current 0 grown 0 current.Length
                            grown

                    table[index] <- text

                    if not (obj.ReferenceEquals(table, current)) then
                        Volatile.Write(&texts.contents, table)

                    next <- index + 1
                    let name = LanguagePrimitives.Int32WithMeasure<name>(int (uint32 index * scramble))
                    ids[text] <- name
                    name)

    /// Looks up `ids` by a span of characters, without making a string.
    let private spans = ids.GetAlternateLookup<System.ReadOnlySpan<char>>()

    /// Returns the name whose text is `text`, interning it if it is new.
    ///
    /// - Allocates a string only for a text the process has not seen.
    /// - Otherwise as `ofString`.
    let ofSpan (text: System.ReadOnlySpan<char>) : Name =
        let mutable id = Unchecked.defaultof<Name>

        if spans.TryGetValue(text, &id) then id else ofString (text.ToString())

    /// Returns the text of `name`.
    let text (name: Name) : string =
        Volatile.Read(&texts.contents)[int (uint32 (int name) * unscramble)]

    /// Returns the name whose text is `text`, if one has been interned. Does
    /// not intern it: for a lookup of text that may be no name at all.
    let tryFind (text: string) : Name voption =
        match ids.TryGetValue text with
        | true, id -> ValueSome id
        | _ -> ValueNone

    /// Returns the text of `name`. For the debugger's immediate window, where
    /// a name shows as a number.
    let show (name: Name) : string = text name

    /// Returns `names` sorted by their text, in ordinal order.
    ///
    /// Use it where output follows the order of names: a `Set` or `Map`
    /// keyed by names iterates in id order, which depends on what the process
    /// interned before.
    let sortByText (names: Name seq) : Name list =
        names |> Seq.sortBy text |> List.ofSeq

    /// Returns the entries of `map` sorted by the text of their keys. See
    /// `sortByText`.
    let entriesByText (map: Map<Name, 'v>) : (Name * 'v) list =
        map |> Map.toList |> List.sortBy (fun (key, _) -> text key)

    /// Matches a name whose text is `expected`.
    ///
    /// Use it where a pattern compares a name with a string literal:
    /// `| EIdent(Name.Is "self", _) -> ...`.
    [<return: Struct>]
    let inline (|Is|_|) (expected: string) (name: Name) : unit voption =
        if text name = expected then ValueSome() else ValueNone
