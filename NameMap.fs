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

/// A persistent map keyed by any key with an `IEquatable`: a CHAMP trie
/// (`vendor/Map`).
///
/// - Iteration follows the keys' hashes. For a key with a string in it the
///   order differs between processes, because .NET randomizes string
///   hashes. Output that iterates one sorts first.
type ChampMap<'k, 'v> = global.Map.Map<'k, 'v>

[<RequireQualifiedAccess>]
module ChampMap =
    let empty<'k, 'v> : ChampMap<'k, 'v> = ChampMap<'k, 'v>.Empty

    let tryFind (key: 'k) (map: ChampMap<'k, 'v>) : 'v option =
        match map.TryGetValue key with
        | true, value -> Some value
        | _ -> None

    let find (key: 'k) (map: ChampMap<'k, 'v>) : 'v =
        match map.TryGetValue key with
        | true, value -> value
        | _ -> raise (System.Collections.Generic.KeyNotFoundException())

    let add (key: 'k) (value: 'v) (map: ChampMap<'k, 'v>) : ChampMap<'k, 'v> = map.Set(key, value)

    let map (mapping: 'k -> 'v -> 'u) (map: ChampMap<'k, 'v>) : ChampMap<'k, 'u> =
        global.Map.MapModule.Map(System.Func<'k, 'v, 'u>(fun k v -> mapping k v), map)

    let toList (map: ChampMap<'k, 'v>) : ('k * 'v) list =
        let mutable acc = []

        for KeyValue(key, value) in map do
            acc <- (key, value) :: acc

        acc

/// A persistent map keyed by names: a CHAMP trie (`vendor/Map`).
///
/// - Lookups hash the name's id. That is the id itself, so a lookup is a
///   walk of about three trie levels and no comparisons.
/// - Iteration follows the hash, which is the id: it depends on what the
///   process interned before, like a `Map<Name, _>`'s. Output that iterates
///   one sorts by text (`NameMap.entriesByText`). `BJOLANG_NAME_ORDER`
///   checks this (see `Name`).
/// - Equality is structural, as for `Map`.
type NameMap<'v> = global.Map.Map<Name, 'v>

/// The functions of F#'s `Map` module, for `NameMap`. Each has the name and
/// the argument order of its `Map` counterpart, except that a fold or an
/// iteration visits entries in hash order.
[<RequireQualifiedAccess>]
module NameMap =
    let empty<'v> : NameMap<'v> = NameMap<'v>.Empty

    let isEmpty (map: NameMap<'v>) : bool = map.IsEmpty

    let count (map: NameMap<'v>) : int = map.Count

    let tryFind (key: Name) (map: NameMap<'v>) : 'v option =
        match map.TryGetValue key with
        | true, value -> Some value
        | _ -> None

    /// Returns the value of `key`. Raises `KeyNotFoundException` if there is
    /// none.
    let find (key: Name) (map: NameMap<'v>) : 'v =
        match map.TryGetValue key with
        | true, value -> value
        | _ -> raise (System.Collections.Generic.KeyNotFoundException $"%s{Name.text key} is not in the map.")

    let containsKey (key: Name) (map: NameMap<'v>) : bool = map.ContainsKey key

    /// Returns `map` with `key` bound to `value`, replacing a value it had.
    let add (key: Name) (value: 'v) (map: NameMap<'v>) : NameMap<'v> = map.Set(key, value)

    let remove (key: Name) (map: NameMap<'v>) : NameMap<'v> = map.Remove key

    let fold (folder: 's -> Name -> 'v -> 's) (state: 's) (map: NameMap<'v>) : 's =
        let mutable acc = state

        for KeyValue(key, value) in map do
            acc <- folder acc key value

        acc

    let iter (action: Name -> 'v -> unit) (map: NameMap<'v>) : unit =
        for KeyValue(key, value) in map do
            action key value

    let exists (predicate: Name -> 'v -> bool) (map: NameMap<'v>) : bool = map.Exists(fun k v -> predicate k v)

    let forall (predicate: Name -> 'v -> bool) (map: NameMap<'v>) : bool =
        not (map.Exists(fun k v -> not (predicate k v)))

    let filter (predicate: Name -> 'v -> bool) (map: NameMap<'v>) : NameMap<'v> = map.Filter(fun k v -> predicate k v)

    let map (mapping: Name -> 'v -> 'u) (map: NameMap<'v>) : NameMap<'u> =
        global.Map.MapModule.Map(System.Func<Name, 'v, 'u>(fun k v -> mapping k v), map)

    let tryPick (chooser: Name -> 'v -> 'u option) (map: NameMap<'v>) : 'u option =
        let mutable result = None
        map.Iter(fun k v ->
            result <- chooser k v
            result.IsNone)
        |> ignore
        result

    let toSeq (map: NameMap<'v>) : (Name * 'v) seq =
        seq {
            for KeyValue(key, value) in map do
                yield key, value
        }

    let toList (map: NameMap<'v>) : (Name * 'v) list =
        let mutable acc = []

        for KeyValue(key, value) in map do
            acc <- (key, value) :: acc

        acc

    let keys (map: NameMap<'v>) : Name seq = map.Keys

    let values (map: NameMap<'v>) : 'v seq = map.Values

    /// Returns a map of `entries`. A later entry for a key replaces an
    /// earlier one, as with `Map.ofSeq`.
    let ofSeq (entries: (Name * 'v) seq) : NameMap<'v> =
        let builder = global.Map.MapBuilder<Name, 'v>()

        for key, value in entries do
            builder.Add(key, value)

        builder.ToImmutable()

    let ofList (entries: (Name * 'v) list) : NameMap<'v> = ofSeq entries

    /// Returns `map` converted from a `Map`.
    let ofMap (source: Map<Name, 'v>) : NameMap<'v> = ofSeq (Map.toSeq source)

    /// Returns the entries of `map` sorted by the text of their keys. See
    /// `Name.sortByText`.
    let entriesByText (map: NameMap<'v>) : (Name * 'v) list =
        toList map |> List.sortBy (fun (key, _) -> Name.text key)
