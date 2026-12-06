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
/// - Built with `BJOLANG_NAME_CHECK=true`, a name is an `int<name>`: the id of its
///   text in a process-wide table. Two names are equal when their ids are.
///   F# then rejects every place where a name and a string are mixed.
/// - Otherwise a name is its text, a `string`. This is the type while the
///   compiler is converted (interned-names-plan.org, Phase 1).
/// - `Name.ofString` and `Name.text` convert between the two in both builds.
#if NAME_CHECK
type Name = int<name>
#else
type Name = string
#endif

/// Converts between names and their text.
[<RequireQualifiedAccess>]
module Name =
#if NAME_CHECK
    open System.Collections.Concurrent
    open System.Threading

    /// The id of each text interned so far.
    let private ids = ConcurrentDictionary<string, Name>(System.StringComparer.Ordinal)

    /// The text of each id. Id 0 has no text, so that a zeroed name is never
    /// a real one.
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
    /// - A lookup takes no lock. Only a new text takes `gate`, so that ids
    ///   stay dense.
    /// - Safe to call from any thread.
    let ofString (text: string) : Name =
        match ids.TryGetValue text with
        | true, id -> id
        | _ ->
            lock gate (fun () ->
                match ids.TryGetValue text with
                | true, id -> id
                | _ ->
                    let id = next
                    let current = texts.Value

                    let table =
                        if id < current.Length then
                            current
                        else
                            let grown = Array.zeroCreate<string> (current.Length * 2)
                            Array.blit current 0 grown 0 current.Length
                            grown

                    table[id] <- text

                    if not (obj.ReferenceEquals(table, current)) then
                        Volatile.Write(&texts.contents, table)

                    next <- id + 1
                    let name = LanguagePrimitives.Int32WithMeasure<name> id
                    ids[text] <- name
                    name)

    /// Returns the text of `name`.
    let text (name: Name) : string = Volatile.Read(&texts.contents)[int name]

    /// Returns the name whose text is `text`, if one has been interned. Does
    /// not intern it: for a lookup of text that may be no name at all.
    let tryFind (text: string) : Name voption =
        match ids.TryGetValue text with
        | true, id -> ValueSome id
        | _ -> ValueNone
#else
    /// Returns the name whose text is `text`.
    let inline ofString (text: string) : Name = text

    /// Returns the text of `name`.
    let inline text (name: Name) : string = name

    /// Returns the name whose text is `text`, if one has been interned. Does
    /// not intern it: for a lookup of text that may be no name at all.
    let inline tryFind (text: string) : Name voption = ValueSome text
#endif

    /// Returns the text of `name`. For the debugger's immediate window, where
    /// a name in a `BJOLANG_NAME_CHECK` build shows as a number.
    let show (name: Name) : string = text name

    /// Matches a name whose text is `expected`.
    ///
    /// Use it where a pattern compares a name with a string literal:
    /// `| EIdent(Name.Is "self", _) -> ...`.
    [<return: Struct>]
    let inline (|Is|_|) (expected: string) (name: Name) : unit voption =
        if text name = expected then ValueSome() else ValueNone
