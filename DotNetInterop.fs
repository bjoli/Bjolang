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

module Bjolang.DotNetInterop

/// Compile-time .NET reflection.
///
/// Every foreign call Bjolang emits is resolved *here*, while the program is
/// being type-checked, against the real metadata of the real assemblies. There
/// is no dynamic dispatch, no `dynamic`, and nothing left for the C# compiler
/// to work out: by the time code generation runs, the exact overload, its
/// parameter types and its return type are already known.
///
/// That is what makes `(.Write w 42)` and `(.Write w "42")` two different
/// calls rather than one ambiguous one, and it is what lets a wrong argument
/// type be a Bjolang type error with a Bjolang source position instead of a
/// C# error in generated code the author never wrote.

open System
open System.Collections.Concurrent
open System.Reflection
open Bjolang.TypedAST
open Bjolang.TypedAST.TypeConstants

// ---------------------------------------------------------------------------
// Assembly and type resolution
// ---------------------------------------------------------------------------

/// Resolved types, by fully qualified name.
///
/// Concurrent because it is process-wide and inference is not promised to stay
/// single-threaded; a miss is also cached, so a misspelled type name is looked
/// for once rather than once per mention.
let private typeCache = ConcurrentDictionary<string, Type option>()

/// Assemblies the compiler was told about explicitly, beyond whatever the
/// runtime has already loaded. Read and written under its own lock:
/// compilations in contexts of their own (`Compilation.inNew`) can resolve
/// types at the same time.
let private extraAssemblies = ResizeArray<Assembly>()

/// The framework assemblies worth force-loading before giving up on a name.
///
/// `Type.GetType` searches only the core library and the calling assembly, so
/// `System.IO.StreamWriter` is found — it lives in `System.Private.CoreLib` —
/// while `System.Console` is not, because it lives in an assembly of its own
/// that the compiler may not have touched yet.
let private wellKnownAssemblies =
    [ "System.Runtime"
      "System.Console"
      "System.Private.CoreLib"
      "System.Runtime.Extensions"
      "System.IO.FileSystem"
      "System.Collections"
      "System.Linq"
      "System.Text.RegularExpressions"
      "System.Text.Encoding.Extensions"
      "netstandard"
      "mscorlib" ]

/// Assembly names a type's own namespace suggests, longest prefix first.
///
/// `System.Text.Json.JsonDocument` is in `System.Text.Json`, and `System.Console`
/// is in `System.Console` — the convention holds often enough to be worth trying
/// before falling back to the fixed list.
let private namespaceCandidates (fullName: string) =
    let parts = fullName.Split('.')

    [ for i in parts.Length .. -1 .. 1 -> String.Join(".", parts[0 .. i - 1]) ]

/// What `tryLoad` returned for each assembly name. A failed load raises, a
/// load that succeeds still costs a lookup in the binder, and `resolveExact`
/// tries about twenty names for each type it does not find.
let private loads = ConcurrentDictionary<string, Assembly option>()

/// Loads the assembly `name` by name, or returns None.
///
/// - Each name is tried once. An assembly loaded later from a file
///   (`registerAssemblyFile`) is found by `searchLoaded`, which is what the
///   load is for.
let private tryLoad (name: string) : Assembly option =
    Cache.getOrAdd loads name (
        fun name ->
            try
                Some(Assembly.Load(AssemblyName name))
            with _ ->
                None
    )

/// Registers an assembly the compiler should also search, given its path.
///
/// Nothing in the language wires this up yet — every type the tests need is in
/// the framework — but the resolver consults it, so referencing a user DLL is a
/// matter of calling this rather than of changing the search.
let registerAssemblyFile (path: string) : unit =
    try
        let asm = Assembly.LoadFrom path

        let added =
            lock extraAssemblies (fun () ->
                if extraAssemblies.Contains asm then
                    false
                else
                    extraAssemblies.Add asm
                    true)

        if added then
            typeCache.Clear()
    with ex ->
        failwithf $"Interop Error: could not load the assembly '%s{path}': %s{ex.Message}"

let private searchLoaded (fullName: string) : Type option =
    let loaded =
        Seq.append
            (AppDomain.CurrentDomain.GetAssemblies() :> seq<Assembly>)
            (lock extraAssemblies (fun () -> extraAssemblies.ToArray()))

    loaded
    |> Seq.tryPick (fun asm ->
        try
            match asm.GetType(fullName, false, false) with
            | null -> None
            | t -> Some t
        with _ ->
            None)

/// The shared frameworks this module is compiled against, asked at the moment
/// of the lookup rather than cached: it is a property of the module being
/// compiled, and one process compiles many.
///
/// The load is by *file*, not by name: an assembly name says nothing about
/// which of the two `Microsoft.AspNetCore.Http` assemblies a type is in, and
/// the compiler's own probing paths know nothing about a framework at all.
let private searchFrameworks (fullName: string) : Type option =
    let frameworks = Frameworks.compileAgainst ()

    if Set.isEmpty frameworks then
        None
    else
        match Frameworks.tryLocate frameworks fullName with
        | None -> None
        | Some(file, _) ->
            registerAssemblyFile file
            searchLoaded fullName

let rec private resolveUncached (fullName: string) : Type option =
    match resolveExact fullName with
    | Some t -> Some t
    | None ->
        // A nested type written as C# writes it, `System.Environment.SpecialFolder`,
        // is `System.Environment+SpecialFolder` to .NET. The innermost dot is
        // tried first, and then outward.
        if fullName.Contains '+' || not (fullName.Contains '.') then
            None
        else
            let rec tryNested (name: string) =
                match name.LastIndexOf '.' with
                | -1 -> None
                | i ->
                    let nested = name.Substring(0, i) + "+" + name.Substring(i + 1)

                    match resolveExact nested with
                    | Some t -> Some t
                    | None -> tryNested nested

            tryNested fullName

and private resolveExact (fullName: string) : Type option =
    match Type.GetType(fullName, false, false) with
    | null ->
        match searchLoaded fullName with
        | Some t -> Some t
        | None ->
            // Nothing loaded has it, so pull in the assemblies it is most
            // likely to live in and look once more.
            let candidates = namespaceCandidates fullName @ wellKnownAssemblies

            for candidate in candidates do
                tryLoad candidate |> ignore

            match searchLoaded fullName with
            | Some t -> Some t
            | None -> searchFrameworks fullName
    | t -> Some t

/// Names a module compiled against *these* frameworks has already failed to
/// find.
///
/// The type cache is process-wide and a framework set is not, so a miss cached
/// while compiling a module that declared nothing must not answer for one that
/// declares ASP.NET — that would make a build depend on the order its modules
/// were compiled in. The retry is therefore only as expensive as the framework
/// index, and only the first time per module set.
let private frameworkMisses = ConcurrentDictionary<string * string, bool>()

let private frameworkKey (frameworks: Set<string>) = String.Join(";", Set.toList frameworks)

/// The file of each assembly a type was resolved from, or "" for one with no
/// file. `Assembly.Location` is slow, and `noteFramework` and `checkNameable`
/// read it on every lookup.
let private assemblyLocations = ConcurrentDictionary<Assembly, string>()

/// The file `asm` was loaded from, or "" for one with no file.
let private locationOf (asm: Assembly) : string =
    Cache.getOrAdd assemblyLocations asm (
        fun asm ->
            try
                asm.Location
            with _ ->
                ""
    )

/// The shared framework each assembly belongs to, if any. A type is resolved
/// many times, and its assembly's framework does not change.
let private assemblyFrameworks = ConcurrentDictionary<Assembly, string option>()

/// The shared framework `asm` was loaded from, or `None`.
let private frameworkOfAssembly (asm: Assembly) : string option =
    Cache.getOrAdd assemblyFrameworks asm (fun asm -> Frameworks.frameworkOfAssemblyFile (locationOf asm))

/// Records that this module resolved a type out of a shared framework, which is
/// what makes the framework part of what the module needs at run time.
let private noteFramework (t: Type) : unit =
    match frameworkOfAssembly t.Assembly with
    | Some framework -> Frameworks.noteUsed framework
    | None -> ()

/// The `System.Type` a fully qualified name denotes, or `None`.
let tryResolveType (fullName: string) : Type option =
    let found =
        match typeCache.TryGetValue fullName with
        | true, Some t -> Some t
        | true, None ->
            let frameworks = Frameworks.compileAgainst ()

            if Set.isEmpty frameworks then
                None
            else
                let key = frameworkKey frameworks, fullName

                if frameworkMisses.ContainsKey key then
                    None
                else
                    match searchFrameworks fullName with
                    | Some t ->
                        typeCache[fullName] <- Some t
                        Some t
                    | None ->
                        frameworkMisses[key] <- true
                        None
        | _ ->
            let resolved = resolveUncached fullName
            typeCache[fullName] <- resolved
            resolved

    match found with
    | Some t -> noteFramework t
    | None -> ()

    found

/// The `System.Type` a fully qualified name denotes, or a diagnostic.
let resolveType (context: string) (fullName: string) : Type =
    match tryResolveType fullName with
    | Some t -> t
    | None ->
        // A name that is nowhere may still be somewhere that was not declared,
        // which is a different mistake and has a different fix.
        let hint =
            Frameworks.hintFor (Frameworks.declaredForCurrent ()) fullName
            |> Option.defaultValue ""

        failwithf
            $"Interop Error%s{context}: cannot find the .NET type '%s{fullName}'. Names must be fully qualified, as in System.IO.StreamWriter.%s{hint}"

/// The check that makes a declaration mean something: a type *named in source*
/// has to come from a framework the naming package declared.
///
/// Called only where a CLR type is written down — `import/class`,
/// `import/extern`, an annotation, a `cast`, a `(:is T x)` — and never for a
/// type that merely arrives through another module's API. Holding a value of a
/// framework type is fine and is what makes a wrapper library usable; writing
/// its name is the thing that needs declaring.
///
/// It is keyed on the *range's* file rather than on the module being compiled,
/// which is what makes the re-read declarations of an imported module answer to
/// their own package: they were written there, under its manifest.
/// Cached `mapClrType` results, keyed by `System.Type`.
let private clrTypeMapCache = ConcurrentDictionary<Type, HMType>()

/// Cached `resolveNamedTypeOrGeneric` member existence checks, keyed by `(Type, memberName)`.
let private hasMemberCache = ConcurrentDictionary<struct (Type * string), bool>()

/// Cached `Frameworks.frameworkOfAssemblyFile` results, keyed by `Assembly`.

/// Cached forbidden-type checks for `checkNameable`, keyed by `System.Type`.
let private forbiddenTypeCache = ConcurrentDictionary<Type, string option>()

let checkNameable (r: Lexer.Range) (fullName: string) (t: Type) : unit =
    // These types make a writable span, a writable memory or the array of a
    // read-only one, or read and write memory with no checks. A Bjolang
    // string gives its bytes as a read-only span and a read-only memory, and
    // those bytes must not change: every string is valid UTF-8, and cursors,
    // searches and slices depend on it.
    let forbidden =
        match forbiddenTypeCache.TryGetValue t with
        | true, cached -> cached
        | false, _ ->
            let v =
                match t.FullName with
                | "System.Runtime.InteropServices.MemoryMarshal"
                | "System.Runtime.InteropServices.SequenceMarshal"
                | "System.Runtime.CompilerServices.Unsafe" as name -> Some name
                | _ -> None

            forbiddenTypeCache[t] <- v
            v

    match forbidden with
    | Some name ->
        failwithf
            $"Type Error at %s{Lexer.formatPos r}: '%s{name}' cannot be used from Bjolang. It can make a read-only span or memory writable, or read and write memory with no checks, and the bytes of a Bjolang string must never change. Use the members of the span, the memory or the collection itself, or write a C# function that does the one thing that is needed."
    | None -> ()

    if not (String.IsNullOrEmpty r.File) then
        let asm = t.Assembly

        let frameworkOpt = frameworkOfAssembly asm

        match frameworkOpt with
        | None -> ()
        | Some framework ->
            let declared = Frameworks.declaredFor r.File

            if not (Set.contains framework declared) then
                // The *package*, not the module: a framework is declared in a
                // manifest, and a manifest belongs to a package.
                let owner =
                    match Paths.identityOf r.File with
                    | Some identity -> Paths.showPackageName identity.Root.Name
                    | None -> System.IO.Path.GetFileName r.File

                failwithf
                    $"Type Error at %s{Lexer.formatPos r}: %s{fullName} is in the shared framework\n  %s{framework}, which package %s{owner} does not declare.\n  Add (frameworks \"%s{framework}\") to its manifest."

/// `resolveType`, with the naming check. Every site that reads a type name out
/// of source uses this; the bare one is for the compiler's own lookups.
let resolveNamedType (r: Lexer.Range) (fullName: string) : Type =
    let t = resolveType $" at %s{Lexer.formatPos r}" fullName
    checkNameable r fullName t
    t

/// The declaring type of `memberName`: the plain name if it has a method,
/// property or field of that name, else a generic definition of that name
/// that has one. An import writes a generic type by its plain name, as
/// `System.ReadOnlyMemory.Slice`. Both are examined because a name can be
/// both: `System.Collections.Generic.KeyValuePair` is a static class, and
/// ``KeyValuePair`2`` is the struct.
let resolveNamedTypeOrGeneric (r: Lexer.Range) (fullName: string) (memberName: string) : Type =
    let hasMethod (t: Type) =
        let key = struct (t, memberName)

        match hasMemberCache.TryGetValue key with
        | true, cached -> cached
        | false, _ ->
            let v =
                t.GetMember(memberName, BindingFlags.Public ||| BindingFlags.Static ||| BindingFlags.Instance)
                |> Array.exists (fun m ->
                    match m.MemberType with
                    | MemberTypes.Method
                    | MemberTypes.Property
                    | MemberTypes.Field -> true
                    | _ -> false)

            hasMemberCache[key] <- v
            v

    let generic () =
        [ 1..8 ]
        |> List.tryPick (fun n ->
            tryResolveType $"%s{fullName}`%d{n}" |> Option.filter hasMethod)

    match tryResolveType fullName with
    | Some t when hasMethod t -> resolveNamedType r fullName
    | _ ->
        match generic () with
        | Some t ->
            checkNameable r fullName t
            t
        | None -> resolveNamedType r fullName

/// The same check for a name written in a type annotation, where the type may
/// not resolve to anything .NET at all — a record this module declared, a name
/// that is simply wrong — and where that is not this check's business.
///
/// `arity` is how many arguments the annotation applied it to, which is how a
/// generic is spelled in metadata: `(System.IObserver %a)` is
/// `System.IObserver``1`.
let checkNameableAnnotation (r: Lexer.Range) (name: string) (arity: int) : unit =
    if name.Contains "." && not (String.IsNullOrEmpty r.File) then
        let clrName = if arity = 0 then name else $"%s{name}`%d{arity}"

        match tryResolveType clrName with
        | Some t -> checkNameable r name t
        | None -> ()

// ---------------------------------------------------------------------------
// CLR interface constraints
// ---------------------------------------------------------------------------
//
// A trait may declare that it *is* a .NET interface, and is then discharged by
// asking whether the implementor implements it rather than by finding a
// `impl`. See `Docs/Numerics.org`.

/// The interface a name and an arity denote, as a generic *definition*.
///
/// The arity is separate from the name because that is how a `def/trait`
/// carries it: `(System.Numerics.INumber %a)` is a name and one argument, and
/// reflection spells the same thing `System.Numerics.INumber``1`. Arity zero is
/// an ordinary non-generic interface such as `System.IDisposable`.
///
/// A constructed interface — `IComparable<int>` — is deliberately not what
/// comes back. The constraint is written over the trait's implementor variable,
/// so the only stable thing to compare against is the definition.
let tryResolveGenericInterface (fullName: string) (arity: int) : Type option =
    let spelled =
        if arity = 0 then
            fullName
        else
            $"%s{fullName}`%d{arity}"

    match tryResolveType spelled with
    | Some t when t.IsInterface -> Some t
    | _ -> None

/// The answers of `tryConstructInterface`, by definition and arguments.
let private constructedInterfaces =
    ConcurrentDictionary<struct (Type * Type list), Type option>(HashIdentity.Structural)

/// The interface definition applied to the arguments a `def/trait` wrote.
///
/// `None` rather than an exception when the arguments do not fit, and that is
/// load-bearing rather than defensive: the generic-math interfaces constrain
/// their own parameters — `INumber<TSelf>` demands `TSelf : INumber<TSelf>` —
/// so `MakeGenericType` *throws* for `INumber<string>`. A type that cannot even
/// be substituted does not implement the interface, which is the same answer,
/// so the failure is the verdict.
///
/// Each answer is kept: a constraint is checked at the same types many times,
/// and a `MakeGenericType` that fails throws, which is slow.
let tryConstructInterface (definition: Type) (args: Type list) : Type option =
    let key = struct (definition, args)

    match constructedInterfaces.TryGetValue key with
    | true, cached -> cached
    | false, _ ->
        let v =
            if not definition.IsGenericTypeDefinition then
                if List.isEmpty args then Some definition else None
            elif definition.GetGenericArguments().Length <> args.Length then
                None
            else
                try
                    Some(definition.MakeGenericType(Array.ofList args))
                with _ ->
                    None

        constructedInterfaces[key] <- v
        v

/// Answers of `isClrNumber`, by type name. Reflection is asked once per type.
let private clrNumbers = System.Collections.Concurrent.ConcurrentDictionary<Name, bool>()

/// Does `t` implement `iface`?
///
/// Both shapes of `iface` are accepted, because the two questions are asked at
/// different times. A generic *definition* (`IComparable``1`) asks whether the
/// type implements it at any arguments at all, which is what validating a
/// `def/trait` wants. A *constructed* interface (`IComparable<int>`) asks
/// whether it implements exactly that, which is what discharging a constraint
/// wants — `int : IComparable<string>` must not satisfy `(Ord int)`.
///
/// Plain equality would answer neither: `IComparable<int>` and `IComparable``1`
/// are different `System.Type`s, and a struct is not assignable to its own
/// interface without the walk.
let implementsInterface (t: Type) (iface: Type) : bool =
    if iface.IsGenericTypeDefinition then
        let definitionOf (candidate: Type) =
            if candidate.IsGenericType then
                candidate.GetGenericTypeDefinition()
            else
                candidate

        definitionOf t = iface
        || t.GetInterfaces() |> Array.exists (fun i -> definitionOf i = iface)
    else
        iface.IsAssignableFrom t

/// The nullary builtin types whose .NET name is not the name Bjolang uses.
///
/// `genericTypeCorrespondence` is the same thing for the constructed generics.
/// This is the rest: types that take no arguments and are still not called what
/// they are called here — a Bjolang `char` is a 32-bit codepoint and so cannot
/// be `System.Char`, which is a UTF-16 code unit.
///
/// `Codegen.mapPrimitiveType` has to agree with this. It is the same
/// correspondence in the direction of emission, and it cannot be shared: it is
/// compiled after this module.
///
/// Only the ones that differ are here. Everything else — `System.Int32`, and a
/// type a program declared — resolves under the name it already has.
let private nullaryCorrespondence =
    dict
        [ "Unit", "Bjoml.Unit"
          TypeConstants.CharName, "Bjolang.Runtime.BjoChar"
          TypeConstants.StringName, "BjoString.Utf8String"
          "StringCursor", "BjoString.StringCursor"
          "Syntax", "Bjolang.Runtime.Syntax"
          "StringBuilder", "BjoString.Utf8StringBuilder"
          "Keyword", "BjolangRuntime.Keyword"
          "Symbol", "BjolangRuntime.Symbol"
          "CancelReason", "BjolangRuntime.CancelReason"
          "VecCursor", "BjolangRuntime.VecCursor"
          "SeqEnumerator", "BjolangRuntime.SeqEnumerator"
          // The non-generic task, which is what `(cast Task t)` names. C# tells
          // `Task` from `Task<T>` by arity and so does Bjolang, so the two are
          // one name here as they are there.
          "Task", "System.Threading.Tasks.Task" ]

/// The same correspondence read backwards, for the one entry where it is
/// unambiguous.
///
/// `mapClrType` did not consult the table at all, which made it
/// one-directional: a Bjolang `char` knew it was a `BjoChar`, and a .NET method
/// *returning* one came back as a type named `Bjolang.Runtime.BjoChar` that
/// unified with nothing. No such method could be imported, which is why
/// `read-char` was a builtin — the workaround, not the design.
///
/// Only the entries below, and deliberately not the whole table. The
/// others have a .NET name a program may also write:
/// `(import/class (SB (: System.Text.StringBuilder ...)))` is a real thing to
/// do, and mapping the reflected type to `StringBuilder` would make the
/// imported alias and the reflected member disagree about what they are.
/// Neither of these two has such a spelling. `System.Char` is a *different*
/// type from `char`, a UTF-16 code unit rather than a scalar, and
/// `Bjolang.Runtime.StringCursor` has an internal constructor and no public
/// members, so an alias for it could hold nothing and do nothing. Without the
/// entry, no imported method could hand back a position in a string — which is
/// what `(std rx)` needs in order to report where a match was found.
let private clrToNullary =
    dict
        [ "Bjolang.Runtime.BjoChar", TypeConstants.CharName
          "BjoString.StringCursor", "StringCursor"
          // A .NET member taking or returning Bjolang's string or builder —
          // the runtime's, mostly. Neither has another spelling, since the
          // .NET string and builder are `System.String` and
          // `System.Text.StringBuilder`.
          "BjoString.Utf8String", TypeConstants.StringName
          "BjoString.Utf8StringBuilder", "StringBuilder"
          // A member that returns syntax, such as `Syntax.WithRange`. `Syntax`
          // has no other spelling.
          "Bjolang.Runtime.Syntax", "Syntax"
          // A member that takes or returns a symbol or a keyword, such as
          // `Syntax.SymAt`. Neither has another spelling. Both are nested in
          // the class `BjolangRuntime`, which `FullName` writes with `+`.
          "BjolangRuntime+Symbol", "Symbol"
          "BjolangRuntime+Keyword", "Keyword"
          // This entry earns its place the same way: a .NET method
          // *returning* a bare `Task` — which is what every middleware delegate
          // does — has to come back as the very type `(cast Task t)` names, or
          // an upcast could not be written where one is required. The long
          // spelling resolves to this same type; see `Annotations.typeNameMap`.
          "System.Threading.Tasks.Task", "Task" ]

/// A member of an interface, and whether it is reached through the type or
/// through a value: `T.Abs(x)` against `x.CompareTo(y)`.
type ClrMemberKind =
    | StaticMember
    | InstanceMember

/// Finds `memberName` on `iface` or on any interface it extends.
///
/// The walk is the whole of it. An interface does *not* inherit its bases'
/// members through `GetMethods`, so asking `INumber``1` for `Abs` finds
/// nothing — `Abs` is declared on `INumberBase``1`, which `INumber` merely
/// extends. The same is true of every transcendental function on
/// `IFloatingPointIeee754`, which are spread across `ITrigonometricFunctions`,
/// `IExponentialFunctions` and `IRootFunctions`.
///
/// Static wins a tie. The generic-math members are static abstract, and
/// `INumber` also carries the instance `CompareTo` it gets from `IComparable`,
/// so a name present as both is the static one being asked for.
let tryFindInterfaceMember (iface: Type) (memberName: string) : ClrMemberKind option =
    let staticFlags =
        BindingFlags.Public ||| BindingFlags.Static ||| BindingFlags.FlattenHierarchy

    let instanceFlags =
        BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.FlattenHierarchy

    let candidates = Array.append [| iface |] (iface.GetInterfaces())

    let has (flags: BindingFlags) =
        candidates
        |> Array.exists (fun t -> t.GetMethods flags |> Array.exists (fun m -> m.Name = memberName))

    if has staticFlags then Some StaticMember
    elif has instanceFlags then Some InstanceMember
    else None

/// Every member name an interface and its bases offer, for a diagnostic that
/// has to suggest something.
let interfaceMemberNames (iface: Type) : string list =
    let flags =
        BindingFlags.Public
        ||| BindingFlags.Static
        ||| BindingFlags.Instance
        ||| BindingFlags.FlattenHierarchy

    Array.append [| iface |] (iface.GetInterfaces())
    |> Array.collect (fun t -> t.GetMethods flags)
    |> Array.map (fun m -> m.Name)
    |> Array.filter (fun n -> not (n.StartsWith "op_") && not (n.StartsWith "get_"))
    |> Array.distinct
    |> Array.sort
    |> List.ofArray

// ---------------------------------------------------------------------------
// System.Type <-> HMType
// ---------------------------------------------------------------------------

/// Follows resolved metavariables to whatever they were bound to.
///
/// `Unification.prune` is the general version, but it is compiled after this
/// module and this only ever needs the one case.
let rec private pruneLocal (t: HMType) : HMType =
    match t with
    | TMeta { Value = Some inner } -> pruneLocal inner
    // A unit solved to 1 leaves the carrier, as `Unification.prune` has it.
    | TNum(carrier, unit) when Units.isOne (Units.prune unit) -> pruneLocal carrier
    | other -> other

// ---------------------------------------------------------------------------
// Generic types
// ---------------------------------------------------------------------------

/// The .NET generic type definitions that Bjolang already has a name for.
///
/// Every *other* constructed generic maps to a type constructor spelled after
/// the .NET type itself — `System.Collections.Generic.Stack<int>` is
/// `(System.Collections.Generic.Stack int)` — which is what
/// makes `import/class` able to name one. These are the ones where the two
/// names differ, because the type is the runtime's own and the language has
/// been spelling it since before interop could see inside a generic at all.
///
/// The inverse is `clrOfBjolangGeneric` below, and the two are written as one
/// list so that they cannot drift. `Codegen.mapPrimitiveType` has to agree with
/// them: it is the same correspondence, in the direction of emission.
let private genericTypeCorrespondence =
    [ "System.Collections.Generic.IEnumerable`1", "Seq"
      "System.Collections.Generic.IAsyncEnumerable`1", "AsyncSeq"
      "SchemeList.SchemeList`1", "List"
      "SchemeList.SchemeListBuilder`1", "ListBuilder"
      "Bjolang.Runtime.Rrb.RrbList`1", "Vec"
      "Bjolang.Runtime.Rrb.RrbBuilder`1", "VecBuilder"
      "BjolangRuntime+Option`1", "Option"
      "BjolangRuntime+Result`2", "Result"
      "Bjoml.Promise`1", "Promise"
      "Bjoml.IEvent`1", "Event"
      "Bjoml.Channel`1", "Chan"
      // The inbox: the queue .NET code posts into, and the request half of one
      // whose items are calls. Here for the same reason the three above are —
      // a signature in `(std inbox)` reads `(Inbox (Call %q %r))` rather than
      // `(Bjoml.Inbox (Bjoml.Call %q %r))`.
      "Bjoml.Inbox`1", "Inbox"
      "Bjoml.Call`2", "Call"
      // A task is a value here, not only something to await: `inbox-call` hands
      // one back for .NET to wait on. It is in the table rather than left to
      // its .NET name so that the generic and the bare form are ONE name — the
      // upcast `(cast Task t)` has to name the same type the reflected
      // `Func<HttpContext, Func<Task>, Task>` return does, or the lambda a
      // middleware takes could not be written. See `nullaryCorrespondence`.
      "System.Threading.Tasks.Task`1", "Task" ]

let private bjolangOfClrGeneric =
    genericTypeCorrespondence |> List.map (fun (clr, bjo) -> clr, bjo) |> dict

let private clrOfBjolangGeneric =
    genericTypeCorrespondence |> List.map (fun (clr, bjo) -> bjo, clr) |> dict

/// Every type name the compiler itself spells to a .NET type, generic or not:
/// what a signature may name without anything having declared it.
let compilerTypeNames : Set<Name> =
    Seq.append nullaryCorrespondence.Keys (genericTypeCorrespondence |> Seq.map snd)
    |> Seq.map Name.ofString
    |> Set.ofSeq

/// The name a .NET type is known by in a Bjolang type constructor.
///
/// The arity mark goes: a Bjolang constructor carries its arity in the number
/// of arguments it is applied to, so `Stack`1` is `Stack`.
///
/// A nested type keeps the name .NET gives its definition, `+` and arity
/// marks included: ``Dictionary`2+KeyCollection``. Its arguments are the outer
/// type's and its own in one list, so only the marks say which level each
/// belongs to, and `Codegen` reads them to write `Dictionary<K, V>.KeyCollection`.
/// Cut at the first mark, as an outer type is, the nested type was its outer
/// type.
let clrTypeName (t: Type) : string =
    // The definition rather than the construction. An *open* constructed
    // generic — `Set<T>` as a method's parameter mentions it — has no
    // `FullName` at all, so the namespace has to come from the definition it
    // was built from.
    let t =
        if t.IsGenericType && not t.IsGenericTypeDefinition then
            t.GetGenericTypeDefinition()
        else
            t

    let full =
        if isNull t.FullName then
            if String.IsNullOrEmpty t.Namespace then t.Name else t.Namespace + "." + t.Name
        else
            t.FullName

    if t.IsNested then
        full
    else
        match full.IndexOf '`' with
        | -1 -> full
        | i -> full.Substring(0, i)

/// Whether a type constructor's name is a nested .NET type's, as
/// `clrTypeName` spells one.
let isNestedClrName (name: string) = name.Contains '+'

/// A nested .NET type as C# writes it, given its arguments as C# writes them:
/// ``Dictionary`2+KeyCollection`` at `string, int` is
/// `Dictionary<string, int>.KeyCollection`. Each level takes as many arguments
/// as its arity mark says, in order.
let nestedClrTypeSpelling (name: string) (args: string list) : string =
    let rest = ref args

    name.Split('+')
    |> Array.map (fun segment ->
        let baseName, arity =
            match segment.IndexOf '`' with
            | -1 -> segment, 0
            | i -> segment.Substring(0, i), int (segment.Substring(i + 1))

        let mine = List.truncate arity rest.Value
        rest.Value <- List.skip mine.Length rest.Value

        if mine.IsEmpty then baseName else baseName + "<" + String.concat ", " mine + ">")
    |> String.concat "."

/// A nested .NET type's name as a reader writes it, without the marks:
/// ``System.Text.StringBuilder+ChunkEnumerator`` is
/// `System.Text.StringBuilder.ChunkEnumerator`.
let showNestedClrName (name: string) : string =
    name.Split('+')
    |> Array.map (fun segment ->
        match segment.IndexOf '`' with
        | -1 -> segment
        | i -> segment.Substring(0, i))
    |> String.concat "."

/// Is this a `System.Func<...>`? Its last type argument is the return type.
let private isFuncType (def: Type) =
    not (isNull def.FullName) && def.FullName.StartsWith "System.Func`"

let private isActionType (def: Type) =
    not (isNull def.FullName) && def.FullName.StartsWith "System.Action`"

let private isValueTupleType (def: Type) =
    not (isNull def.FullName) && def.FullName.StartsWith "System.ValueTuple`"

/// Element types of a closed `ValueTuple` type, with the `TRest` nesting of
/// arities above 7 flattened. `ValueTuple<T1..T7, ValueTuple<T8>>` returns 8 types.
let rec clrTupleElements (t: Type) : Type list =
    let args = t.GetGenericArguments() |> Array.toList

    if args.Length = 8 && args[7].IsConstructedGenericType && isValueTupleType (args[7].GetGenericTypeDefinition()) then
        List.truncate 7 args @ clrTupleElements args[7]
    else
        args

/// Builds the closed `ValueTuple` type for the given element types. Arities above 7
/// nest the remaining elements in the 8th type argument (`TRest`), as C# does.
let rec clrTupleOf (elements: Type list) : Type =
    match elements with
    | [] -> typeof<ValueTuple>
    | _ when elements.Length <= 7 ->
        let def = typeof<ValueTuple>.Assembly.GetType($"System.ValueTuple`%d{elements.Length}")
        def.MakeGenericType(Array.ofList elements)
    | _ ->
        let def = typeof<ValueTuple>.Assembly.GetType("System.ValueTuple`8")
        def.MakeGenericType(Array.ofList (List.truncate 7 elements @ [ clrTupleOf (List.skip 7 elements) ]))

/// The Bjolang type a .NET type corresponds to.
///
/// Structural, and that is the whole of what makes generic interop possible: a
/// method's parameters and return type are read *into* the language rather than
/// flattened to an opaque name, so `Func<T, bool>` arrives as an arrow, an
/// `IEnumerable<T>` as a `(Seq %a)`, and the method's own type parameters as
/// type variables that a declared signature can then solve.
let rec private mapClrTypeUncached (t: Type) : HMType =
    if t.IsGenericParameter then
        // A method's or a type's own parameter, as a Bjolang type variable. It
        // is quoted because that is how `resolveTypeAnnotation` spells one, and
        // named after the .NET parameter so that a diagnostic can point at it.
        TVar(Name.ofString("'" + t.Name))
    elif t.IsArray then
        TCon(Name.ofString "Array", [ mapClrType (t.GetElementType()) ])
    elif t.IsByRef || t.IsPointer then
        // `out`/`ref` parameters have no Bjolang spelling. Mapping them to the
        // referent would silently drop the indirection, so overloads that use
        // them simply do not match.
        TCon(Name.ofString "<byref>", [ mapClrType (t.GetElementType()) ])
    elif t.IsGenericType then
        let def = t.GetGenericTypeDefinition()
        let args = t.GetGenericArguments() |> Array.toList |> List.map mapClrType

        // A delegate is an arrow, which is what lets a Bjolang lambda be passed
        // to `Filter` or `Fold` with nothing in between. `Action` returns the
        // *interop* void rather than unit — see `TypeConstants.voidType`.
        // - A `Func` that returns a `ValueTask<T>` is a bjoroutine, `-bjo->`,
        //   because that is the delegate a bjoroutine value is emitted as.
        //   `ValueTask<Unit>` is one that returns void, as `Unit` is void.
        if isFuncType def then
            let ret = t.GetGenericArguments() |> Array.last
            let parameters = args |> List.take (args.Length - 1)

            if ret.IsGenericType && ret.GetGenericTypeDefinition() = typedefof<System.Threading.Tasks.ValueTask<_>> then
                TFun(parameters, mapClrType (ret.GetGenericArguments()[0]), EAsync)
            else
                tfun parameters (List.last args)
        elif isActionType def then
            tfun args voidType
        elif isValueTupleType def then
            TTuple(clrTupleElements t |> List.map mapClrType)
        else
            match bjolangOfClrGeneric.TryGetValue(def.FullName) with
            | true, name -> TCon(Name.ofString name, args)
            | _ -> TCon(Name.ofString(clrTypeName t), args)
    else
        match t.FullName with
        | null -> TCon(Name.ofString "<open>", [])
        | "System.Void" -> voidType
        | "System.Int32" -> intType
        | "System.Int64" -> longType
        | "System.Double" -> doubleType
        | "System.String" -> clrStringType
        | "System.Boolean" -> boolType
        | "System.Byte" -> byteType
        | "System.Int16" -> shortType
        | "System.UInt16" -> ushortType
        | "System.UInt32" -> uintType
        | "System.UInt64" -> ulongType
        | "System.Object" -> objType
        | "System.Action" -> tfun [] voidType
        // The unit value's runtime type. A Bjolang `void` in a signature is
        // this, so a .NET member typed in terms of it is already in the
        // language.
        | "Bjoml.Unit" -> unitType
        | name ->
            match clrToNullary.TryGetValue name with
            | true, bjolang -> TCon(Name.ofString bjolang, [])
            | _ -> TCon(Name.ofString name, [])

/// Maps a CLR `System.Type` to its Bjolang `HMType`, caching the result per `Type`.
and mapClrType (t: Type) : HMType =
    match clrTypeMapCache.TryGetValue t with
    | true, cached -> cached
    | false, _ ->
        let mapped = mapClrTypeUncached t
        clrTypeMapCache[t] <- mapped
        mapped

/// The Bjolang type of what a member answers. A `ref T` or a `ref readonly T`
/// answer is a `T`, because C# reads it as a copy of the value it refers to.
/// The indexer of a span answers this way, so `(.get_Item s i)` is `s[i]`.
let mapClrResultType (t: Type) : HMType =
    if t.IsByRef then mapClrType (t.GetElementType()) else mapClrType t

/// The Bjolang string type a .NET string type stands for at a call — `string`
/// for `System.String` and an array of them for `string[]` — if it is one.
/// `ForeignTyping.bjolangViewOf` is the same, for the passes after this one.
let clrStringViewOf (t: HMType) : HMType option =
    match t with
    | TCon((Name.Is TypeConstants.ClrStringName), []) -> Some stringType
    | TCon((Name.Is "Array"), [ TCon((Name.Is TypeConstants.ClrStringName), []) ]) -> Some(TCon(Name.ofString "Array", [ stringType ]))
    | _ -> None

/// The element type of a constructed `ReadOnlySpan<T>` or `Span<T>`, and
/// whether it is the read-only one.
let spanElementOf (t: Type) : (Type * bool) option =
    if t.IsGenericType && not t.IsGenericTypeDefinition then
        match t.GetGenericTypeDefinition().FullName with
        | "System.ReadOnlySpan`1" -> Some(t.GetGenericArguments()[0], true)
        | "System.Span`1" -> Some(t.GetGenericArguments()[0], false)
        | _ -> None
    else
        None

/// A member's `[OverloadResolutionPriority]`, 0 when it has none.
let overloadPriority (m: MemberInfo) : int =
    m.GetCustomAttributesData()
    |> Seq.tryPick (fun a ->
        if a.AttributeType.FullName = "System.Runtime.CompilerServices.OverloadResolutionPriorityAttribute" then
            Some(a.ConstructorArguments[0].Value :?> int)
        else
            None)
    |> Option.defaultValue 0

/// C#'s priority rule, applied to applicable candidates before the best one
/// is chosen: of the candidates declared in one type, only those of the
/// highest `[OverloadResolutionPriority]` among them stay.
let keepHighestPriority (memberOf: 'C -> MemberInfo) (candidates: 'C list) : 'C list =
    let priorities = candidates |> List.map (fun c -> c, overloadPriority (memberOf c))

    let highest =
        priorities
        |> List.groupBy (fun (c, _) -> (memberOf c).DeclaringType)
        |> List.map (fun (t, group) -> t, group |> List.map snd |> List.max)
        |> dict

    priorities
    |> List.filter (fun (c, p) -> p = highest[(memberOf c).DeclaringType])
    |> List.map fst

/// The array a span parameter is passed as: `(Array %a)` for a
/// `ReadOnlySpan<T>` or a `Span<T>` as `mapClrType` spells them. A span has
/// no Bjolang type of its own, so a call takes an array where the method takes
/// a span, and C# makes the span over it. Only a parameter is seen this way:
/// a span a method answers is not an array, and is not converted.
let spanArrayViewOf (t: HMType) : HMType option =
    match t with
    | TCon(((Name.Is "System.ReadOnlySpan") | (Name.Is "System.Span")), [ elem ]) -> Some(TCon(Name.ofString "Array", [ elem ]))
    | _ -> None

/// The .NET type a Bjolang type corresponds to, when it has one.
///
/// The inverse of `mapClrType`, and it has to be: overload scoring asks this
/// what an argument *is* before comparing it with a parameter, so a type the
/// two functions disagree about is one that maps in and then fails to match the
/// very parameter it came from.
///
/// `None` covers two very different situations that the callers keep apart: a
/// type that has no .NET counterpart at all (a record this module declared),
/// and one that is simply not known yet (an unresolved metavariable).
let rec tryClrTypeOf (t: HMType) : Type option =
    match pruneLocal t with
    | TCon((Name.Is "Array"), [ elem ]) -> tryClrTypeOf elem |> Option.map (fun e -> e.MakeArrayType())
    | TCon(name, []) ->
        let name = Name.text name

        match nullaryCorrespondence.TryGetValue name with
        | true, clrName -> tryResolveType clrName
        | _ -> tryResolveType name
    | TCon(name, args) ->
        // A constructed generic: resolve the definition by arity and fill it in.
        // The definition is spelled with its arity mark, which the Bjolang name
        // has dropped.
        let clrName =
            match clrOfBjolangGeneric.TryGetValue(Name.text name) with
            | true, full -> full
            // A nested type's name already carries its marks.
            | _ when isNestedClrName (Name.text name) -> Name.text name
            | _ -> $"%s{Name.text name}`%d{args.Length}"

        let resolvedArgs = args |> List.map tryClrTypeOf

        if resolvedArgs |> List.forall Option.isSome then
            tryResolveType clrName
            |> Option.bind (fun def ->
                if def.IsGenericTypeDefinition && def.GetGenericArguments().Length = args.Length then
                    try
                        Some(def.MakeGenericType(resolvedArgs |> List.map Option.get |> Array.ofList))
                    with _ ->
                        None
                else
                    None)
        else
            None
    | TTuple [] -> tryResolveType "System.ValueTuple"
    | TTuple items ->
        let resolved = items |> List.map tryClrTypeOf

        if resolved |> List.forall Option.isSome then
            try
                Some(clrTupleOf (resolved |> List.map Option.get))
            with _ ->
                None
        else
            None
    // A function value is a delegate. `Action` for the interop void, `Func`
    // otherwise — exactly the choice `Codegen.typeToString` makes, because the
    // delegate this answers has to be the one the argument was emitted as.
    // A bjoroutine is a `Func` that returns `ValueTask<T>`, with
    // `ValueTask<Unit>` for void.
    | TFun(args, ret, eff) ->
        let resolvedArgs = args |> List.map tryClrTypeOf
        let isVoid = pruneLocal ret = voidType
        let isAsync = groundEffect eff = EAsync

        if resolvedArgs |> List.forall Option.isSome then
            let argTypes = resolvedArgs |> List.map Option.get

            let name, allTypes =
                if isAsync then
                    let payload = if isVoid then tryResolveType "Bjoml.Unit" else tryClrTypeOf ret

                    match payload with
                    | Some p ->
                        let task = typedefof<System.Threading.Tasks.ValueTask<_>>.MakeGenericType p
                        $"System.Func`%d{args.Length + 1}", argTypes @ [ task ]
                    | None -> "", []
                elif isVoid then
                    (if args.IsEmpty then "System.Action" else $"System.Action`%d{args.Length}"), argTypes
                else
                    match tryClrTypeOf ret with
                    | Some retType -> $"System.Func`%d{args.Length + 1}", argTypes @ [ retType ]
                    | None -> "", []

            if name = "" then
                None
            else
                tryResolveType name
                |> Option.bind (fun def ->
                    if allTypes.IsEmpty then
                        Some def
                    else
                        try
                            Some(def.MakeGenericType(Array.ofList allTypes))
                        with _ ->
                            None)
        else
            None
    | _ -> None

/// Whether `t` is a .NET type that implements `INumber<T>` for itself:
/// `System.Numerics.BigInteger`, `System.Int128`, `System.Decimal` and the
/// others. A literal may take such a type; see `NumericLiteral.isClrNumber`.
let isClrNumber (t: HMType) : bool =
    match pruneLocal t with
    | TCon(name, []) as t ->
        Cache.getOrAdd clrNumbers name (
            fun _ ->
                match tryClrTypeOf t, tryResolveGenericInterface "System.Numerics.INumber" 1 with
                | Some clrType, Some definition ->
                    match tryConstructInterface definition [ clrType ] with
                    | Some constructed -> implementsInterface clrType constructed
                    | None -> false
                | _ -> false
        )
    | _ -> false

do NumericLiteral.isClrNumber <- isClrNumber

/// Is the type still open — a metavariable nothing has pinned down?
let isUnresolved (t: HMType) : bool =
    match pruneLocal t with
    | TMeta _ -> true
    | _ -> false

/// Renders types as Bjolang spells them, for diagnostics.
///
/// Every type in one call shares a naming table, so a variable on both sides of
/// a mismatch is visibly the same variable. An unsolved one is `?a`, `?b`, ...
/// rather than `%a`: a declared type variable and one the compiler is still
/// looking for are different things, and a reader should not have to guess
/// which a name is.
let showTypesTogether (ts: HMType list) : string list =
    let names = System.Collections.Generic.Dictionary<int, string>()

    // Find all type names that are defined in multiple modules. We will prefix these specific types with their directory name in error messages so the user can tell them apart.
    let ambiguous =
        let keys = System.Collections.Generic.HashSet<string>()

        let rec collect t =
            match pruneLocal t with
            | TCon(name, args) ->
                keys.Add(Name.text name) |> ignore
                List.iter collect args
            | TFun(args, ret, _) -> List.iter collect (ret :: args)
            | TTuple items -> List.iter collect items
            | TAssoc(_, _, impl) -> collect impl
            | _ -> ()

        ts |> List.iter collect

        keys
        |> Seq.filter Naming.isModuleKey
        |> Seq.groupBy Naming.showTypeName
        |> Seq.filter (fun (_, group) -> Seq.length group > 1)
        |> Seq.collect snd
        |> Set.ofSeq

    let showName (name: string) =
        if isNestedClrName name then
            showNestedClrName name
        elif Set.contains name ambiguous then
            Naming.showQualifiedTypeName name
        else
            Naming.showTypeName name

    let nameOf (id: int) =
        match names.TryGetValue id with
        | true, n -> n
        | _ ->
            let i = names.Count
            let n = "?" + string (char (int 'a' + i % 26)) + (if i < 26 then "" else string (i / 26))
            names[id] <- n
            n

    let rec go (t: HMType) : string =
        match pruneLocal t with
        | TCon((Name.Is "Array"), [ e ]) -> $"(Array %s{go e})"
        // A trait object type is printed back as originally written, e.g.
        // `(dyn Foldable #:item int)`. Matched before the cases below because a
        // trait without associated types has an empty argument list and would
        // otherwise be formatted as its internal name.
        | TCon(name, args) when Naming.isDynType (Name.text name) ->
            let assocs =
                List.zip (Naming.dynAssocNamesOf (Name.text name)) args
                |> List.collect (fun (assocName, t) -> [ "#:" + assocName; go t ])

            "(" + String.Join(" ", "dyn" :: (Naming.dynTraitOf (Name.text name)).Value :: assocs) + ")"
        // Spelled as a signature spells it, which is not always the name the
        // constructor carries: `char` is `TCon("Char")` and `void` is
        // `TCon("Unit")`.
        | TCon(name, []) ->
            match name with
            | (Name.Is "System.Int32") -> "int"
            | (Name.Is "System.Int64") -> "long"
            | (Name.Is "System.Int16") -> "short"
            | (Name.Is "System.UInt16") -> "ushort"
            | (Name.Is "System.UInt32") -> "uint"
            | (Name.Is "System.UInt64") -> "ulong"
            | (Name.Is "System.Double") -> "double"
            | (Name.Is "System.Single") -> "float"
            | (Name.Is "System.Decimal") -> "decimal"
            | (Name.Is "System.Numerics.BigInteger") -> "bigint"
            | (Name.Is "Bjolang.Runtime.BjoRational") -> "rational"
            | (Name.Is "System.Int128") -> "int128"
            | (Name.Is "System.UInt128") -> "uint128"
            | (Name.Is "String") -> "string"
            | (Name.Is "System.Boolean") -> "bool"
            | (Name.Is "System.Byte") -> "byte"
            | (Name.Is "System.Object") -> "object"
            | (Name.Is "System.Void")
            | (Name.Is "Unit") -> "void"
            | (Name.Is "Char") -> "char"
            // A declared type is keyed by the module that declared it, and the
            // reader is shown both halves: `Banana` alone is no answer when
            // the other side of the mismatch is somebody else's `Banana`.
            | other -> showName (Name.text other)
        | TCon(name, args) ->
            "(" + showName (Name.text name) + " " + String.Join(" ", args |> List.map go) + ")"
        | TFun(args, ret, eff) -> "(" + arrowHead eff + " " + String.Join(" ", (args @ [ ret ]) |> List.map go) + ")"
        | TTuple items -> "(Tuple " + String.Join(" ", items |> List.map go) + ")"
        | TVar n -> "%" + (Name.text n).TrimStart('\'')
        | TMeta m -> nameOf m.Id
        | TAssoc(tn, an, impl) -> $"(assoc %s{Name.text tn} %s{Name.text an} %s{go impl})"
        | TNum(carrier, unit) ->
            let unitMeta (c: Units.UnitCell) = "%?" + string c.UId
            // A carrier that is a variable is spelled as it is written.
            let head = match carrier with TVar _ -> "num " | _ -> ""
            $"(%s{head}%s{go carrier} %s{Units.toStringWith UnitTable.nameOfKey unitMeta unit})"

    ts |> List.map go

let showType (t: HMType) : string =
    showTypesTogether [ t ] |> List.head

/// A .NET type for a diagnostic. A constructed generic's `FullName` names
/// every argument's assembly, and a nested type's holds `+` and arity marks, so
/// those are shown as Bjolang writes them.
let showClrType (t: Type) : string =
    if t.IsNested || (t.IsGenericType && not t.IsGenericTypeDefinition) then
        showType (mapClrType t)
    else
        t.FullName

/// Which half of a type's surface a member lookup searches. Named here because
/// both resolvers below ask the question, and they have to ask it the same way.
let private instanceFlags = BindingFlags.Public ||| BindingFlags.Instance
let private staticFlags = BindingFlags.Public ||| BindingFlags.Static

// ---------------------------------------------------------------------------
// C# signatures, for diagnostics
// ---------------------------------------------------------------------------

/// A type as C# source spells it, short: `int`, `Dictionary<TKey, TValue>`.
let rec csharpTypeName (t: Type) : string =
    if t.IsByRef || t.IsPointer then
        csharpTypeName (t.GetElementType()) + (if t.IsPointer then "*" else "")
    elif t.IsArray then
        csharpTypeName (t.GetElementType()) + "[]"
    elif t.IsGenericParameter then
        t.Name
    elif t.IsGenericType then
        let baseName =
            match t.Name.IndexOf '`' with
            | -1 -> t.Name
            | i -> t.Name.Substring(0, i)

        let args = t.GetGenericArguments() |> Array.map csharpTypeName |> String.concat ", "
        $"%s{baseName}<%s{args}>"
    else
        match t.FullName with
        | "System.Void" -> "void"
        | "System.Boolean" -> "bool"
        | "System.Int32" -> "int"
        | "System.Int64" -> "long"
        | "System.Int16" -> "short"
        | "System.UInt16" -> "ushort"
        | "System.UInt32" -> "uint"
        | "System.UInt64" -> "ulong"
        | "System.Byte" -> "byte"
        | "System.SByte" -> "sbyte"
        | "System.Double" -> "double"
        | "System.Single" -> "float"
        | "System.Char" -> "char"
        | "System.String" -> "string"
        | "System.Object" -> "object"
        | _ -> t.Name

/// `out`, `ref`, `in` or nothing, as C# writes a parameter's passing mode.
let private parameterMode (p: ParameterInfo) : string =
    if not p.ParameterType.IsByRef then ""
    elif p.IsOut then "out "
    elif p.IsIn then "in "
    else "ref "

/// A method's C# signature, e.g. `bool Int32.TryParse(string s, out int result)`.
let csharpSignature (m: MethodBase) : string =
    let ps =
        m.GetParameters()
        |> Array.map (fun p -> $"%s{parameterMode p}%s{csharpTypeName p.ParameterType} %s{p.Name}")
        |> String.concat ", "

    let typeArgs =
        if m.IsGenericMethodDefinition then
            "<" + (m.GetGenericArguments() |> Array.map (fun a -> a.Name) |> String.concat ", ") + ">"
        else
            ""

    let owner = csharpTypeName m.DeclaringType

    match m with
    | :? MethodInfo as mi -> $"%s{csharpTypeName mi.ReturnType} %s{owner}.%s{m.Name}%s{typeArgs}(%s{ps})"
    | _ -> $"%s{owner}(%s{ps})"

/// Why methods of this name are missing from the callable ones, if they are:
/// a byref parameter excludes a method from resolution by argument types.
let private byrefNote (methods: MethodBase seq) : string =
    let excluded =
        methods
        |> Seq.filter (fun m -> m.GetParameters() |> Array.exists (fun p -> p.ParameterType.IsByRef || p.ParameterType.IsPointer))
        |> List.ofSeq

    if excluded.IsEmpty then
        ""
    else
        let hasRef =
            excluded
            |> List.exists (fun m ->
                m.GetParameters() |> Array.exists (fun p -> p.ParameterType.IsByRef && not p.IsOut || p.ParameterType.IsPointer))

        let shown = excluded |> List.map (fun m -> "    " + csharpSignature m) |> String.concat "\n"

        let advice =
            if hasRef then
                "An out parameter is imported by declaring it (out T) in the signature. ref, in and pointer parameters are not supported: a method with one needs a C# shim that takes and returns plain values (Socket.ReceiveMessageFrom is such a method)."
            else
                "An out parameter is imported by declaring it (out T) in the signature, in the position C# has it."

        $"\n  These overloads have byref parameters and are not considered:\n%s{shown}\n  %s{advice}"

// ---------------------------------------------------------------------------
// Generic methods
// ---------------------------------------------------------------------------
//
// A generic method's type arguments have to come from somewhere, and the answer
// is the signature the import declares. `(import/extern (seq-append (: System.Linq.Enumerable.Append
// (-> (Seq %a) %a (Seq %a)))))` says what the alias means in Bjolang; matching
// that against the method's own `(IEnumerable<T>, T) -> IEnumerable<T>` solves `T` to `%a`, once,
// at the import. Every call site is then an ordinary polymorphic call: the
// signature is instantiated with fresh metavariables, the arguments unify with
// it, and the *same* substitution says what to write between the angle brackets.
//
// So nothing here infers anything a Bjolang programmer did not write down, and
// the type arguments are known before code generation rather than left to C#'s
// own inference — which is the same discipline the non-generic path follows for
// overloads.

/// Solves a generic method's type parameters by matching its own signature
/// against a declared one.
///
/// One-way: only the names in `typeParams` are solved for. The declared side is
/// fixed, so a type variable of the *signature* stands for itself and has to
/// meet the same variable on the other side.
let rec private solveTypeParams
    (typeParams: Set<Name>)
    (solution: Map<Name, HMType>)
    (fromMethod: HMType)
    (declared: HMType)
    : Map<Name, HMType> option =

    match fromMethod, declared with
    | TVar v, _ when typeParams.Contains v ->
        match Map.tryFind v solution with
        // A type parameter used twice has to mean the same thing both times,
        // which is what makes `(-> (Set %a) %a (Set %a))` reject a signature
        // whose element type disagrees with its set's.
        | Some existing -> if existing = declared then Some solution else None
        | None -> Some(Map.add v declared solution)
    | TVar a, TVar b -> if a = b then Some solution else None
    // A span parameter is declared as the array it is passed as.
    | TCon(((Name.Is "System.ReadOnlySpan") | (Name.Is "System.Span")), [ x ]), TCon((Name.Is "Array"), [ y ]) ->
        solveTypeParams typeParams solution x y
    | TCon(n, xs), TCon(m, ys) when n = m && xs.Length = ys.Length ->
        List.zip xs ys
        |> List.fold (fun acc (x, y) -> acc |> Option.bind (fun s -> solveTypeParams typeParams s x y)) (Some solution)
    | TFun(xs, r1, _), TFun(ys, r2, _) when xs.Length = ys.Length ->
        List.zip (r1 :: xs) (r2 :: ys)
        |> List.fold (fun acc (x, y) -> acc |> Option.bind (fun s -> solveTypeParams typeParams s x y)) (Some solution)
    | TTuple xs, TTuple ys when xs.Length = ys.Length ->
        List.zip xs ys
        |> List.fold (fun acc (x, y) -> acc |> Option.bind (fun s -> solveTypeParams typeParams s x y)) (Some solution)
    | a, b -> if a = b then Some solution else None

/// What a resolved generic method tells the rest of the compiler.
type ResolvedGenericMethod =
    { /// The method's type parameters, in the order C# writes them between the
      /// angle brackets, each solved to a Bjolang type in terms of the declared
      /// signature's own variables.
      TypeArguments: HMType list
      /// For a static member of a generic type: the type's own type
      /// arguments, solved the same way. C# writes them after the type name,
      /// as in `ReadOnlyMemory<T>.Empty`. Empty for every other member: an
      /// instance member gets them from its receiver.
      DeclaringTypeArguments: HMType list
      /// The parameter types as the *declaration* has them, receiver excluded.
      /// Not the method's own: they are the same types, and these are the ones
      /// a call site unifies against.
      ParameterTypes: HMType list
      /// The method's own return type, with the type arguments substituted in.
      ///
      /// The same as the declared one but for a method that answers nothing:
      /// `void` in a signature is the *unit*, and what a void call has is the
      /// interop void, which no value can be. Taking the method's answer here
      /// is what keeps `(setbuilder-add! b x)` a statement rather than a value
      /// of a type C# has no way to produce.
      ReturnType: HMType
      DeclaringType: string
      Name: string
      IsStatic: bool
      /// The parameters, by index among the method's own, that the method
      /// takes as a .NET string, or an array of them, where the declaration
      /// has a Bjolang one. Each with its .NET type, for the call to convert
      /// the argument to.
      StringIns: (int * HMType) list
      /// The method's .NET result, when it is a .NET string or an array of
      /// them that the declaration has as a Bjolang one. The call converts it.
      /// `ReturnType` is then the declared Bjolang type.
      StringResult: HMType option
      /// The generic method definition chosen, on the type as named (a
      /// generic type definition for a member of one).
      Member: MethodInfo }

/// Every public method of this name that is a generic definition.
let private genericMethods (t: Type) (name: string) (flags: BindingFlags) =
    t.GetMethods flags
    |> Array.filter (fun m ->
        m.Name = name
        && m.IsGenericMethodDefinition
        && not (m.GetParameters() |> Array.exists (fun p -> p.ParameterType.IsByRef || p.ParameterType.IsPointer)))
    |> Array.toList

/// Does this member consist *only* of generic definitions?
///
/// The question decides which resolution a call takes, and it is asked of the
/// whole method group rather than per call: a name that has an ordinary
/// overload keeps resolving by argument types, exactly as before.
let isGenericOnlyMethod (isStatic: bool) (t: Type) (name: string) : bool =
    let flags = if isStatic then staticFlags else instanceFlags
    let all = t.GetMethods flags |> Array.filter (fun m -> m.Name = name)

    not (Array.isEmpty all) && all |> Array.forall (fun m -> m.IsGenericMethodDefinition)

/// The Bjolang type of a `CancellationToken`, as `mapClrType` spells it.
///
/// Named once because two places have to agree on it: the resolver, which
/// appends it to the argument types so that the token-taking overload is the
/// one selected, and the emitter, which fills the argument in.
let cancellationTokenType : HMType = TCon(Name.ofString "System.Threading.CancellationToken", [])

/// What `await`ing this .NET type produces, or `None` if it is not awaitable.
///
/// Deliberately by name rather than by "has a GetAwaiter": the four types below
/// are what the BCL's async surface actually returns, and accepting a custom
/// awaitable would mean accepting one whose awaiter BjoML's builder may not be
/// able to drive.
///
/// A non-generic `Task` produces nothing, which is `void` here — the same thing
/// a `void` method's call has, so an awaited call performed for its effect is
/// statement-shaped exactly like an ordinary one.
///
/// `ValueTask` is accepted for the direct call and only for that. It may be
/// consumed once, so it can never become an event; §7.2's third rule is
/// enforced where `task->event` is, not here.
let awaitedResultType (t: Type) : HMType option =
    if t.IsGenericType then
        match t.GetGenericTypeDefinition().FullName with
        | "System.Threading.Tasks.Task`1"
        | "System.Threading.Tasks.ValueTask`1" -> Some(mapClrType (t.GetGenericArguments()[0]))
        | _ -> None
    else
        match t.FullName with
        | "System.Threading.Tasks.Task"
        | "System.Threading.Tasks.ValueTask" -> Some voidType
        | _ -> None

/// Resolves a generic method against the signature its import declared.
///
/// `declaredParams`/`declaredReturn` are the *caller's* view with the receiver
/// already removed, so an instance member is resolved in its own parameters
/// exactly as a static one is.
///
/// For an `#:async` import, `awaited` is set: the declared result is what the
/// method's Task answers, and a method that answers no Task does not fit. For
/// an import that threads the ambient token, `threadsToken` is set: the method
/// takes a `CancellationToken` after the declared parameters, which nobody
/// writes. Neither changes what the caller sees, so `ParameterTypes` is the
/// declared parameters and `ReturnType` the awaited answer.
///
/// A member of a generic type definition, as `ReadOnlyMemory<T>.Slice`, is
/// resolved here too, whether or not the method itself is generic:
/// - The type's own parameters are solved with the method's.
/// - `declaredReceiver` is the declared type of an instance member's
///   receiver. It is matched against the type, so it can give the type's
///   parameters.
/// - A static member must get all of the type's parameters from the
///   signature. They are in `DeclaringTypeArguments`.
let resolveGenericMethod
    (where: string)
    (isStatic: bool)
    (t: Type)
    (name: string)
    (declaredReceiver: HMType option)
    (declaredParams: HMType list)
    (declaredReturn: HMType)
    (awaited: bool)
    (threadsToken: bool)
    : ResolvedGenericMethod =

    let flags = if isStatic then staticFlags else instanceFlags

    let candidates =
        if t.IsGenericTypeDefinition then
            t.GetMethods flags
            |> Array.filter (fun m ->
                m.Name = name
                && not (m.GetParameters() |> Array.exists (fun p -> p.ParameterType.IsByRef || p.ParameterType.IsPointer)))
            |> Array.toList
        else
            genericMethods t name flags

    let typeLevelParams =
        if t.IsGenericTypeDefinition then
            t.GetGenericArguments() |> Array.map (fun p -> Name.ofString("'" + p.Name)) |> Array.toList
        else
            []

    let receiverPairs =
        match declaredReceiver with
        | Some recv when t.IsGenericTypeDefinition -> [ mapClrType t, recv ]
        | _ -> []

    if candidates.IsEmpty then
        let note =
            t.GetMethods flags
            |> Seq.filter (fun m -> m.Name = name && m.IsGenericMethodDefinition)
            |> Seq.cast<MethodBase>
            |> byrefNote

        let kind = if t.IsGenericTypeDefinition then "" else "generic "
        failwithf $"Type Error at %s{where}: '%s{csharpTypeName t}' has no %s{kind}method named '%s{name}'.%s{note}"

    /// How many of a method's parameters a call is obliged to pass.
    ///
    /// A trailing optional parameter may be left out — that is what C# does at
    /// its own call sites, and the emitted call leaves it out the same way — so
    /// a signature declaring fewer arguments than the method takes is right
    /// rather than wrong, as long as everything it omits has a default. It is
    /// how a comparer-taking factory is imported without a comparer.
    let requiredCount (m: MethodInfo) =
        let ps = m.GetParameters()

        let rec countFrom i =
            if i > 0 && ps[i - 1].IsOptional then countFrom (i - 1) else i

        countFrom ps.Length

    // What the method is matched against: the declared parameters, and the
    // token after them when one is threaded.
    let matchedParams =
        if threadsToken then declaredParams @ [ cancellationTokenType ] else declaredParams

    let byArity =
        candidates
        |> List.filter (fun m ->
            matchedParams.Length <= m.GetParameters().Length
            && matchedParams.Length >= requiredCount m)

    if byArity.IsEmpty then
        let arities =
            candidates
            |> List.map (fun m ->
                let total = m.GetParameters().Length
                let required = requiredCount m
                if required = total then string total else $"%d{required} to %d{total}")
            |> List.distinct
            |> List.sort

        let shownArities = String.Join(" or ", arities)

        let token = if threadsToken then ", and a CancellationToken after them for the ambient one" else ""

        failwithf
            $"Type Error at %s{where}: '%s{t.FullName}.%s{name}' takes %s{shownArities} argument(s), but the declared signature has %d{declaredParams.Length}%s{token}."

    let attempt (m: MethodInfo) =
        let methodLevelParams =
            if m.IsGenericMethodDefinition then
                m.GetGenericArguments() |> Array.map (fun p -> Name.ofString("'" + p.Name)) |> Array.toList
            else
                []

        let typeParams = Set.ofList (typeLevelParams @ methodLevelParams)

        // Only as many as were declared: the rest are optional and the call
        // simply leaves them out.
        let methodParams =
            m.GetParameters()
            |> Array.map (fun p -> mapClrType p.ParameterType)
            |> Array.toList
            |> List.truncate matchedParams.Length

        // What the call answers: for an awaited call, what the Task answers.
        // A method that answers no Task is marked by a type no declaration
        // can name, so it fits nothing.
        let methodReturn =
            if awaited then
                awaitedResultType m.ReturnType |> Option.defaultValue (TCon(Name.ofString "<not a task>", []))
            else
                mapClrResultType m.ReturnType

        // A method that answers nothing is declared `void`, which in a Bjolang
        // signature is the unit — there is no way to write the interop void, and
        // no reason to want one. The allowance is *only* here, at the method's
        // own answer: inside a parameter it would equate `Action<T>` with
        // `(-> %a void)`, which are two different delegates, and the mismatch
        // would surface as C# that does not compile rather than as a type error.
        let declaredReturn =
            if methodReturn = voidType && declaredReturn = unitType then
                voidType
            else
                declaredReturn

        // A .NET string, or an array of them, is declared as the Bjolang one,
        // as for an ordinary import, and the call converts it. Only where it is
        // the whole parameter or the whole result: one inside another type
        // stays a .NET string, as `bjolangViewOf` has it.
        let viewed (fromMethod: HMType) (declared: HMType) = clrStringViewOf fromMethod = Some declared

        let stringIns =
            List.zip methodParams (List.truncate methodParams.Length matchedParams)
            |> List.indexed
            |> List.choose (fun (i, (fromMethod, declared)) ->
                if viewed fromMethod declared then Some(i, fromMethod) else None)

        let stringResult =
            if viewed methodReturn declaredReturn then Some methodReturn else None

        // A declared `Span<T>` fits a `ReadOnlySpan<T>` parameter, by C#'s
        // implicit conversion.
        let asParameter (fromMethod: HMType) (declared: HMType) =
            match fromMethod, declared with
            | TCon((Name.Is "System.ReadOnlySpan" as ro), [ _ ]), TCon((Name.Is "System.Span"), [ y ]) -> TCon(ro, [ y ])
            | _ -> declared

        let solved =
            receiverPairs
            @ [ methodReturn, declaredReturn ]
            @ List.map2 (fun fromMethod declared -> fromMethod, asParameter fromMethod declared) methodParams (List.truncate methodParams.Length matchedParams)
            |> List.fold
                (fun acc (fromMethod, declared) ->
                    if viewed fromMethod declared then
                        acc
                    else
                        acc |> Option.bind (fun s -> solveTypeParams typeParams s fromMethod declared))
                (Some Map.empty)

        match solved with
        | None -> None
        | Some solution ->
            // The method's own parameters, then the type's when C# has to
            // write them: for a static member only.
            let wanted =
                methodLevelParams @ (if isStatic then typeLevelParams else [])

            let ordered = wanted |> List.map (fun p -> Map.tryFind p solution)

            let returnType =
                match stringResult with
                | Some _ -> declaredReturn
                | None -> substTypeVars solution methodReturn

            // Every type parameter has to be pinned by the signature. One the
            // signature never mentions is one nothing could write between the
            // angle brackets, and inventing an answer is exactly the guessing
            // this design does not do.
            if ordered |> List.forall Option.isSome then
                let solvedArgs = ordered |> List.map Option.get
                let methodArgs = List.truncate methodLevelParams.Length solvedArgs
                let typeArgs = List.skip methodLevelParams.Length solvedArgs
                Some(m, (methodArgs, typeArgs, returnType, stringIns, stringResult))
            else
                None

    let describeMethod (m: MethodInfo) =
        let ps =
            m.GetParameters()
            |> Array.map (fun p -> showType (mapClrType p.ParameterType))
            |> String.concat " "

        "  (-> " + ps + " " + showType (mapClrType m.ReturnType) + ")"

    // A declared array fits a method's array, `ReadOnlySpan<T>` and `Span<T>`
    // alike, and a declared `Span<T>` fits both spans. Of those that fit, the
    // ones with the fewest conversions are kept, and an array for a writable
    // span counts more than one for a read-only span: as the ordinary path
    // scores them, and as C# prefers them.
    let spanCost (m: MethodInfo) =
        let spanKind (t: Type) =
            if t.IsGenericType then
                match t.GetGenericTypeDefinition().FullName with
                | "System.ReadOnlySpan`1" -> Some true
                | "System.Span`1" -> Some false
                | _ -> None
            else
                None

        Seq.zip (m.GetParameters() |> Array.truncate matchedParams.Length) matchedParams
        |> Seq.sumBy (fun (p, declared) ->
            match spanKind p.ParameterType, declared with
            | Some true, TCon((Name.Is "Array"), _) -> 1
            | Some false, TCon((Name.Is "Array"), _) -> 2
            | Some true, TCon((Name.Is "System.Span"), _) -> 1
            | _ -> 0)

    // Then, of those, the ones that leave out fewest optional parameters, as
    // C# prefers a candidate that needs no default filled in.
    let fitting =
        match byArity |> List.choose attempt with
        | [] | [ _ ] as few -> few
        | several ->
            let keepCheapest cost candidates =
                let cheapest = candidates |> List.map (fun (m, _) -> cost m) |> List.min
                candidates |> List.filter (fun (m, _) -> cost m = cheapest)

            several
            |> keepHighestPriority (fun (m: MethodInfo, _) -> m :> MemberInfo)
            |> keepCheapest spanCost
            |> keepCheapest (fun (m: MethodInfo) -> m.GetParameters().Length)

    match fitting with
    | [ (m, (typeArgs, declaringTypeArgs, returnType, stringIns, stringResult)) ] ->
        { TypeArguments = typeArgs
          DeclaringTypeArguments = declaringTypeArgs
          ParameterTypes = declaredParams
          ReturnType = returnType
          DeclaringType = t.FullName
          Name = name
          IsStatic = isStatic
          StringIns = stringIns
          StringResult = stringResult
          Member = m }
    | [] ->
        let declaredShown =
            showType (tfun declaredParams declaredReturn)

        let shapes = byArity |> List.map describeMethod |> String.concat "\n"

        failwithf
            $"Type Error at %s{where}: the declared signature %s{declaredShown} does not match '%s{t.FullName}.%s{name}'. Its shape is:\n%s{shapes}\nA generic method's type arguments come from the signature, so the two have to agree exactly — a type variable of the signature stands for one of the method's."
    | several ->
        let shapes =
            several |> List.map (fun (m, _) -> describeMethod m) |> String.concat "\n"

        failwithf
            $"Type Error at %s{where}: '%s{t.FullName}.%s{name}' is ambiguous — the declared signature fits more than one of its overloads:\n%s{shapes}"

/// For a method group that has both generic definitions and ordinary
/// overloads: the generic definition the declared signature names, if it
/// names one.
///
/// `Vector256.Create` is such a group. It has `Create(double)` and the other
/// concrete overloads, and `Create<T>(T)` and `Create<T>(T[], int)`. A call
/// site resolves only among the ordinary overloads, so without this an
/// import of `(-> %a (Vector256 %a))` met `Create(int)` at an int argument,
/// and `(-> (Array double) int (Vector256 double))` met nothing at all.
///
/// An ordinary overload whose parameters and return are exactly the declared
/// ones keeps the import on the call-site path, as before. Otherwise the
/// generic definition is used when exactly one fits the signature.
let tryResolveMixedGenericMethod
    (where: string)
    (isStatic: bool)
    (t: Type)
    (name: string)
    (declaredParams: HMType list)
    (declaredReturn: HMType)
    (awaited: bool)
    (threadsToken: bool)
    : ResolvedGenericMethod option =

    let flags = if isStatic then staticFlags else instanceFlags
    let all = t.GetMethods flags |> Array.filter (fun m -> m.Name = name)
    let generic, ordinary = all |> Array.partition (fun m -> m.IsGenericMethodDefinition)

    let sameType (fromMethod: HMType) (declared: HMType) =
        fromMethod = declared || clrStringViewOf fromMethod = Some declared

    // An ordinary overload is matched as the generic ones are: with the token
    // after the declared parameters, and by what its Task answers.
    let matchedParams =
        if threadsToken then declaredParams @ [ cancellationTokenType ] else declaredParams

    let exactOrdinary (m: MethodInfo) =
        let ps = m.GetParameters() |> Array.map (fun p -> mapClrType p.ParameterType) |> Array.toList

        let ret =
            if awaited then awaitedResultType m.ReturnType else Some(mapClrResultType m.ReturnType)

        ps.Length = matchedParams.Length
        && List.forall2 sameType ps matchedParams
        && (match ret with
            | Some ret -> sameType ret declaredReturn || (ret = voidType && declaredReturn = unitType)
            | None -> false)

    if generic.Length = 0 || ordinary.Length = 0 || ordinary |> Array.exists exactOrdinary then
        None
    else
        try
            Some(resolveGenericMethod where isStatic t name None declaredParams declaredReturn awaited threadsToken)
        with _ ->
            None

// ---------------------------------------------------------------------------
// Out parameters
// ---------------------------------------------------------------------------
//
// An import that declares `(out T)` is resolved here, once, against its whole
// declared signature — the same discipline as a generic method, and for the
// same reason: the declaration is the only thing that says which overload is
// meant. `Math.DivRem(int, int)` and `Math.DivRem(int, int, out int)` share a
// name and differ only in the out, so resolution by the call's arguments could
// not tell them apart.

/// What an out import resolves to.
type ResolvedOutMethod =
    { /// The method's own type parameters, solved. Empty for a non-generic one.
      TypeArguments: HMType list
      /// The parameters that are not outs, receiver excluded, as declared.
      ParameterTypes: HMType list
      /// Out types as declared.
      Outs: ExternOuts
      /// The method chosen: a generic definition when it is generic.
      Member: MethodInfo }

/// `[MaybeNullWhen(false)]` or `[NotNullWhen(true)]`: the out holds nothing
/// usable when the method returns false.
let private isGarbageOnFalse (p: ParameterInfo) : bool =
    p.GetCustomAttributesData()
    |> Seq.exists (fun a ->
        let flag =
            if a.ConstructorArguments.Count = 1 then
                match a.ConstructorArguments[0].Value with
                | :? bool as b -> Some b
                | _ -> None
            else
                None

        match a.AttributeType.FullName, flag with
        | "System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute", Some false -> true
        | "System.Diagnostics.CodeAnalysis.NotNullWhenAttribute", Some true -> true
        | _ -> false)

/// Resolves an import whose signature declares `(out T)` parameters.
///
/// `declaredParams` are the method's own parameters in C# order, receiver
/// excluded, each flagged when it was declared `(out T)`. `declaredReceiver`
/// is the receiver's declared type for an instance method.
let resolveOutMethod
    (where: string)
    (isStatic: bool)
    (t: Type)
    (name: string)
    (declaredReceiver: HMType option)
    (declaredParams: (HMType * bool) list)
    (declaredResult: HMType)
    : ResolvedOutMethod =

    let fail (m: MethodBase) (reason: string) : 'a =
        failwithf $"Type Error at %s{where}: %s{reason}\n  C# signature: %s{csharpSignature m}"

    if t.IsGenericTypeDefinition && isStatic then
        failwithf
            $"Type Error at %s{where}: '%s{name}' is a static method of the generic type '%s{csharpTypeName t}', which import/extern cannot name. Only an instance method of a generic type is reachable, through its receiver."

    let flags = if isStatic then staticFlags else instanceFlags

    let candidates =
        t.GetMethods flags |> Array.filter (fun m -> m.Name = name) |> List.ofArray

    if candidates.IsEmpty then
        let kind = if isStatic then "static" else "instance"
        failwithf $"Type Error at %s{where}: '%s{t.FullName}' has no public %s{kind} method named '%s{name}'."

    let declaredCount = declaredParams.Length

    /// Rules 2, 3 and 4: the declared outs line up with the method's out
    /// parameters, one for one.
    let shapeOf (m: MethodInfo) : Result<unit, string> =
        let ps = m.GetParameters()

        if ps.Length <> declaredCount then
            Error
                $"Every out parameter must be declared: the method takes %d{ps.Length} parameter(s), outs included, and the declaration has %d{declaredCount}."
        else
            List.zip (List.ofArray ps) declaredParams
            |> List.indexed
            |> List.tryPick (fun (i, (p, (_, declaredOut))) ->
                let byref = p.ParameterType.IsByRef
                let isOut = byref && p.IsOut

                if p.ParameterType.IsPointer then
                    Some $"Ref parameters are not supported: parameter %d{i + 1} '%s{p.Name}' is a pointer. A method with one needs a C# shim."
                elif byref && not isOut && declaredOut then
                    Some
                        $"(out T) matches only an out parameter: parameter %d{i + 1} '%s{p.Name}' is %s{(parameterMode p).Trim()}, not out."
                elif byref && not isOut then
                    Some
                        $"Ref parameters are not supported: parameter %d{i + 1} '%s{p.Name}' is %s{(parameterMode p).Trim()}. A method with a ref or in parameter needs a C# shim that takes and returns plain values (Socket.ReceiveMessageFrom is such a method)."
                elif isOut && not declaredOut then
                    Some
                        $"Every out parameter must be declared: parameter %d{i + 1} '%s{p.Name}' is out, and the declaration has an ordinary parameter there. Write (out %s{showType (mapClrType (p.ParameterType.GetElementType()))}) in its place."
                elif declaredOut && not isOut then
                    Some
                        $"(out T) matches only an out parameter: parameter %d{i + 1} '%s{p.Name}' is an ordinary one."
                else
                    None)
            |> function
                | Some reason -> Error reason
                | None -> Ok()

    let typeLevelParams =
        if t.IsGenericTypeDefinition then
            t.GetGenericArguments() |> Array.map (fun p -> Name.ofString("'" + p.Name)) |> Set.ofArray
        else
            Set.empty

    let solveAll typeParams solution pairs =
        pairs
        |> List.fold
            (fun acc (fromMethod, declared) -> acc |> Option.bind (fun s -> solveTypeParams typeParams s fromMethod declared))
            (Some solution)

    let parameterMismatch = "The declared parameter types"

    let showTogether (a: HMType) (b: HMType) =
        match showTypesTogether [ a; b ] with
        | [ x; y ] -> x, y
        | _ -> showType a, showType b

    /// Rules 5, 6 and 7, and the types: everything but the shape.
    let attempt (m: MethodInfo) : Result<ResolvedOutMethod, string> =
        let ps = m.GetParameters()

        let typeParams =
            if m.IsGenericMethodDefinition then
                m.GetGenericArguments()
                |> Array.map (fun p -> Name.ofString("'" + p.Name))
                |> Set.ofArray
                |> Set.union typeLevelParams
            else
                typeLevelParams

        let paramPairs =
            List.zip (List.ofArray ps) declaredParams
            |> List.map (fun (p, (declared, isOut)) ->
                let own =
                    if p.ParameterType.IsByRef then p.ParameterType.GetElementType() else p.ParameterType

                let own = mapClrType own

                // A .NET string parameter is declared as the Bjolang string
                // the call converts; see `StringIns`.
                if not isOut && clrStringViewOf own = Some declared then declared, declared else own, declared)

        let receiverPairs =
            match declaredReceiver with
            | Some recv -> [ mapClrType t, recv ]
            | None -> []

        match solveAll typeParams Map.empty (receiverPairs @ paramPairs) with
        | None ->
            let own =
                (receiverPairs @ paramPairs) |> List.map fst

            let declared = (receiverPairs @ paramPairs) |> List.map snd

            let shownOwn, shownDeclared =
                showTogether (TTuple own) (TTuple declared)

            Error $"%s{parameterMismatch} %s{shownDeclared} do not match the method's %s{shownOwn}."
        | Some solution ->
            let outIndices =
                ps
                |> Array.indexed
                |> Array.filter (fun (_, p) -> p.ParameterType.IsByRef)
                |> Array.map fst
                |> List.ofArray

            let outOwn =
                outIndices |> List.map (fun i -> mapClrType (ps[i].ParameterType.GetElementType()))

            let outDeclared = outIndices |> List.map (fun i -> fst declaredParams[i])
            let methodReturn = mapClrType m.ReturnType
            let returnsVoid = m.ReturnType = typeof<Void>
            let returnsBool = m.ReturnType = typeof<bool>

            let bundle (items: HMType list) =
                match items with
                | [ one ] -> one
                | many -> TTuple many

            let tupleElements = (if returnsVoid then [] else [ methodReturn ]) @ outOwn

            let declaresOption =
                match declaredResult with
                | TCon((Name.Is "Option"), [ _ ]) -> true
                | _ -> false

            let form, expected =
                if declaresOption && returnsBool then
                    OutOption, TCon(Name.ofString "Option", [ bundle outOwn ])
                else
                    OutTuple, bundle tupleElements

            let garbage =
                outIndices |> List.filter (fun i -> isGarbageOnFalse ps[i])

            match solveAll typeParams solution [ expected, declaredResult ] with
            | None when declaresOption && not returnsBool ->
                Error
                    $"The Option form needs a bool return: the declared result %s{showType declaredResult} is the Option form, and the method returns %s{csharpTypeName m.ReturnType}. Declare the tuple form, %s{showType (bundle tupleElements)}."
            | None ->
                let formName = if form = OutOption then "Option" else "tuple"
                let shownExpected, shownDeclared = showTogether expected declaredResult

                Error
                    $"The declared result must be exactly what the form produces: the %s{formName} form of this method produces %s{shownExpected}, and the declaration says %s{shownDeclared}. The result is checked, never rewritten."
            | Some _ when form = OutTuple && not garbage.IsEmpty ->
                let names = garbage |> List.map (fun i -> $"'%s{ps[i].Name}'") |> String.concat ", "
                let optionShape = showType (TCon(Name.ofString "Option", [ bundle outDeclared ]))

                Error
                    $"An out that is garbage on false forces the Option form: %s{names} is marked [MaybeNullWhen(false)] or [NotNullWhen(true)], so it holds nothing usable when the method returns false. Declare the result as %s{optionShape}."
            | Some solution ->
                let methodTypeArgs =
                    if m.IsGenericMethodDefinition then
                        m.GetGenericArguments() |> Array.map (fun p -> Map.tryFind (Name.ofString("'" + p.Name)) solution) |> List.ofArray
                    else
                        []

                match methodTypeArgs |> List.tryFindIndex Option.isNone with
                | Some i ->
                    let unpinned = m.GetGenericArguments().[i].Name

                    Error
                        $"The declared signature never mentions the method's type parameter %s{unpinned}, so nothing says what to call it at."
                | None ->
                    let inTypes =
                        declaredParams |> List.filter (fun (_, isOut) -> not isOut) |> List.map fst

                    let stringIns =
                        List.zip (List.ofArray ps) declaredParams
                        |> List.filter (fun (_, (_, isOut)) -> not isOut)
                        |> List.indexed
                        |> List.choose (fun (i, (p, (declared, _))) ->
                            let own = mapClrType p.ParameterType
                            if clrStringViewOf own = Some declared then Some(i, own) else None)

                    Ok
                        { TypeArguments = methodTypeArgs |> List.map Option.get
                          ParameterTypes = inTypes
                          Outs =
                            { Positions = outIndices
                              Types = outDeclared
                              Form = form
                              KeepsReturn = form = OutTuple && not returnsVoid
                              MethodReturn = substTypeVars solution methodReturn
                              StringIns = stringIns }
                          Member = m }

    let shaped =
        candidates |> List.map (fun m -> m, shapeOf m)

    let fitting =
        shaped |> List.choose (fun (m, s) -> match s with Ok() -> Some m | Error _ -> None)

    let listReasons (items: (MethodInfo * string) list) =
        items
        |> List.map (fun (m, reason) -> $"    %s{csharpSignature m}\n      %s{reason}")
        |> String.concat "\n"

    match fitting with
    | [] ->
        match shaped with
        | [ (m, Error reason) ] -> fail m reason
        | _ ->
            let reasons =
                shaped |> List.choose (fun (m, s) -> match s with Error r -> Some(m, r) | Ok() -> None)

            failwithf
                $"Type Error at %s{where}: no overload of '%s{csharpTypeName t}.%s{name}' has out parameters where the declaration puts them:\n%s{listReasons reasons}"
    | _ ->
        let attempts = fitting |> List.map (fun m -> m, attempt m)

        match attempts |> List.choose (fun (m, a) -> match a with Ok r -> Some(m, r) | Error _ -> None) with
        | [ (_, resolved) ] -> resolved
        | [] ->
            // An overload whose parameters fit is the one the declaration
            // meant, and its own reason is the answer.
            let paramsFit =
                attempts
                |> List.filter (fun (_, a) ->
                    match a with
                    | Error reason -> not (reason.StartsWith parameterMismatch)
                    | Ok _ -> false)

            match attempts, paramsFit with
            | [ (m, Error reason) ], _
            | _, [ (m, Error reason) ] -> fail m reason
            | _ ->
                let reasons =
                    attempts |> List.choose (fun (m, a) -> match a with Error r -> Some(m, r) | Ok _ -> None)

                failwithf
                    $"Type Error at %s{where}: no overload of '%s{csharpTypeName t}.%s{name}' fits the declared signature:\n%s{listReasons reasons}"
        | several ->
            let shown = several |> List.map (fun (m, _) -> "    " + csharpSignature m) |> String.concat "\n"

            failwithf
                $"Type Error at %s{where}: '%s{csharpTypeName t}.%s{name}' is ambiguous — the declared signature fits more than one overload:\n%s{shown}"

// ---------------------------------------------------------------------------
// Overload resolution
// ---------------------------------------------------------------------------

/// The implicit numeric widenings C# performs, as source -> permitted targets.
///
/// Only widening conversions: an `int` argument may satisfy a `long` parameter,
/// but a `long` argument must not silently satisfy an `int` one.
let private widenings =
    dict [
        typeof<byte>, [ typeof<int16>; typeof<uint16>; typeof<int>; typeof<uint32>; typeof<int64>; typeof<uint64>; typeof<float32>; typeof<float> ]
        typeof<int16>, [ typeof<int>; typeof<int64>; typeof<float32>; typeof<float> ]
        typeof<uint16>, [ typeof<int>; typeof<uint32>; typeof<int64>; typeof<uint64>; typeof<float32>; typeof<float> ]
        typeof<int>, [ typeof<int64>; typeof<float32>; typeof<float> ]
        typeof<uint32>, [ typeof<int64>; typeof<uint64>; typeof<float32>; typeof<float> ]
        typeof<int64>, [ typeof<float32>; typeof<float> ]
        typeof<uint64>, [ typeof<float32>; typeof<float> ]
        typeof<char>, [ typeof<int>; typeof<uint32>; typeof<int64>; typeof<uint64>; typeof<float32>; typeof<float> ]
        typeof<float32>, [ typeof<float> ]
    ]

/// The keys of every `(Newtype T)` type registered in this process.
///
/// A newtype is its underlying type at run time, so C# would bind a call by
/// that type while the checker, which sees the newtype, would not: the two
/// could choose different overloads. A newtype therefore fits no .NET
/// parameter, and the value is taken out first. Keys carry their module, so
/// the set is shared by every module checked in the process.
let newtypeKeys = System.Collections.Concurrent.ConcurrentDictionary<Name, unit>()

let private isNewtype (t: HMType) =
    match pruneLocal t with
    | TCon(name, _) -> newtypeKeys.ContainsKey name
    | _ -> false

/// How an argument becomes a value of a .NET parameter's type.
///
/// One function, `conversionTo`, decides whether an argument fits a parameter
/// and how. Overload selection ranks candidates by it, and
/// `ForeignTyping.reconcileForeignArgs` writes into the tree what it returns.
/// So a conversion is written only where this function found one.
type Conversion =
    /// The argument is a value of the parameter's type.
    | Exact
    /// The argument's type is still open. It is unified with the parameter,
    /// as Bjolang sees the parameter.
    | Settle
    /// A Bjolang string for a .NET `string`, or for a `string[]`.
    | ClrString
    /// An array for a span over its elements. `true` for a read-only span.
    | ArrayToSpan of readOnly: bool
    /// An array whose element type is still open, for a span.
    | OpenArrayToSpan
    /// A `Span<T>` for a `ReadOnlySpan<T>`, an implicit conversion of C# 14.
    | SpanToReadOnly
    /// An implicit numeric widening of C#.
    | Widen
    /// An implicit reference conversion: to a base class or an interface.
    | Upcast
    /// A value of any type as an `object`.
    | Box

/// The rank of a conversion in overload selection. Lower is better.
///
/// - An exact match beats a widening, and a widening beats a reference
///   upcast. This is what makes `(.Write w 42)` pick `Write(int)` rather
///   than `Write(long)` or `Write(object)`.
/// - An open argument fits every parameter, and ranks worst, so that any
///   candidate that genuinely matches wins.
let conversionRank (c: Conversion) : int =
    match c with
    | Exact -> 0
    | ClrString
    | Widen
    | SpanToReadOnly -> 1
    | ArrayToSpan readOnly -> if readOnly then 1 else 2
    | Upcast -> 2
    | Box -> 3
    | OpenArrayToSpan -> 50
    | Settle -> 100

/// Whether a type still has an unsolved part: a metavariable, or an
/// associated type not yet resolved.
let rec private hasOpenPart (t: HMType) : bool =
    match pruneLocal t with
    | TMeta _
    | TAssoc _ -> true
    | TCon(_, args)
    | TTuple args -> List.exists hasOpenPart args
    | TFun(args, ret, _) -> List.exists hasOpenPart (ret :: args)
    | TNum(carrier, _) -> hasOpenPart carrier
    | TVar _ -> false

/// The conversion that makes `arg` a value of `param`, or `None` when there is
/// none.
///
/// - A newtype fits no .NET parameter. It is its underlying type at run time,
///   so C# could choose a different overload than the checker.
/// - A type that has no .NET type while the module is checked (a type the
///   module declares, a `Symbol`, a generic over one, a type variable) fits
///   only `object`. Not a function: a lambda has no delegate type of its own
///   to convert from.
/// - A type with an unsolved part has no .NET type yet either. Except for
///   `object`, it is settled by unification, as an open type is.
let conversionTo (param: Type) (arg: HMType) : Conversion option =
    if isNewtype arg then
        None
    elif isUnresolved arg then
        Some Settle
    else
        match tryClrTypeOf arg with
        | None ->
            match pruneLocal arg with
            // An array whose elements are not known yet, for a span: the
            // span's element type is what settles them, as an open argument's
            // type is settled by its parameter.
            | TCon((Name.Is "Array"), [ elem ]) when isUnresolved elem && (spanElementOf param).IsSome -> Some OpenArrayToSpan
            | TCon _
            | TTuple _
            | TVar _ when param = typeof<obj> -> Some Box
            | _ when hasOpenPart arg -> Some Settle
            | _ -> None
        | Some argType ->
            // The read-only span ranks above the writable one: C# prefers it
            // too, and it cannot fail on an array of a derived element type.
            let toSpan =
                match spanElementOf param, spanElementOf argType with
                | Some(elem, readOnly), _ when argType.IsArray && argType.GetElementType() = elem ->
                    Some(ArrayToSpan readOnly)
                | Some(elem, true), Some(argElem, false) when argElem = elem -> Some SpanToReadOnly
                | _ -> None

            if argType = param then
                Some Exact
            elif
                (param = typeof<string> && argType.FullName = "BjoString.Utf8String")
                || (param = typeof<string[]> && argType.FullName = "BjoString.Utf8String[]")
            then
                Some ClrString
            elif
                widenings.ContainsKey argType
                && widenings[argType] |> List.contains param
            then
                Some Widen
            elif toSpan.IsSome then
                toSpan
            elif param.IsAssignableFrom argType then
                // Anything to `object` included.
                Some Upcast
            elif param = typeof<obj> then
                // A value type.
                Some Box
            else
                None

/// How well an argument fits a parameter, for overload selection. `None` is
/// no fit.
let private scoreArgument (param: Type) (arg: HMType) : int option =
    conversionTo param arg |> Option.map conversionRank

/// The signature of a candidate, for diagnostics.
let private showParams (ps: ParameterInfo[]) =
    ps |> Array.map (fun p -> showType (mapClrType p.ParameterType)) |> String.concat " "

/// Picks the single best-fitting candidate, or explains why it cannot.
///
/// `describe` names the thing being resolved and `where` locates it, so the two
/// failure modes — nothing matches, and more than one thing matches equally
/// well — both come out as a Bjolang diagnostic pointing at Bjolang source.
let private selectOverload
    (describe: string)
    (where: string)
    (candidates: (ParameterInfo[] * #MemberInfo) list)
    (argTypes: HMType list)
    : ParameterInfo[] * 'M =

    let shownArgs =
        if argTypes.IsEmpty then "no arguments"
        else "(" + (argTypes |> List.map showType |> String.concat " ") + ")"

    let byArity =
        candidates
        |> List.filter (fun (ps, _) -> ps.Length = argTypes.Length)

    if byArity.IsEmpty then
        let arities =
            candidates
            |> List.map (fun (ps, _) -> string ps.Length)
            |> List.distinct
            |> List.sort

        if candidates.IsEmpty then
            failwithf $"Type Error at %s{where}: %s{describe} does not exist."
        else
            let shownArities = String.Join(" or ", arities)

            failwithf
                $"Type Error at %s{where}: %s{describe} takes %s{shownArities} argument(s), but was given %d{argTypes.Length}."

    let scored =
        byArity
        |> List.choose (fun (ps, m) ->
            let scores = List.map2 (fun (p: ParameterInfo) a -> scoreArgument p.ParameterType a) (List.ofArray ps) argTypes

            if scores |> List.forall Option.isSome then
                Some(scores |> List.sumBy Option.get, ps, m)
            else
                None)
        |> keepHighestPriority (fun (_, _, m) -> m :> MemberInfo)

    match scored with
    | [] ->
        let overloads =
            byArity
            |> List.map (fun (ps, _) -> "  (" + showParams ps + ")")
            |> String.concat "\n"

        let newtypeHint =
            if argTypes |> List.exists isNewtype then
                "\nA newtype is not the type it wraps here: take the value out of it with a pattern first."
            else
                ""

        failwithf
            $"Type Error at %s{where}: no overload of %s{describe} accepts %s{shownArgs}. The candidates are:\n%s{overloads}%s{newtypeHint}"
    | _ ->
        let best = scored |> List.map (fun (s, _, _) -> s) |> List.min
        let winners = scored |> List.filter (fun (s, _, _) -> s = best)

        match winners with
        | [ (_, ps, m) ] -> ps, m
        | _ ->
            let overloads =
                winners
                |> List.map (fun (_, ps, _) -> "  (" + showParams ps + ")")
                |> String.concat "\n"

            failwithf
                $"Type Error at %s{where}: %s{describe} is ambiguous for %s{shownArgs} — these overloads fit equally well:\n%s{overloads}\nAnnotate the arguments to say which one you mean.\n"

/// What a resolved call tells the type checker and the code generator.
type ResolvedCall =
    { /// Parameter types, in order, as Bjolang types. Inference unifies the
      /// arguments against these, which is also how a still-open argument type
      /// gets pinned down.
      ParameterTypes: HMType list
      /// The same parameters as .NET has them, for `conversionTo`. `None` for a
      /// parameter that holds a type variable, which has no .NET type: its
      /// argument is unified with it.
      ClrParameterTypes: Type option list
      ReturnType: HMType
      /// The return type as .NET has it, before `mapClrType` flattened it.
      ///
      /// Needed because a constructed generic maps to a `TCon` whose name is
      /// the mangled `Task`1[[System.String, ...]]` — enough to tell two of
      /// them apart and not enough to take one apart. `#:async` has to reach
      /// inside the task for its result type, so it reads this instead.
      RawReturnType: Type
      DeclaringType: string
      Name: string
      IsStatic: bool
      Syntax: CallSyntax
      /// The method or constructor this resolved to. For a writable `ref`
      /// indexer's `set_Item` it is the `get_Item` the value is written
      /// through; for a method of an open receiver it is the method of the
      /// generic definition. `None` for a struct's parameterless `new T()`,
      /// which metadata does not declare.
      Member: MethodBase option }

/// Methods are filtered down to the ones Bjolang can actually call.
///
/// A generic method definition is excluded on purpose: inferring its type
/// arguments is a whole inference problem of its own, and a non-goal here.
/// Leaving it in the candidate list would let it win an overload contest and
/// then fail in generated C#.
/// A method re-declared with `new` in a derived class — `SqliteConnection`'s
/// `CreateCommand` hides `DbConnection`'s — is reflected twice, with the same
/// parameters. C# calls the most derived, so only that one is a candidate.
///
/// The return type is not part of what makes two the same, as it is not in
/// C#. It only keeps apart methods of one type: the conversion operators of
/// one type, `op_Explicit` to `byte` and to `long`, take the same parameter and
/// are different methods.
let private withoutHidden (methods: MethodInfo list) : MethodInfo list =
    let rec depth (d: Type) = if isNull d then 0 else 1 + depth d.BaseType

    // Grouped by parameter types alone, as C# hides by signature: a derived
    // `new SqliteDataReader ExecuteReader()` hides the base's `DbDataReader
    // ExecuteReader()` although the return types differ. Within a group every
    // method of the most derived declaring type stays, so overloads that one
    // type declares with different return types — the `op_Explicit`s of
    // `BigInteger` — are all still candidates.
    methods
    |> List.groupBy (fun m -> m.GetParameters() |> Array.map (fun p -> p.ParameterType) |> Array.toList)
    |> List.collect (fun (_, same) ->
        let deepest = same |> List.map (fun m -> depth m.DeclaringType) |> List.max
        same |> List.filter (fun m -> depth m.DeclaringType = deepest))

let private callableMethods (t: Type) (name: string) (flags: BindingFlags) =
    t.GetMethods flags
    |> Array.filter (fun m ->
        m.Name = name
        && not m.IsGenericMethodDefinition
        && not (m.GetParameters() |> Array.exists (fun p -> p.ParameterType.IsByRef || p.ParameterType.IsPointer)))
    |> Array.toList
    |> withoutHidden
    |> List.map (fun m -> m.GetParameters(), m)

let private describeMethod (t: Type) (name: string) = $"'%s{showClrType t}.%s{name}'"

/// Which half of a type's surface a member lookup should search.
///
/// `import/extern` asks this of the metadata rather than of the clause: a name
/// either denotes a static member of that type or an instance one, so there is
/// nothing for the author to say and nothing to get wrong.
let private memberFlags (isStatic: bool) =
    if isStatic then staticFlags else instanceFlags

/// Does the type have *any* public static method of this name?
///
/// Asked at the import rather than at the first call site, so that a misspelled
/// method is reported where it was written.
let hasStaticMethod (t: Type) (name: string) : bool =
    t.GetMethods staticFlags |> Array.exists (fun m -> m.Name = name)

/// Does the type have *any* public instance method of this name, its own or
/// inherited?
let hasInstanceMethod (t: Type) (name: string) : bool =
    t.GetMethods instanceFlags |> Array.exists (fun m -> m.Name = name)

/// The public property of this name, or null. `Type.GetProperty` throws when a
/// derived class re-declares one with `new` — `SqliteCommand.Parameters` hides
/// `DbCommand.Parameters` with a narrower type — and C# means the most derived
/// one, so that is the one answered. Indexers are not properties here.
let findProperty (t: Type) (name: string) (flags: BindingFlags) : PropertyInfo =
    let candidates =
        t.GetProperties flags
        |> Array.filter (fun p -> p.Name = name && p.GetIndexParameters().Length = 0)

    let rec depth (d: Type) = if isNull d then 0 else 1 + depth d.BaseType

    match candidates with
    | [||] -> null
    | [| only |] -> only
    | several -> several |> Array.maxBy (fun p -> depth p.DeclaringType)

/// Does the type have a public property or field of this name?
///
/// The two are one question because they are read and written identically in
/// C#, so `#:get` and `#:set` do not make the caller say which they meant.
let hasMember (isStatic: bool) (t: Type) (name: string) : bool =
    let flags = memberFlags isStatic
    not (isNull (findProperty t name flags)) || not (isNull (t.GetField(name, flags)))

/// Does the type have a public event of this name?
let hasEvent (isStatic: bool) (t: Type) (name: string) : bool =
    not (isNull (t.GetEvent(name, memberFlags isStatic)))

/// An event, for a `#:event` or `#:event-remove` import: its delegate type,
/// and the Bjolang function a handler of it is, with the parameters of the
/// delegate's `Invoke`. A delegate that returns void takes a function that
/// returns the unit, as a Bjolang function does.
let resolveEvent (where: string) (declaringType: Type) (name: string) (isStatic: bool) : Type * HMType * int =
    match declaringType.GetEvent(name, memberFlags isStatic) with
    | null ->
        let kind = if isStatic then "static" else "instance"

        failwithf
            $"Type Error at %s{where}: '%s{declaringType.FullName}' has no public %s{kind} event named '%s{name}'."
    | ev ->
        let delegateType = ev.EventHandlerType
        let invoke = delegateType.GetMethod "Invoke"
        let parameters = invoke.GetParameters()

        if parameters |> Array.exists (fun p -> p.ParameterType.IsByRef) then
            failwithf
                $"Type Error at %s{where}: the event '%s{declaringType.FullName}.%s{name}' has a ref or out parameter, which a Bjolang function cannot take."

        let parameterTypes = parameters |> Array.toList |> List.map (fun p -> mapClrType p.ParameterType)

        let result =
            if invoke.ReturnType = typeof<System.Void> then unitType else mapClrType invoke.ReturnType

        delegateType, tfun parameterTypes result, parameters.Length

/// Is this type a task of some kind?
let private isTaskType (t: Type) =
    let name =
        if t.IsGenericType then t.GetGenericTypeDefinition().FullName else t.FullName

    match name with
    | "System.Threading.Tasks.Task"
    | "System.Threading.Tasks.Task`1"
    | "System.Threading.Tasks.ValueTask"
    | "System.Threading.Tasks.ValueTask`1" -> true
    | _ -> false

/// §7.5: sync-over-async has to be unreachable, not merely discouraged.
///
/// `.Result`, `.Wait()` and `.GetAwaiter().GetResult()` block the calling
/// thread on a task. Inside a fiber that is a pool thread, and depending on the
/// host it either deadlocks outright — the continuation needs the very thread
/// that is waiting — or quietly exhausts the pool. Both failures happen under
/// load, in production, and not in the test that was written for it.
///
/// Reachable today rather than hypothetically: an async method imported
/// *without* `#:async` hands back a `Task`, and a task has all three.
///
/// `GetAwaiter` is refused rather than `GetResult`, because refusing the second
/// half of the idiom leaves the first half looking legal. There is no use for a
/// hand-held awaiter in a language with no `await` to write.
let private rejectSyncOverAsync (where: string) (t: Type) (name: string) : unit =
    if isTaskType t then
        match name with
        | "Wait"
        | "WaitAll"
        | "WaitAny"
        | "Result"
        | "GetAwaiter" ->
            failwithf
                $"Type Error at %s{where}: '%s{name}' on a task blocks the thread it is called on, and inside a bjoroutine that is a thread-pool thread — which deadlocks or starves the pool depending on the host.\n  Bjolang does not support calling asynchronous .NET methods synchronously (sync-over-async). Instead, you must import the method using the #:async flag. When you do this, Bjolang handles the async state machine under the hood. To the caller, it looks like a normal synchronous function, but behind the scenes, the thread is correctly freed back to the thread pool while waiting (§7.2).\n  For genuinely synchronous work that has to block something, `(blocking (fun () ...))` moves it to a thread the pool can grow to replace."
        | _ -> ()

/// Resolves `(.Name target args...)` when instance, or a static method named by
/// `import/extern` when not.
///
/// `DeclaringType` is the type the lookup started from rather than the one that
/// declares the method: an inherited method is still called through the target,
/// and the field is only ever used for diagnostics and for static calls.
/// How C# calls `m`. An indexer's accessors are written `x[k]` and
/// `x[k] = v`. A plain property's are refused here, with the two spellings
/// Bjolang has for one: C# will not call `get_Length` by name either, and the
/// error it gives names a method nobody wrote.
let private accessorSyntax (where: string) (t: Type) (m: MethodInfo) : CallSyntax =
    if not m.IsSpecialName then
        ByName
    else
        let flags = BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.Static
        let owner =
            t.GetProperties flags
            |> Array.tryFind (fun p ->
                (not (isNull p.GetMethod) && p.GetMethod.Name = m.Name)
                || (not (isNull p.SetMethod) && p.SetMethod.Name = m.Name))

        match owner with
        | None -> ByName
        | Some p ->
            let getter = not (isNull p.GetMethod) && p.GetMethod.Name = m.Name

            if p.GetIndexParameters().Length > 0 then
                if getter then IndexerGet else IndexerSet
            else
                let how =
                    if getter then
                        $"getter of the property '%s{p.Name}', which is read with (.-%s{p.Name} x), or imported with #:get: (name (: %s{t.FullName}.%s{p.Name} (-> ...) #:get))"
                    else
                        $"setter of the property '%s{p.Name}', which is written through an import with #:set: (name (: %s{t.FullName}.%s{p.Name} (-> ... void) #:set))"

                failwithf $"Type Error at %s{where}: '%s{m.Name}' is the %s{how}."

let rec resolveMethod
    (where: string)
    (isStatic: bool)
    (t: Type)
    (name: string)
    (argTypes: HMType list)
    : ResolvedCall =
    resolveMethodReturning where isStatic t name argTypes None

/// `resolveMethod`, where the import declared what the method returns.
///
/// The overloads of a conversion operator, `op_Explicit`, can differ in their
/// return type alone: `BigInteger` has one to `byte`, one to `long` and more,
/// all taking a `BigInteger`. The arguments cannot choose among them, so the
/// declared return type does.
and resolveMethodReturning
    (where: string)
    (isStatic: bool)
    (t: Type)
    (name: string)
    (argTypes: HMType list)
    (declaredReturn: HMType option)
    : ResolvedCall =
    rejectSyncOverAsync where t name
    let candidates = callableMethods t name (memberFlags isStatic)

    // An indexer that answers a writable `ref T` has no setter: C# writes
    // `s[i] = v` through the reference. `Span<T>` is such a type. So
    // `set_Item` is resolved there as `get_Item` with the value after the
    // keys, and is emitted as an indexer write.
    let writableRefIndexer () =
        if name <> "set_Item" || not candidates.IsEmpty || argTypes.IsEmpty then
            None
        else
            let readOnlyRef (m: MethodInfo) =
                m.ReturnParameter.GetRequiredCustomModifiers()
                |> Array.exists (fun c -> c.FullName = "System.Runtime.InteropServices.InAttribute")

            let getters =
                callableMethods t "get_Item" (memberFlags isStatic)
                |> List.filter (fun (_, m) -> m.ReturnType.IsByRef && not (readOnlyRef m))

            if getters.IsEmpty then
                None
            else
                let keys = List.truncate (argTypes.Length - 1) argTypes
                let ps, m = selectOverload (describeMethod t "get_Item") where getters keys

                // The value is written through the `ref` the getter returns,
                // so its type is what the reference refers to.
                Some
                    { ParameterTypes =
                        (ps |> Array.map (fun p -> mapClrType p.ParameterType) |> Array.toList)
                        @ [ mapClrResultType m.ReturnType ]
                      ClrParameterTypes =
                        (ps |> Array.map (fun p -> Some p.ParameterType) |> Array.toList)
                        @ [ Some(m.ReturnType.GetElementType()) ]
                      ReturnType = voidType
                      RawReturnType = typeof<Void>
                      DeclaringType = t.FullName
                      Name = name
                      IsStatic = isStatic
                      Syntax = IndexerSet
                      Member = Some(m :> MethodBase) }

    match writableRefIndexer () with
    | Some resolved -> resolved
    | None ->

    let candidates =
        match declaredReturn with
        | Some wanted when name = "op_Explicit" || name = "op_Implicit" ->
            match candidates |> List.filter (fun (_, m) -> mapClrType m.ReturnType = wanted) with
            | [] -> candidates
            | narrowed -> narrowed
        | _ -> candidates

    let note () =
        t.GetMethods(memberFlags isStatic)
        |> Seq.filter (fun m -> m.Name = name)
        |> Seq.cast<MethodBase>
        |> byrefNote

    if candidates.IsEmpty then
        let kind = if isStatic then "static" else "instance"

        match note () with
        | "" -> failwithf $"Type Error at %s{where}: '%s{showClrType t}' has no public %s{kind} method named '%s{name}'."
        | n ->
            failwithf
                $"Type Error at %s{where}: every public %s{kind} method named '%s{name}' on '%s{showClrType t}' has an out or ref parameter, so none can be called from its arguments alone.%s{n}"

    let ps, m =
        try
            selectOverload (describeMethod t name) where candidates argTypes
        with ex ->
            match note () with
            | "" -> raise ex
            | n -> failwith (ex.Message.TrimEnd() + n)

    { ParameterTypes = ps |> Array.map (fun p -> mapClrType p.ParameterType) |> Array.toList
      ClrParameterTypes = ps |> Array.map (fun p -> Some p.ParameterType) |> Array.toList
      ReturnType = mapClrResultType m.ReturnType
      RawReturnType = m.ReturnType
      DeclaringType = t.FullName
      Name = name
      IsStatic = isStatic
      Syntax = accessorSyntax where t m
      Member = Some(m :> MethodBase) }

// ---------------------------------------------------------------------------
// Awaiting .NET
// ---------------------------------------------------------------------------


/// Is this a `ValueTask` or a `ValueTask<T>`?
///
/// Asked only by `task->event`. A `ValueTask` may be consumed exactly once, so
/// it cannot back an event that might be synced twice — and converting it with
/// `.AsTask()` allocates the object the `ValueTask` existed to avoid. §7.2's
/// third rule; awaiting one directly is fine and is what it is for.
let isValueTask (t: Type) : bool =
    if t.IsGenericType then
        t.GetGenericTypeDefinition().FullName = "System.Threading.Tasks.ValueTask`1"
    else
        t.FullName = "System.Threading.Tasks.ValueTask"

/// Does this method return something awaitable, in *any* overload?
///
/// Asked at the import site, where there are no arguments yet to choose an
/// overload with. A method with a mix would be answered "yes" here and caught
/// at the call site by the same check applied to the overload that won.
let hasAwaitableOverload (isStatic: bool) (t: Type) (name: string) : bool =
    callableMethods t name (memberFlags isStatic)
    |> List.exists (fun (_, m) -> (awaitedResultType m.ReturnType).IsSome)

/// Does this method answer a `ReadOnlySpan<T>` or a `Span<T>`, in any
/// overload? Asked at a `#:copy` import, as `hasAwaitableOverload` is at an
/// `#:async` one. A generic definition counts, so the type is not required
/// to be constructed.
let hasSpanResultOverload (isStatic: bool) (t: Type) (name: string) : bool =
    t.GetMethods(memberFlags isStatic)
    |> Array.exists (fun m ->
        m.Name = name
        && m.ReturnType.IsGenericType
        && (match m.ReturnType.GetGenericTypeDefinition().FullName with
            | "System.ReadOnlySpan`1"
            | "System.Span`1" -> true
            | _ -> false))

/// Does this method have an overload whose last parameter is a
/// `CancellationToken`, and which takes `arity` parameters in total?
///
/// `arity` is `None` at the import site, where the question is only whether
/// this method is cancellable at all, and `Some n` at a call site, where the
/// question is whether *this* call can have a token appended to it. It counts
/// the method's own parameters either way: an instance member's receiver is the
/// alias's first argument and not one of these.
let hasTokenOverload (isStatic: bool) (t: Type) (name: string) (arity: int option) : bool =
    callableMethods t name (memberFlags isStatic)
    |> List.exists (fun (ps, _) ->
        ps.Length > 0
        && ps[ps.Length - 1].ParameterType = typeof<System.Threading.CancellationToken>
        && (match arity with
            | Some n -> ps.Length = n
            | None -> true))

/// Resolves `(ClassName. args...)`.
let resolveConstructor (where: string) (targetType: Type) (argTypes: HMType list) : ResolvedCall =
    if targetType.IsAbstract then
        failwithf $"Type Error at %s{where}: '%s{targetType.FullName}' is abstract and cannot be constructed."

    let candidates =
        targetType.GetConstructors instanceFlags
        |> Array.filter (fun c -> not (c.GetParameters() |> Array.exists (fun p -> p.ParameterType.IsByRef || p.ParameterType.IsPointer)))
        |> Array.toList
        |> List.map (fun c -> c.GetParameters(), c)

    // A struct has a parameterless constructor in C#, `new HashCode()`, and
    // none in metadata unless it declares one.
    let structDefault =
        targetType.IsValueType
        && argTypes.IsEmpty
        && not (candidates |> List.exists (fun (ps, _) -> ps.Length = 0))

    if candidates.IsEmpty && not structDefault then
        failwithf $"Type Error at %s{where}: '%s{targetType.FullName}' has no public constructor."

    let ps, ctor =
        if structDefault then
            [||], None
        else
            try
                selectOverload $"the constructor of '%s{targetType.FullName}'" where candidates argTypes
                |> fun (ps, c) -> ps, Some(c :> MethodBase)
            with ex ->
                match targetType.GetConstructors instanceFlags |> Seq.cast<MethodBase> |> byrefNote with
                | "" -> raise ex
                | n -> failwith (ex.Message.TrimEnd() + n + "\n  Constructors with out parameters are not supported.")

    { ParameterTypes = ps |> Array.map (fun p -> mapClrType p.ParameterType) |> Array.toList
      ClrParameterTypes = ps |> Array.map (fun p -> Some p.ParameterType) |> Array.toList
      ReturnType = mapClrType targetType
      RawReturnType = targetType
      DeclaringType = targetType.FullName
      Name = ".ctor"
      Syntax = ByName
      IsStatic = false
      Member = ctor }

/// The constructor a `resolveConstructor` result resolved to, if it names one.
let constructorOf (resolved: ResolvedCall) : ConstructorInfo option =
    match resolved.Member with
    | Some(:? ConstructorInfo as c) -> Some c
    | _ -> None

/// The constructors of a generic type definition that can take these
/// arguments, and the type arguments they give.
///
/// - Only the parameters that contain a type parameter of `t` are compared
///   with the arguments. The other parameters are checked later, by
///   `resolveConstructor` on the closed type, or by unification.
/// - A struct with no parameterless constructor in metadata still has one
///   in C#, so `(Pair.)` fits it.
///
/// Returns the type arguments in the order of `t`'s parameters, `None` where
/// no argument gives one, and each constructor that fits: its parameter types
/// in terms of `t`'s parameters (`'T`), and the constructor of the definition
/// (`None` for a struct's implicit one). Raises when no constructor fits, or
/// when two that fit give different type arguments.
let genericConstructorFits
    (where: string)
    (t: Type)
    (argTypes: HMType list)
    : Name list * HMType option list * (HMType list * ConstructorInfo option) list =
    let typeParams = t.GetGenericArguments() |> Array.map (fun p -> Name.ofString("'" + p.Name)) |> Array.toList
    let typeParamSet = Set.ofList typeParams

    let rec mentions (ty: HMType) =
        match ty with
        | TVar v -> typeParamSet.Contains v
        | TCon(_, args)
        | TTuple args -> List.exists mentions args
        | TFun(args, ret, _) -> List.exists mentions (ret :: args)
        | _ -> false

    let reflected =
        t.GetConstructors instanceFlags
        |> Array.filter (fun c ->
            not (c.GetParameters() |> Array.exists (fun p -> p.ParameterType.IsByRef || p.ParameterType.IsPointer)))
        |> Array.map (fun c -> (c.GetParameters() |> Array.map (fun p -> p.ParameterType) |> Array.toList), Some c)
        |> Array.toList

    let reflected =
        if t.IsValueType && not (reflected |> List.exists (fst >> List.isEmpty)) then ([], None) :: reflected else reflected

    let ctors = reflected |> List.map (fst >> List.map mapClrType)

    if ctors.IsEmpty then
        failwithf $"Type Error at %s{where}: '%s{csharpTypeName t}' has no public constructor."

    // A parameter of a primitive type, as the `int capacity` of
    // `List<T>(int)`, does not take a generic type, a tuple or a function.
    // Without this test it fitted every argument, since only the parameters
    // that mention a type parameter are compared, and `(PriorityQueue. c)`
    // with an `IComparer<P>` fitted two constructors where the type arguments
    // are not known.
    let cannotTake (p: Type) (arg: HMType) =
        p.IsPrimitive
        && (match arg with
            | TCon(_, _ :: _)
            | TTuple _
            | TFun _ -> true
            | _ -> false)

    let solve (clr: Type list) (ps: HMType list) =
        if List.exists2 cannotTake clr argTypes then
            None
        else
            List.zip ps argTypes
            |> List.filter (fun (p, _) -> mentions p)
            |> List.fold
                (fun acc (p, arg) -> acc |> Option.bind (fun s -> solveTypeParams typeParamSet s p arg))
                (Some Map.empty)

    let fits =
        List.zip reflected ctors
        |> List.filter (fun (_, ps) -> ps.Length = argTypes.Length)
        |> List.choose (fun ((clr, ctor), ps) -> solve clr ps |> Option.map (fun s -> (ps, ctor), s))

    let shapes () =
        ctors
        |> List.map (fun ps -> "  (-> " + (ps |> List.map showType |> String.concat " ") + ")")
        |> String.concat "\n"

    if fits.IsEmpty then
        let shownArgs = argTypes |> showTypesTogether |> String.concat " "

        failwithf
            $"Type Error at %s{where}: no constructor of '%s{csharpTypeName t}' takes the arguments (%s{shownArgs}). Its constructors are:\n%s{shapes ()}"

    let solved =
        typeParams
        |> List.map (fun p ->
            match fits |> List.choose (fun (_, s) -> Map.tryFind p s) |> List.distinct with
            | [] -> None
            | [ one ] -> Some one
            | _ ->
                failwithf
                    $"Type Error at %s{where}: the arguments fit more than one constructor of '%s{csharpTypeName t}', and the constructors give different types for its parameter %s{(Name.text p).TrimStart '''}. Annotate the arguments. Its constructors are:\n%s{shapes ()}")

    typeParams, solved, fits |> List.map fst

/// The generic type definition and the type arguments of a receiver type
/// that is a generic .NET type with a type variable in its arguments, as
/// `(System.ReadOnlyMemory %a)` in a generic function. `None` for every other
/// type, including a closed one, which `tryClrTypeOf` gives.
let openReceiverDefinition (receiver: HMType) : (Type * HMType list) option =
    let rec hasTypeVar (t: HMType) =
        match t with
        | TVar _ -> true
        | TCon(_, args)
        | TTuple args -> List.exists hasTypeVar args
        | TFun(args, ret, _) -> List.exists hasTypeVar (ret :: args)
        | _ -> false

    match receiver with
    | TCon(name, (_ :: _ as args)) when List.exists hasTypeVar args && (tryClrTypeOf receiver).IsNone ->
        tryResolveType $"%s{Name.text name}`%d{args.Length}"
        |> Option.filter (fun d -> d.IsGenericTypeDefinition)
        |> Option.map (fun d -> d, args)
    | _ -> None

/// Resolves `(.Method recv args...)` where `recv` is a generic type with a
/// type variable in its arguments. See `openReceiverDefinition`.
///
/// - The candidates are the instance methods of the definition with this
///   name and number of parameters. Generic methods are not candidates.
/// - The type's parameters are replaced by the receiver's type arguments.
/// - An argument fits a parameter of the same type, a span parameter as its
///   array, and any parameter when its type is not known yet.
///
/// Exactly one method must fit. The caller unifies the arguments with its
/// parameters.
let resolveOpenReceiverMethod
    (where: string)
    (definition: Type)
    (typeArgs: HMType list)
    (name: string)
    (argTypes: HMType list)
    : ResolvedCall =
    let subst =
        List.zip (definition.GetGenericArguments() |> Array.map (fun p -> Name.ofString("'" + p.Name)) |> Array.toList) typeArgs
        |> Map.ofList

    let candidates =
        definition.GetMethods instanceFlags
        |> Array.filter (fun m ->
            let ps = m.GetParameters()

            m.Name = name
            && not m.IsGenericMethodDefinition
            && ps.Length = argTypes.Length
            && not (ps |> Array.exists (fun p -> p.ParameterType.IsByRef || p.ParameterType.IsPointer)))
        |> Array.toList
        |> List.map (fun m ->
            let ps =
                m.GetParameters()
                |> Array.map (fun p -> substTypeVars subst (mapClrType p.ParameterType))
                |> Array.toList

            m, ps, substTypeVars subst (mapClrResultType m.ReturnType))

    let fitsArg (p: HMType) (a: HMType) =
        match a with
        | TMeta _ -> true
        | _ -> a = p || spanArrayViewOf p = Some a || clrStringViewOf p = Some a

    let shown = showType (TCon(Name.ofString(clrTypeName definition), typeArgs))

    match candidates |> List.filter (fun (_, ps, _) -> List.forall2 fitsArg ps argTypes) with
    | [ (m, ps, ret) ] ->
        { ParameterTypes = ps
          ClrParameterTypes = ps |> List.map (fun _ -> None)
          ReturnType = ret
          RawReturnType = m.ReturnType
          DeclaringType = clrTypeName definition
          Name = name
          IsStatic = false
          Syntax = ByName
          Member = Some(m :> MethodBase) }
    | [] ->
        let shownArgs = argTypes |> showTypesTogether |> String.concat " "

        failwithf
            $"Type Error at %s{where}: '%s{shown}' has no instance method '%s{name}' that takes the arguments (%s{shownArgs})."
    | _ ->
        failwithf
            $"Type Error at %s{where}: more than one overload of '%s{shown}.%s{name}' fits these arguments. Annotate the arguments, or import the method with import/extern and a signature."

/// Resolves a member read — `(.-Name x)`, `Class.Member`, or a `#:get` import —
/// as a property first, then a field, matching `resolveMemberWrite`.
///
/// - Returns the member's type and the property or field itself.
/// - An enum member is a field, and its field type is the enum: `FileMode.Open`
///   is a `FileMode`, not an `int`.
let resolveMemberReadInfo (where: string) (declaringType: Type) (name: string) (isStatic: bool) : HMType * MemberInfo =
    // Only for an instance read: a task is a value someone holds, and `.Result`
    // on it is the sync-over-async that §7.5 has to make unreachable.
    if not isStatic then
        rejectSyncOverAsync where declaringType name

    let flags = memberFlags isStatic
    let kind = if isStatic then "static" else "instance"

    match findProperty declaringType name flags with
    | null ->
        match declaringType.GetField(name, flags) with
        | null ->
            failwithf
                $"Type Error at %s{where}: '%s{declaringType.FullName}' has no public %s{kind} property or field named '%s{name}'."
        | field -> mapClrType field.FieldType, (field :> MemberInfo)
    | prop ->
        if not prop.CanRead then
            failwithf $"Type Error at %s{where}: '%s{declaringType.FullName}.%s{name}' is write-only."

        mapClrResultType prop.PropertyType, (prop :> MemberInfo)

/// `resolveMemberReadInfo`, the member's type only.
let resolveMemberRead (where: string) (declaringType: Type) (name: string) (isStatic: bool) : HMType =
    resolveMemberReadInfo where declaringType name isStatic |> fst

/// Resolves a `#:set` import — a writable property or field, static or not.
///
/// A read-only member is refused here rather than at the write, because the
/// import is where the claim that it can be written was made. `readonly` and
/// `const` are separate cases only in the message: knowing which one it is is
/// the difference between looking for a setter and looking for another way.
///
/// Returns the member's type, the same type as .NET has it (for the conversion
/// of the value written), and the property or field itself.
let resolveMemberWriteClr (where: string) (declaringType: Type) (name: string) (isStatic: bool) : HMType * Type * MemberInfo =
    let flags = memberFlags isStatic

    match findProperty declaringType name flags with
    | null ->
        match declaringType.GetField(name, flags) with
        | null ->
            failwithf
                $"Type Error at %s{where}: '%s{declaringType.FullName}' has no public property or field named '%s{name}'."
        | field ->
            if field.IsLiteral then
                failwithf
                    $"Type Error at %s{where}: '%s{declaringType.FullName}.%s{name}' is a constant and cannot be assigned. Import it with #:get."

            if field.IsInitOnly then
                failwithf
                    $"Type Error at %s{where}: '%s{declaringType.FullName}.%s{name}' is a readonly field, so it can only be assigned by the type's own constructor. Import it with #:get."

            mapClrType field.FieldType, field.FieldType, (field :> MemberInfo)
    | prop ->
        if not prop.CanWrite then
            failwithf
                $"Type Error at %s{where}: '%s{declaringType.FullName}.%s{name}' has no setter. Import it with #:get."

        // An `init` accessor is a setter as far as `CanWrite` is concerned, and
        // is one only inside an object initializer. Caught here because the
        // alternative is C# that does not compile, blamed on generated code.
        let initOnly =
            match prop.GetSetMethod() with
            | null -> false
            | setter ->
                setter.ReturnParameter.GetRequiredCustomModifiers()
                |> Array.exists (fun m -> m.FullName = "System.Runtime.CompilerServices.IsExternalInit")

        if initOnly then
            failwithf
                $"Type Error at %s{where}: '%s{declaringType.FullName}.%s{name}' is init-only, so it can only be assigned while the object is being constructed. Import it with #:get."

        mapClrType prop.PropertyType, prop.PropertyType, (prop :> MemberInfo)

/// `resolveMemberWriteClr`, the member's type only.
let resolveMemberWrite (where: string) (declaringType: Type) (name: string) (isStatic: bool) : HMType =
    let t, _, _ = resolveMemberWriteClr where declaringType name isStatic
    t

/// Checks a `#:get` or `#:set` import of a property or field of a generic
/// type definition against its declared signature.
///
/// - `memberType` is the member's type on the definition, from
///   `resolveMemberRead` or `resolveMemberWrite`. It contains the type's
///   parameters as type variables.
/// - `declaredReceiver` is the declared receiver of an instance member.
/// - `declaredMember` is the declared type of the value read or written.
///
/// Returns the type's own type arguments in terms of the signature's
/// variables, in the order of the type's parameters. Raises when the
/// signature does not match, or does not give every type argument.
let resolveGenericTypeMember
    (where: string)
    (t: Type)
    (name: string)
    (memberType: HMType)
    (declaredReceiver: HMType option)
    (declaredMember: HMType)
    : HMType list =
    let typeParams = t.GetGenericArguments() |> Array.map (fun p -> Name.ofString("'" + p.Name)) |> Array.toList

    let pairs =
        (match declaredReceiver with
         | Some recv -> [ mapClrType t, recv ]
         | None -> [])
        @ [ memberType, declaredMember ]

    let solved =
        pairs
        |> List.fold
            (fun acc (own, declared) -> acc |> Option.bind (fun s -> solveTypeParams (Set.ofList typeParams) s own declared))
            (Some Map.empty)

    let shown =
        match declaredReceiver with
        | Some recv -> showType (tfun [ recv ] declaredMember)
        | None -> showType declaredMember

    match solved with
    | None ->
        let own =
            match declaredReceiver with
            | Some _ -> showType (tfun [ mapClrType t ] memberType)
            | None -> showType memberType

        failwithf
            $"Type Error at %s{where}: the declared type %s{shown} does not match '%s{csharpTypeName t}.%s{name}', which is %s{own}."
    | Some solution ->
        match typeParams |> List.tryFind (fun p -> not (solution.ContainsKey p)) with
        | Some missing ->
            failwithf
                $"Type Error at %s{where}: the declared type %s{shown} of '%s{csharpTypeName t}.%s{name}' does not give the type parameter %s{(Name.text missing).TrimStart '''} of the type. Name the type in the signature, as (%s{name} (: ... (-> (MyType %%a) ...)))."
        | None -> typeParams |> List.map (fun p -> solution[p])

/// The runtime method a call of a builtin binds to.
///
/// - `name` is the method's C# name, and the candidates are the public static
///   methods of that name on the runtime's `BjolangRuntime` class.
/// - `positional` are the types of the arguments passed by position, and
///   `named` the C# parameter names of those passed by name. A candidate
///   takes the positional ones first, has a parameter for each named one, and
///   has a default for every parameter neither fills.
/// - Of several such candidates, the arguments choose as for a .NET call.
///   Only non-generic candidates can be chosen between that way.
/// - Raises when nothing fits, or the choice is between generic candidates.
let resolveBuiltin (name: string) (positional: HMType list) (named: string list) : MethodInfo =
    let runtime =
        match tryResolveType "BjolangRuntime" with
        | Some t -> t
        | None -> failwith "internal error: the runtime's BjolangRuntime class is not loaded"

    let accepts (m: MethodInfo) =
        let ps = m.GetParameters()
        let rest = ps |> Array.skip (min ps.Length positional.Length)

        ps.Length >= positional.Length
        && named |> List.forall (fun n -> rest |> Array.exists (fun p -> p.Name = n))
        && rest |> Array.forall (fun p -> p.IsOptional || List.contains p.Name named)

    let candidates =
        runtime.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
        |> Array.filter (fun m -> m.Name = name && accepts m)
        |> Array.toList

    match candidates with
    | [ m ] -> m
    | [] -> failwith $"internal error: no method of BjolangRuntime named '%s{name}' takes these arguments"
    | several when several |> List.exists (fun m -> m.IsGenericMethodDefinition) ->
        failwith $"internal error: the builtin '%s{name}' has %d{several.Length} generic overloads that take these arguments"
    | several ->
        let byPosition =
            several |> List.map (fun m -> Array.truncate positional.Length (m.GetParameters()), m)

        selectOverload $"the builtin '%s{name}'" "" byPosition positional |> snd

/// The `Bjoml.Foreign.Of` overload that awaits a task of type `task`.
///
/// - The overloads take `Task`, `Task<T>`, `ValueTask` and `ValueTask<T>`;
///   the one whose task parameter has `task`'s generic definition is chosen.
/// - Returns an error when the runtime is not loaded or no overload fits.
let resolveForeignOf (task: Type) : Result<MethodInfo, string> =
    let shape (t: Type) =
        (if t.IsGenericType then t.GetGenericTypeDefinition() else t).FullName

    match tryResolveType "Bjoml.Foreign" with
    | None -> Error "Bjoml.Foreign is not loaded"
    | Some foreign ->
        let fits =
            foreign.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
            |> Array.filter (fun m ->
                let ps = m.GetParameters()
                m.Name = "Of" && ps.Length = 2 && shape ps[1].ParameterType = shape task)

        match fits with
        | [| m |] -> Ok m
        | _ -> Error $"%d{fits.Length} overloads of Bjoml.Foreign.Of take a %s{task.FullName}"

/// A public static method of `clrType`, for a call the checker builds with no
/// resolved metadata (`TForeignStaticCall` with no `DotNetMethodMetadata`).
///
/// - `name` may carry type arguments, `M<A, B>`; their count is the method's
///   generic arity.
/// - The candidates take `argTypes.Length` parameters. Of several, the
///   arguments choose as for a .NET call.
/// - Returns an error when the type is not loaded or nothing fits.
let resolveNamedStatic (clrType: string) (name: string) (argTypes: HMType list) : Result<MethodInfo, string> =
    let baseName, arity =
        match name.IndexOf '<' with
        | -1 -> name, 0
        | i ->
            // One more than the commas outside any nested `<...>` or `(...)`.
            let depthAt =
                name.Substring(i + 1) |> Seq.scan (fun d c -> match c with '<' | '(' -> d + 1 | '>' | ')' -> d - 1 | _ -> d) 0

            let topCommas =
                Seq.zip (name.Substring(i + 1)) depthAt |> Seq.filter (fun (c, d) -> c = ',' && d = 0) |> Seq.length

            name.Substring(0, i), topCommas + 1

    match tryResolveType clrType with
    | None -> Error $"%s{clrType} is not loaded"
    | Some t ->
        let candidates =
            t.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
            |> Array.filter (fun m ->
                m.Name = baseName
                && m.GetGenericArguments().Length = arity
                && m.GetParameters().Length = argTypes.Length)
            |> Array.toList

        match candidates with
        | [ m ] -> Ok m
        | [] -> Error $"%s{clrType} has no method %s{name} taking %d{argTypes.Length} arguments"
        | several when arity > 0 -> Error $"%s{clrType} has %d{several.Length} generic methods %s{name}"
        | several ->
            Ok(selectOverload $"'%s{clrType}.%s{name}'" "" (several |> List.map (fun m -> m.GetParameters(), m)) argTypes |> snd)

/// The `Bjolang.Runtime.Colour.Lift` overload that takes a delegate of the
/// given shape: `System.Func` or `System.Action` (`delegateName`), with
/// `arity` type arguments.
let resolveLift (delegateName: string) (arity: int) : Result<MethodInfo, string> =
    let wanted = if arity = 0 then delegateName else $"%s{delegateName}`%d{arity}"

    match tryResolveType "Bjolang.Runtime.Colour" with
    | None -> Error "Bjolang.Runtime.Colour is not loaded"
    | Some colour ->
        let fits =
            colour.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
            |> Array.filter (fun m ->
                let ps = m.GetParameters()

                m.Name = "Lift"
                && ps.Length = 1
                && (let t = ps[0].ParameterType
                    (if t.IsGenericType then t.GetGenericTypeDefinition() else t).FullName = wanted))

        match fits with
        | [| m |] -> Ok m
        | _ -> Error $"%d{fits.Length} overloads of Colour.Lift take a %s{wanted}"

/// How C# binds an operator (by its metadata name, `op_Addition`) on
/// operands of given types.
type OperatorBinding =
    /// A predefined operator of this type, by its full name: both operands
    /// are converted to it first.
    | Predefined of string
    /// An operator method declared on an operand's type.
    | UserDefined of MethodInfo
    /// The static abstract operator of a generic-math interface (full name
    /// of its definition, arity), for an operand that is a type parameter.
    | GenericMath of string * int

/// The generic-math interface that declares each operator.
let private genericMathInterfaces =
    dict
        [ "op_Addition", ("System.Numerics.IAdditionOperators", 3)
          "op_Subtraction", ("System.Numerics.ISubtractionOperators", 3)
          "op_Multiply", ("System.Numerics.IMultiplyOperators", 3)
          "op_Division", ("System.Numerics.IDivisionOperators", 3)
          "op_Modulus", ("System.Numerics.IModulusOperators", 3)
          "op_BitwiseAnd", ("System.Numerics.IBitwiseOperators", 3)
          "op_BitwiseOr", ("System.Numerics.IBitwiseOperators", 3)
          "op_ExclusiveOr", ("System.Numerics.IBitwiseOperators", 3)
          "op_OnesComplement", ("System.Numerics.IBitwiseOperators", 3)
          "op_LeftShift", ("System.Numerics.IShiftOperators", 3)
          "op_RightShift", ("System.Numerics.IShiftOperators", 3)
          "op_UnsignedRightShift", ("System.Numerics.IShiftOperators", 3)
          "op_LessThan", ("System.Numerics.IComparisonOperators", 3)
          "op_GreaterThan", ("System.Numerics.IComparisonOperators", 3)
          "op_LessThanOrEqual", ("System.Numerics.IComparisonOperators", 3)
          "op_GreaterThanOrEqual", ("System.Numerics.IComparisonOperators", 3)
          "op_Equality", ("System.Numerics.IEqualityOperators", 3)
          "op_Inequality", ("System.Numerics.IEqualityOperators", 3)
          "op_UnaryNegation", ("System.Numerics.IUnaryNegationOperators", 2) ]

/// The types with predefined arithmetic, comparison and bitwise operators.
let private predefinedNumeric =
    set
        [ "System.SByte"; "System.Byte"; "System.Int16"; "System.UInt16"; "System.Char"
          "System.Int32"; "System.UInt32"; "System.Int64"; "System.UInt64"
          "System.IntPtr"; "System.UIntPtr"; "System.Single"; "System.Double"; "System.Decimal" ]

/// C#'s unary numeric promotion: the narrow integer types become `int`.
let private promoteUnary (t: string) =
    match t with
    | "System.SByte" | "System.Byte" | "System.Int16" | "System.UInt16" | "System.Char" -> "System.Int32"
    | t -> t

/// C#'s binary numeric promotion. `None` where C# rejects the pair.
let private promoteBinary (a: string) (b: string) : string option =
    let a, b = promoteUnary a, promoteUnary b
    let has t = a = t || b = t
    let signed t = t = "System.Int32" || t = "System.Int64" || t = "System.IntPtr"

    if a = b then Some a
    elif has "System.Decimal" then (if has "System.Single" || has "System.Double" then None else Some "System.Decimal")
    elif has "System.Double" then Some "System.Double"
    elif has "System.Single" then Some "System.Single"
    elif has "System.UInt64" then (if signed a || signed b then None else Some "System.UInt64")
    elif has "System.Int64" then Some "System.Int64"
    elif has "System.UIntPtr" || has "System.IntPtr" then None
    elif has "System.UInt32" then (if signed a || signed b then Some "System.Int64" else Some "System.UInt32")
    else Some "System.Int32"

/// The operator C# binds for `metadataName` on operands of these types.
///
/// - An operand that is a type parameter takes the generic-math interface's
///   operator.
/// - Operands of predefined types take the predefined operator after numeric
///   promotion; a shift promotes its left operand alone.
/// - Otherwise an operand's type declares the operator, and its parameters
///   are the operand types.
/// - Returns an error for any other operands.
let resolveOperator (metadataName: string) (operands: HMType list) : Result<OperatorBinding, string> =
    let isTypeParameter t =
        match pruneLocal t with
        | TVar _ -> true
        | _ -> false

    if operands |> List.exists isTypeParameter then
        match genericMathInterfaces.TryGetValue metadataName with
        | true, (name, arity) -> Ok(GenericMath(name, arity))
        | _ -> Error $"no generic-math interface declares %s{metadataName}"
    else
        let clrTypes = operands |> List.map tryClrTypeOf

        if clrTypes |> List.exists Option.isNone then
            Error "an operand has no .NET type"
        else
            let clrTypes = clrTypes |> List.map Option.get
            let names = clrTypes |> List.map (fun t -> t.FullName)
            let isShift = metadataName.EndsWith "Shift"

            let predefined =
                match names with
                | [ a ] when predefinedNumeric.Contains a ->
                    // `-` of a `uint` is a `long`.
                    if metadataName = "op_UnaryNegation" && a = "System.UInt32" then Some "System.Int64"
                    else Some(promoteUnary a)
                | [ "System.Boolean" ] -> Some "System.Boolean"
                | [ a; _ ] when isShift && predefinedNumeric.Contains a -> Some(promoteUnary a)
                | [ a; b ] when predefinedNumeric.Contains a && predefinedNumeric.Contains b -> promoteBinary a b
                | [ "System.Boolean"; "System.Boolean" ] -> Some "System.Boolean"
                | [ a; b ] when a = b && clrTypes.Head.IsEnum -> Some(a.Replace('+', '.'))
                | _ -> None

            match predefined with
            | Some t -> Ok(Predefined t)
            | None ->
                let declared =
                    clrTypes
                    |> List.distinct
                    |> List.collect (fun t ->
                        t.GetMethods(BindingFlags.Public ||| BindingFlags.Static ||| BindingFlags.FlattenHierarchy)
                        |> Array.filter (fun m ->
                            let ps = m.GetParameters()

                            m.Name = metadataName
                            && ps.Length = clrTypes.Length
                            && Array.forall2 (fun (p: ParameterInfo) (t: Type) -> p.ParameterType.FullName = t.FullName) ps (Array.ofList clrTypes))
                        |> Array.toList)
                    |> List.distinctBy (fun m -> m.Module, m.MetadataToken)

                let joined = String.concat ", " names

                let isEquality = metadataName = "op_Equality" || metadataName = "op_Inequality"

                match declared with
                | [ m ] -> Ok(UserDefined m)
                // Reference equality, for classes that declare no `==`.
                | [] when isEquality && clrTypes |> List.forall (fun t -> not t.IsValueType) -> Ok(Predefined "System.Object")
                | [] -> Error $"no %s{metadataName} on %s{joined}"
                | several -> Error $"%d{several.Length} methods %s{metadataName} on %s{joined}"

/// The user-defined conversion a cast from `source` to `target` binds, where
/// one of the two declares it from exactly `source` to exactly `target`.
/// Returns an error for any other cast.
let resolveConversion (source: Type) (target: Type) : Result<MethodInfo, string> =
    let declared =
        [ source; target ]
        |> List.distinct
        |> List.collect (fun t ->
            t.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
            |> Array.filter (fun m ->
                (m.Name = "op_Implicit" || m.Name = "op_Explicit")
                && m.ReturnType = target
                && (match m.GetParameters() with
                    | [| p |] -> p.ParameterType = source
                    | _ -> false))
            |> Array.toList)

    match declared with
    | [ m ] -> Ok m
    | [] -> Error $"no conversion from %s{source.FullName} to %s{target.FullName}"
    | several -> Error $"%d{several.Length} conversions from %s{source.FullName} to %s{target.FullName}"

/// The loaded assembly of each compiled module, by module key. `Pipeline`
/// fills it as it reads imported modules.
let moduleAssemblies =
    System.Collections.Concurrent.ConcurrentDictionary<string, Assembly>()

/// The C# method a call of an imported module function binds to.
///
/// - `moduleKey` is the function's home module, `clrName` its method name as
///   reflection spells it.
/// - A function with a keyword default that is not a constant has two entries
///   of one name: the general one, and one without keyword parameters. A call
///   that passes no keyword arguments binds the keyword-free one, which takes
///   just the positional arguments (`positionalCount`, the rest array
///   included). Any other call binds the entry with the most parameters.
/// - Returns an error when the module is not loaded or has no such method.
let resolveModuleFunction
    (moduleKey: string)
    (clrName: string)
    (positionalCount: int)
    (passesKeywords: bool)
    : Result<MethodInfo, string> =
    match moduleAssemblies.TryGetValue moduleKey with
    | false, _ -> Error $"module %s{moduleKey} is not loaded"
    | true, asm ->
        // `@` escapes a C# keyword in source, and is not part of the name.
        let className =
            $"%s{Naming.namespaceOfKey moduleKey}.%s{Naming.moduleClassName moduleKey}".Replace("@", "")

        match asm.GetType className with
        | null -> Error $"module %s{moduleKey} has no class %s{className}"
        | clrType ->
            let candidates =
                clrType.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
                |> Array.filter (fun m -> m.Name = clrName)
                |> Array.sortBy (fun m -> m.GetParameters().Length)
                |> Array.toList

            let keywordFree =
                candidates |> List.tryFind (fun m -> m.GetParameters().Length = positionalCount)

            match candidates, keywordFree with
            | [], _ -> Error $"%s{className} has no method %s{clrName}"
            | _, Some m when not passesKeywords -> Ok m
            | _ -> Ok(List.last candidates)

/// Documentation-comment IDs of .NET members, in the form Roslyn's
/// `ISymbol.GetDocumentationCommentId` writes for a symbol's
/// `OriginalDefinition`: `M:System.Collections.Generic.List`1.Add(`0)`.
///
/// - Purpose: the C# backend marks each call it resolved with the ID of the
///   member, and the binding check (`CSharpEmit`) compares it with the member
///   Roslyn bound. A backend that writes IL references that member itself.
/// - The ID is of the definition: a member of a constructed type is taken on
///   its generic definition, and a generic method before instantiation.
module DocId =
    /// Set by `BJOLANG_CHECK_BINDING=1`: mark resolved calls in the generated
    /// C#, compile in process, and reject a call Roslyn bound elsewhere.
    let checkBinding: bool = Environment.GetEnvironmentVariable "BJOLANG_CHECK_BINDING" = "1"

    /// A definition's name: namespace, enclosing types and arity marks.
    let rec private definitionName (t: Type) : string =
        if t.IsNested then definitionName t.DeclaringType + "." + t.Name
        elif String.IsNullOrEmpty t.Namespace then t.Name
        else t.Namespace + "." + t.Name

    /// A type as it appears in a member's signature.
    let rec signatureType (t: Type) : string =
        if t.IsGenericParameter then
            if isNull t.DeclaringMethod then $"`%d{t.GenericParameterPosition}"
            else $"``%d{t.GenericParameterPosition}"
        elif t.IsByRef then signatureType (t.GetElementType()) + "@"
        elif t.IsPointer then signatureType (t.GetElementType()) + "*"
        elif t.IsArray then
            let element = signatureType (t.GetElementType())
            if t.IsSZArray then element + "[]"
            else element + "[" + String.Join(",", Array.create (t.GetArrayRank()) "0:") + "]"
        elif t.IsGenericType then
            // A generic definition in a signature stands for itself
            // instantiated at its own parameters. The arguments are shared out
            // over the enclosing types, each taking as many as it adds.
            let args = t.GetGenericArguments()
            let definition = if t.IsGenericTypeDefinition then t else t.GetGenericTypeDefinition()

            let rec chain (d: Type) = if d.IsNested then chain d.DeclaringType @ [ d ] else [ d ]

            let mutable taken = 0

            let parts =
                chain definition
                |> List.map (fun d ->
                    let total = d.GetGenericArguments().Length
                    let own = total - taken
                    let tick = d.Name.IndexOf '`'
                    let bare = if tick >= 0 then d.Name.Substring(0, tick) else d.Name

                    let text =
                        if own > 0 then
                            bare + "{" + String.Join(",", args[taken .. total - 1] |> Array.map signatureType) + "}"
                        else
                            bare

                    taken <- total
                    text)

            let head = List.head parts
            let ns = (List.head (chain definition)).Namespace
            let head = if String.IsNullOrEmpty ns then head else ns + "." + head
            String.Join(".", head :: List.tail parts)
        else
            definitionName t

    /// The member as declared: on its generic type definition, before any
    /// instantiation of its own.
    let definitionOf (m: MethodBase) : MethodBase =
        let m =
            if m.DeclaringType.IsConstructedGenericType then
                MethodBase.GetMethodFromHandle(m.MethodHandle, m.DeclaringType.GetGenericTypeDefinition().TypeHandle)
            else
                m

        match m with
        | :? MethodInfo as mi when mi.IsGenericMethod && not mi.IsGenericMethodDefinition -> mi.GetGenericMethodDefinition() :> MethodBase
        | _ -> m

    /// `M:Type.Name``arity(params)~Return`.
    let ofMethod (m: MethodBase) : string =
        let m = definitionOf m

        let name =
            match m.Name with
            | ".ctor" -> "#ctor"
            | ".cctor" -> "#cctor"
            | n -> n.Replace('.', '#')

        let arity =
            match m with
            | :? MethodInfo as mi when mi.IsGenericMethodDefinition -> $"``%d{mi.GetGenericArguments().Length}"
            | _ -> ""

        let ps = m.GetParameters()

        let parameters =
            if ps.Length = 0 then "" else "(" + String.Join(",", ps |> Array.map (fun p -> signatureType p.ParameterType)) + ")"

        let conversion =
            match m with
            | :? MethodInfo as mi when m.Name = "op_Implicit" || m.Name = "op_Explicit" -> "~" + signatureType mi.ReturnType
            | _ -> ""

        "M:" + definitionName m.DeclaringType + "." + name + arity + parameters + conversion

    /// A method as `ofMethod`; a property as `P:Type.Name`, a field as
    /// `F:Type.Name` and an event as `E:Type.Name`, each on its type's
    /// generic definition.
    let ofMember (m: MemberInfo) : string =
        match m with
        | :? MethodBase as mb -> ofMethod mb
        | _ ->
            let m =
                if m.DeclaringType.IsConstructedGenericType then
                    m.DeclaringType.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs m
                else
                    m

            let prefix =
                match m with
                | :? PropertyInfo -> "P:"
                | :? FieldInfo -> "F:"
                | :? EventInfo -> "E:"
                | _ -> invalidArg (nameof m) $"no documentation ID for %O{m.MemberType} '%s{m.Name}'"

            let parameters =
                match m with
                | :? PropertyInfo as p when p.GetIndexParameters().Length > 0 ->
                    "(" + String.Join(",", p.GetIndexParameters() |> Array.map (fun p -> signatureType p.ParameterType)) + ")"
                | _ -> ""

            prefix + definitionName m.DeclaringType + "." + m.Name.Replace('.', '#') + parameters

    /// The indexer an accessor belongs to, as `ofMember`, for an access
    /// written `x[k]`. The getter of a `ref`-returning indexer stands for its
    /// writes too (`Span<T>`), and is found the same way.
    let ofIndexerAccessor (m: MethodBase) : string =
        let flags = BindingFlags.Public ||| BindingFlags.NonPublic ||| BindingFlags.Instance ||| BindingFlags.Static ||| BindingFlags.DeclaredOnly

        let isAccessor (a: MethodInfo) = not (isNull a) && a.MetadataToken = m.MetadataToken && a.Module = m.Module

        match m.DeclaringType.GetProperties flags |> Array.tryFind (fun p -> isAccessor p.GetMethod || isAccessor p.SetMethod) with
        | Some p -> ofMember p
        | None -> ofMethod m
