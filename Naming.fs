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

module Bjolang.Naming

open System

/// Whether a name has to be written `@name` to be an identifier in C# at all.
///
/// Applied to one *segment* of a name rather than to the whole of it. A name
/// arriving here may be a path — `Refable_Stopwatch.Instance.ref`, or a module
/// class and a member — and C# reads every segment of one as an identifier, so
/// a member called `ref` needs the escape exactly as much as a bare `ref` does.
/// Checking the whole string instead matches none of the cases below the moment
/// a dot appears, which is how `(ref sw 'ms)` came to emit `.Instance.ref(...)`
/// against a method declared `@ref`.
let private escapeReserved (s: string) =
    match s with
    | "class" | "struct" | "public" | "private" | "protected" | "internal" | "static" | "readonly" | "var" | "ref" | "out" | "in" | "params" | "new" | "return" | "if" | "else" | "while" | "for" | "foreach" | "do" | "switch" | "case" | "default" | "break" | "continue" | "goto" | "try" | "catch" | "finally" | "throw" | "lock" | "typeof" | "sizeof" | "is" | "as" | "true" | "false" | "null" | "void" | "object" | "string" | "int" | "bool"
    // The rest of the built-in type names. A Bjolang `double` or `long` is a
    // perfectly ordinary identifier, and one named after a C# type keyword used
    // to be emitted bare — producing C# that does not parse.
    | "double" | "float" | "decimal" | "char" | "byte" | "sbyte" | "short" | "ushort" | "uint" | "long" | "ulong" | "nint" | "nuint"
    | "abstract" | "base" | "checked" | "const" | "delegate" | "enum" | "event" | "explicit" | "extern" | "fixed" | "implicit" | "interface" | "namespace" | "operator" | "override" | "sealed" | "stackalloc" | "this" | "unchecked" | "unsafe" | "using" | "virtual" | "volatile" -> "@" + s
    | _ -> s

/// A character C# allows in an identifier: letters, digits, `_`, and the
/// marks and formatting characters that may follow them.
let private identifierChar (r: Text.Rune) =
    Text.Rune.IsLetterOrDigit r
    || r.Value = int '_'
    || (match Text.Rune.GetUnicodeCategory r with
        | Globalization.UnicodeCategory.NonSpacingMark
        | Globalization.UnicodeCategory.SpacingCombiningMark
        | Globalization.UnicodeCategory.ConnectorPunctuation
        | Globalization.UnicodeCategory.Format
        | Globalization.UnicodeCategory.LetterNumber -> true
        | _ -> false)

/// Anything else, as `_u` and its codepoint: `😀` is `_u1F600_`, and
/// `radius^2` is `radius_u5E_2`. Most ASCII punctuation has a spelling of its
/// own in `sanitizeIdent` by then; this catches the rest of ASCII and all of
/// Unicode, which a Bjolang name may hold and a C# one may not.
let private escapeUnidentifiable (part: string) =
    if part |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_' || c = '@' || c = '.') then
        part
    else
        let sb = Text.StringBuilder()

        for r in part.EnumerateRunes() do
            if identifierChar r || r.Value = int '@' || r.Value = int '.' then
                sb.Append(r.ToString()) |> ignore
            else
                sb.Append($"_u%X{r.Value}_") |> ignore

        sb.ToString()

/// `sanitizeIdent` without the memo.
let private sanitizeUncached (s: string) =
    let s = s.Replace("::", ".").Replace("-", "sub").Replace("?", "_QMARK").Replace("!", "_BANG").Replace("+", "add").Replace("*", "mul").Replace("/", "div").Replace("<", "lt").Replace(">", "gt").Replace("=", "eq").Replace("'", "").Replace("&", "arg_").Replace("#", "hash__")

    let segment (part: string) =
        let part = escapeUnidentifiable part
        let part = if part.Length > 0 && Char.IsDigit(part[0]) then "_" + part else part
        escapeReserved part

    if s.Contains "." then
        s.Split('.') |> Array.map segment |> String.concat "."
    else
        segment s

/// Every name sanitized so far. The same names are asked about again and
/// again — by every pass that compares emitted spellings and by codegen at
/// every reference — and each answer takes a dozen string replacements.
let private sanitized = System.Collections.Concurrent.ConcurrentDictionary<string, string>()

/// How a Bjolang name is spelled in C#.
///
/// Deliberately **not** injective: `a-b` and `asubb` both come out as `asubb`.
/// Anything that invents a binder therefore has to distinguish it by something
/// other than its base name — which is what `Gensym`'s `__N` suffix is for.
///
/// The name may be a path, and `::` is normalized to `.` here, so the escaping
/// and the leading-digit fix are applied to each segment: both are about what
/// makes an *identifier*, and a path is a sequence of them.
///
/// `#` is only ever the first character of a hash macro's transformer, `#fl`.
let sanitizeIdent (s: string) = Cache.getOrAdd sanitized s sanitizeUncached

/// The Bjolang name each C# spelling was sanitized from, for every name the
/// source of this compilation has written (`Gensym.writtenNames`). For a
/// debugger's view of the locals, which sees only C# names; built once for a
/// whole PDB rather than searched for each local.
///
/// - A spelling two names share is left out: the sanitizing is not
///   injective, and of two names it could have been, neither is the answer.
/// - Only this compilation's names: the names a process has sanitized depend
///   on what it compiled before, and a PDB built from them differed between
///   builds of the same module.
let originals () : System.Collections.Generic.Dictionary<string, string> =
    let table = System.Collections.Generic.Dictionary<string, string>()
    let shared = System.Collections.Generic.HashSet<string>()

    for name in Gensym.writtenNames () do
        let original = Name.text name
        let emitted = sanitizeIdent original

        if table.ContainsKey emitted then shared.Add emitted |> ignore else table[emitted] <- original

    for emitted in shared do
        table.Remove emitted |> ignore

    table

/// The C# parameter a keyword argument arrives in.
///
/// Keyword arguments are passed as C# *named* arguments, so this name is the
/// calling convention: the declaration and every call site — including one in
/// another assembly, compiling against a `.dll` — have to spell it the same
/// way. That is also why `AlphaRename` is forbidden from renaming a keyword
/// parameter.
///
/// The prefix goes on *before* sanitizing rather than after. A keyword named
/// after a C# keyword — `#:base`, `#:default` — sanitizes to `@base`, and
/// prefixing that gives `__kw_@base`, which is not an identifier at all and
/// emitted C# that does not parse. `__kw_base` needs no escape and never did:
/// the prefix is what takes it out of the reserved set.
let keywordParamName (kwName: string) = sanitizeIdent ("__kw_" + kwName)

/// The C# parameter a rest argument arrives in, for a function that also takes
/// keyword arguments.
///
/// Such a call has to be able to leave a keyword out, and the rest parameter
/// sits *after* the keyword ones — C# puts `params` last and gives no choice
/// about it. Leaving a keyword out therefore moves the array out of the
/// position it would be passed in, so the array has to be named too, and a name
/// the call site can spell is one it does not have to look up. A single fixed
/// name is enough: there is only ever one rest parameter.
///
/// A function with no keyword parameters keeps its own name for it. Nothing can
/// be left out of such a call, so the array is passed positionally and there is
/// nothing to disambiguate.
let restParamName = "__rest"

/// The suspending half of a `defbjouble`, under the name it is emitted with.
///
/// It has no Bjolang name — nothing writes it, and no diagnostic mentions it —
/// but it *is* an ordinary top-level definition once the split has happened, so
/// it needs a key to be bound under and published as. Derived rather than
/// published, so that an importing module can name the twin of anything it was
/// told is a double without the origin having to spell both.
///
/// A stack trace naming `readsubline__bjo` is acceptable; a compiler error
/// naming it is not, which is what the `defbjouble` diagnostics are careful
/// about.
let suspendingCopy (name: string) = name + "__bjo"

/// Whether this name is one of those, which is how a pass tells a generated
/// definition from a written one.
let isSuspendingCopy (name: string) = name.EndsWith("__bjo", StringComparison.Ordinal)

/// `suspendingCopy` of a name.
let suspendingCopyOf (name: Name) : Name = Name.ofString (suspendingCopy (Name.text name))

/// The copy of a constrained function that `Monomorphise` made for one
/// instantiation, `key` being a spelling of the type arguments it was made at.
///
/// The infix goes ahead of any colour suffix, so that `suspendingCopy` applied
/// to a specialised name gives that copy's twin: `f__at_int__bjo` rather than
/// `f__bjo__at_int`. Only the first spelling leaves `isSuspendingCopy` — and
/// with it every `DoubleDefs` lookup that goes through `writtenName` — still
/// answering correctly about a specialised name.
let specializedCopy (name: string) (key: string) = name + "__at_" + key

/// Splits a name qualified by a module class (e.g. `prelude_Module::vec->str`) 
/// into its qualifier and base name. Returns `None` if it carries no such qualifier.
///
/// Stripping the qualifier is necessary because registries (like `DoubleDefs`) are keyed 
/// by the unqualified written names, but inlined trait bodies refer to their callees 
/// using qualified names.
/// We specifically check for the `_Module` suffix to distinguish module qualifiers 
/// from trait landing pads (e.g. `Foldable_List::fold`).
let splitModuleQualified (name: string) : (string * string) option =
    match name.LastIndexOf("::", StringComparison.Ordinal) with
    | -1 -> None
    | i ->
        let qualifier = name.Substring(0, i)

        if qualifier.EndsWith("_Module", StringComparison.Ordinal) then
            Some(qualifier, name.Substring(i + 2))
        else
            None

/// Determines if a `::` name qualifies a module binding rather than a trait 
/// implementation method. This distinction is important because their type arguments 
/// map differently in the emitted C# code.
let isModuleQualified (name: string) = (splitModuleQualified name).IsSome

/// The name as written, with any module-class qualifier taken off. What a
/// registry keyed by written names has to be asked with.
let writtenName (name: string) =
    match splitModuleQualified name with
    | Some(_, bare) -> bare
    | None -> name

/// `writtenName` of a name.
let writtenNameOf (name: Name) : Name = Name.ofString (writtenName (Name.text name))

/// Whether a set of binding names holds `name`, as it is or as written.
///
/// An implicit export is bound in the importer under its qualified reference,
/// `BjoMod.bjosql.core_Module::expected`, so a set made from the importer's
/// bindings holds that spelling and not the bare one. A name bound under its
/// written name holds the bare one. Ask with both.
let namedIn (names: Set<string>) (name: string) =
    Set.contains name names || Set.contains (writtenName name) names

/// Puts `name`'s module qualifier, if it had one, onto `replacement`.
/// This ensures we don't accidentally drop the qualifier after looking up 
/// an unqualified name in a registry.
let requalifyLike (name: string) (replacement: string) =
    match splitModuleQualified name with
    | Some(qualifier, _) -> qualifier + "::" + replacement
    | None -> replacement

/// This is the base namespace for all compiled modules (e.g., `BjoMod`).
/// We append a hash to all child namespaces so that a user module named `Set`
/// compiles to `BjoMod.Set_1234abcd` instead of `BjoMod.Set`. This prevents
/// user modules from accidentally colliding with built-in .NET namespaces.
[<Literal>]
let moduleNamespaceRoot = "BjoMod"

/// Checks if a string is one of our internal module keys (which start with `BjoMod.`).
/// We use this to distinguish our own module identifiers from standard .NET fully-qualified names.
let isModuleKey (name: string) =
    name.StartsWith(moduleNamespaceRoot + ".", StringComparison.Ordinal)

/// Extracts the namespace from a module key by stripping off the final name segment (e.g., given `BjoMod.foo.bar`, returns `BjoMod.foo`).
let namespaceOfKey (key: string) =
    match key.LastIndexOf '.' with
    | i when i > 0 -> key.Substring(0, i)
    | _ -> ""

/// Extracts the final segment of a module key (e.g., given `BjoMod.foo.bar`, returns `bar`).
/// We use this to get the bare name of a type or module when emitting C# code, since the C# code will already be inside the correct `namespace` block.
let emittedTypeName (name: string) =
    if isModuleKey name then name.Substring(name.LastIndexOf '.' + 1) else name

/// The module a source or assembly path is known by.
///
/// A module is named after its file, with the two characters that separate a
/// C# identifier folded away. Everything that has to name another file's module
/// — the import graph, the metadata a `.dll` publishes, the macro table — has
/// to arrive at the same answer, so there is one spelling of the rule.
///
/// Gets the base name of a module from its file path (e.g., `/path/to/my-module.bjo` becomes `my_module`). If passed an already-formatted module key, it just extracts the final segment.
let moduleNameOfPath (path: string) : string =
    if isModuleKey path then
        emittedTypeName path
    else
        IO.Path.GetFileNameWithoutExtension(path).Replace(".", "_").Replace("-", "_")

/// The C# class a module's declarations are emitted into.
///
/// Takes a module name or the path it came from, indifferently. A module is
/// named after its source file, so the name can hold characters no C#
/// identifier may hold — or start with a digit, as `006_lib.bjo` does. Every
/// site that spells this class has to agree on the answer: the class definition,
/// the `using static` for it, a qualified reference to one of its bindings, and
/// the generated entry point.
let moduleClassName (moduleName: string) =
    sanitizeIdent (moduleNameOfPath moduleName) + "_Module"

/// Generates a short, 8-character hex string from a SHA-256 hash. Used to create unique suffixes for namespaces.
let private shortHash (text: string) : string =
    use sha = Security.Cryptography.SHA256.Create()

    Text.Encoding.UTF8.GetBytes text
    |> sha.ComputeHash
    |> Array.take 4
    |> Array.map (fun b -> b.ToString "x2")
    |> String.concat ""

let private identSegment (s: string) =
    sanitizeIdent (s.Replace(".", "_").Replace("-", "_"))

/// Determines the C# namespace for a module based on its directory path.
///
/// All files in the same directory share a namespace. A file that belongs to a
/// package is named after the package and its path below it, so the same source
/// compiled from two different directories — a dependency fetched into two
/// projects — is the same module with the same assembly name. For a file under
/// no package we hash the directory's filesystem ID and inode (its device and
/// inode where there is no ID, its absolute path where there are none), which
/// is unique but only on this machine.
///
/// Note: This function requires an absolute file path, not just a module name.
let moduleNamespace (path: string) : string =
    let full = IO.Path.GetFullPath path

    match Paths.identityOf full with
    | Some identity ->
        match Paths.shadowedBy identity full with
        | Some owner ->
            failwithf
                "'%s' is in package %s at %s, so it is the module %s — but that name belongs to package %s at %s. One of the two packages has to give up the directory: a module name has one file."
                full
                (Paths.showPackageName identity.Root.Name)
                identity.Root.Directory
                (Paths.showPackageName identity.ModuleName)
                (Paths.showPackageName owner.Name)
                owner.Directory
        | None ->

        // The file's own name is not part of the namespace — `moduleKeyOfPath`
        // appends it — so what is left is the package name and the directories
        // below it.
        let segments =
            identity.ModuleName
            |> List.truncate (identity.ModuleName.Length - 1)
            |> List.map identSegment

        $"""%s{moduleNamespaceRoot}.%s{String.concat "." segments}"""
    | None ->
        let dir =
            match IO.Path.GetDirectoryName full with
            | null | "" -> IO.Path.GetPathRoot full
            | d -> d

        let leaf =
            match IO.Path.GetFileName dir with
            | null | "" -> "root"
            | l -> identSegment l

        // By the filesystem's ID and the inode where there are both, so that
        // two spellings of one directory (a bind mount, a symlink) give one
        // namespace, and so does every boot: a btrfs device number changes
        // from boot to boot. By device and inode where there is no ID.
        let key =
            match Paths.fileKey dir, Bjolang.Runtime.FsListing.FilesystemId dir with
            | Some(_, inode), [| id |] -> $"fs%d{id}:%d{inode}"
            | Some(device, inode), _ -> $"%d{device}:%d{inode}"
            | None, _ -> dir

        $"%s{moduleNamespaceRoot}.%s{leaf}_%s{shortHash key}"

/// Generates the unique internal identifier for a module, combining its namespace and filename.
/// This key is used everywhere in the compiler to track the module's types, constructors,
/// and metadata, ensuring that two files named `utils.bjo` in different directories are treated as completely separate modules.
let moduleKeyOfPath (path: string) : string =
    if isModuleKey path then
        path
    else
        $"%s{moduleNamespace path}.%s{moduleNameOfPath path}"

/// The internal name given to the compiled `.dll` assembly.
/// We use the full module key so that if a project has multiple files named `utils.bjo`
/// in different folders, they compile into `.dll`s with distinct internal assembly names and don't conflict when loaded by the .NET runtime.
let assemblyName = moduleKeyOfPath

/// Generates the fully qualified C# class name that will hold the module's top-level functions.
let qualifiedModuleClassName (path: string) =
    let key = moduleKeyOfPath path
    $"%s{namespaceOfKey key}.%s{moduleClassName key}"

/// The class a module's bindings are qualified with in a `qualifiedBinding`:
/// `BjoMod.bjosql.core_Module` for a module key, the class name alone for
/// any other module.
let qualifiedModuleClass (moduleName: string) =
    if isModuleKey moduleName then
        $"%s{namespaceOfKey moduleName}.%s{moduleClassName moduleName}"
    else
        moduleClassName moduleName

/// The reference an inlined body uses for a free name that belongs to a module.
///
/// A spliced body may land next to a local of the same name, so a bare
/// identifier is not good enough: it would bind to the local. `Codegen` rewrites
/// `::` to `.` and recognizes the `_Module` prefix as a qualification rather
/// than a trait implementation's method.
///
/// A module key is qualified with its namespace as well — `BjoMod.bjosql.core_Module`
/// — because two packages may each have a `core`, and the class name alone
/// cannot say which. `Codegen` writes the namespace out only where it has to.
let qualifiedBinding (moduleName: string) (name: string) =
    $"%s{qualifiedModuleClass moduleName}::%s{name}"

/// A static method of the runtime's `BjolangRuntime` class, by its Bjolang
/// name, for a call the checker inserts (`apply`'s `list->array`).
///
/// - No program can write or bind the name, since no source spells `::`, so
///   no binding of the bare name can capture the call.
/// - `sanitizeIdent` spells it `BjolangRuntime.listsubgtarray`.
let runtimeMethod (name: string) : string = "BjolangRuntime::" + name

/// The Bjolang name of the method a `runtimeMethod` name calls.
let (|RuntimeMethod|_|) (name: string) : string option =
    if name.StartsWith("BjolangRuntime::", StringComparison.Ordinal) then
        Some(name.Substring "BjolangRuntime::".Length)
    else
        None

/// Whether a name is one `qualifiedBinding` made: no source spells `::`.
let isQualifiedBinding (name: string) = name.Contains "::"

/// The types that belong to no module.
///
/// `List`, `Option`, `Syntax` and the rest are the runtime's, declared by no
/// `.bjo` and named the same wherever they are mentioned — so there is no
/// declaring module to key them by, and they are the names `typeKey` never
/// produces. A program *declaring* one of these names is a different thing: it
/// gets a type of its own, keyed like any other, which is what keeps the two
/// apart. `Prelude.emptyRegistry` seeds its `LocalTypes` from this.
let builtinTypeNames =
    Set.ofList
        [ "List"; "Vec"; "VecBuilder"; "ListBuilder"; "VecCursor"; "StringCursor"
          "StringBuilder"; "Seq"; "SeqEnumerator"; "Option"; "Result"; "Keyword"; "Symbol"; "Array"; "Param"; "DynEnv"
          "Promise"; "Event"; "Chan"; "CancelToken"; "CancelReason"; "Scope"; "Owned"; "AsyncSeq"; "Syntax" ]

/// The builtins only `std/eq` may name, and the module that may name them.
///
/// All three are .NET's own equality, which is what `std/eq` writes the `Eq`
/// implementations for the primitive types in terms of. They are shut away
/// because materialization emits a record's `Equals` as a call to its `Eq`
/// impl: an impl written with one of these would call itself forever, and the
/// resulting stack overflow names neither the impl nor the type.
///
/// A spliced inline template is checked under the module its body came from, so
/// `std/eq`'s own implementations still inline into every caller.
let eqPrivateBindings = Set.ofList [ "clr-eq"; "clr-equals"; "clr-hash" ]

let eqModuleName = "eq"

/// Whether a module key names a file of the installed standard library.
///
/// `moduleNamespace` gives a file under `lib/` a namespace made of its
/// relative path segments — `BjoMod.std.clr_ord` — and every other file one
/// salted with a directory hash, so the prefix is the test. Used where the
/// library is allowed something user code is not: its `Eq` and `Ord`
/// implementations for .NET types delegate to the very members .NET consults,
/// which no compiler check could establish of an arbitrary body.
let isStdModuleKey (key: string) =
    key.StartsWith(moduleNamespaceRoot + ".std.", StringComparison.Ordinal)

/// The name a declared type — or one of its constructors — is known by
/// everywhere except in source.
///
/// A Bjolang type is nominal, and its identity is the module that declared it
/// plus the name it was declared under. The pair is collapsed into one string
/// because everything keyed on a type is keyed on a *name*: the
/// implementations, the unions, the inline templates, the impl class C# gets
/// emitted as. Two modules may therefore each declare a `Banana` and mean two
/// types.
///
/// Source goes on writing the bare name. `registerTypeDefs` files a spelling
/// for it in the table an import modifier's type spellings go in, and
/// `TypeEnv.originalTypeName` resolves it before any registry is consulted.
///
/// A declaration that shadows a runtime type is keyed like any other: a module
/// declaring its own `Option` gets `main__Option`, distinct from the `Option`
/// nothing declared, and neither can be taken for the other.
///
/// Idempotent for a declaration that already carries *this* module's key,
/// which is what a `.dll`'s own type declarations read back look like: the
/// prefix being tested for is one this function just built, so nothing here
/// has to guess where a key divides.
/// Generates the fully qualified C# prefix for types defined in this module.
/// This prefix is added to internal type names to prevent collisions between types with the same name in different files.
/// The module's flat name and `__`, which every type and case name of the
/// module is prefixed with.
///
/// The `@` an escaped module name carries is dropped: it is there to make a
/// reserved word an identifier, and a name with `__Type` after it is not a
/// reserved word. Keeping it produced `@lock__Locked`, which is a legal
/// declaration and an illegal *part* of one — the impl class generated
/// beside it came out as `Trait_@lock__Locked`, which does not parse. Same
/// reasoning as `keywordParamName` above.
let private flatPrefixCache =
    System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal)

let private typePrefixCache =
    System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal)

let private flatPrefix (moduleKey: string) =
    Cache.getOrAdd flatPrefixCache moduleKey (
        fun key -> (sanitizeIdent (moduleNameOfPath key)).TrimStart('@') + "__"
    )

let private typePrefix (moduleKey: string) =
    Cache.getOrAdd typePrefixCache moduleKey (
        fun key ->
            let flat = flatPrefix key

            if isModuleKey key then
                namespaceOfKey key + "." + flat
            else
                flat
    )

let typeKey (moduleKey: string) (typeName: string) : string =
    if moduleKey = "" then
        typeName
    else
        let prefix = typePrefix moduleKey
        if typeName.StartsWith(prefix, StringComparison.Ordinal) then typeName else prefix + typeName

/// The key of the case `caseName` of the union with key `unionKey`, declared
/// in `moduleKey`: the union's key, a `.`, and the case's name with the
/// module's prefix, `BjoMod.x.paint__Colour.paint__Red`.
///
/// The union is part of the key so that two unions of one module may each
/// have a case of one name. The last segment is what `emittedTypeName` gives,
/// and so the name of the case's C# class, which is nested in the union's.
/// A name that is a key already is left as it is.
let caseKey (moduleKey: string) (unionKey: string) (caseName: string) : string =
    if moduleKey = "" || caseName.StartsWith(typePrefix moduleKey, StringComparison.Ordinal) then
        caseName
    else
        unionKey + "." + flatPrefix moduleKey + caseName

/// The key of the union, for a key `caseKey` made; `None` for any other name.
///
/// A case key's last segment and its union's both begin with the module's
/// flat name and `__`. A type key's segment before its last is a namespace,
/// which does not.
let unionOfCaseKey (key: string) : string option =
    match key.LastIndexOf '.' with
    | i when i > 0 && key.StartsWith(moduleNamespaceRoot + ".", StringComparison.Ordinal) ->
        let union = key.Substring(0, i)
        let last = key.Substring(i + 1)
        let unionLast = union.Substring(union.LastIndexOf '.' + 1)

        match last.IndexOf("__", StringComparison.Ordinal) with
        | j when j > 0 && unionLast.Length > j + 2 && unionLast.StartsWith(last.Substring(0, j + 2), StringComparison.Ordinal) -> Some union
        | _ -> None
    | _ -> None

/// The name source wrote, given a key and the module that declared it.
///
/// The exact inverse of `typeKey` and `caseKey` — a prefix this module built
/// is removed again, rather than a division guessed at — so that an importer
/// can offer the bare spelling of a type or a case it read out of a `.dll`. A
/// name that does not carry the prefix was not keyed by this module and is its
/// own bare name.
let bareTypeName (moduleName: string) (key: string) : string =
    if moduleName = "" then
        key
    else
        let prefix = typePrefix moduleName

        if key.StartsWith(prefix, StringComparison.Ordinal) then
            let rest = key.Substring(prefix.Length)
            let flat = flatPrefix moduleName

            // A case key: the union's name, `.`, and the case's prefixed name.
            match rest.LastIndexOf '.' with
            | i when i > 0 && rest.AsSpan(i + 1).StartsWith(flat.AsSpan(), StringComparison.Ordinal) ->
                rest.Substring(i + 1 + flat.Length)
            | _ -> rest
        else
            key

/// The module and the name a key is made of, for a name that looks like one.
///
/// Display only, and the one place that guesses: `typeKey` and `bareTypeName`
/// are told which module they are dealing with and a diagnostic is not. A
/// module whose own name contains `__` is therefore reported a little wrong —
/// which costs a reader a moment and costs a program nothing, since no
/// resolution goes through here.
let typeKeyParts (name: string) : (string * string) option =
    // Remove the namespace hash so that error messages show a clean name like `module/Type` instead of `module_1234abcd/Type`.
    let bare = emittedTypeName name

    match bare.IndexOf("__", StringComparison.Ordinal) with
    | i when i > 0 && i + 2 < bare.Length -> Some(bare.Substring(0, i), bare.Substring(i + 2))
    | _ -> None

/// How a type or constructor name reads in a diagnostic.
///
/// A key is a module and a name spelled as one string, and a reader needs both
/// halves: two `Banana`s in one message are told apart only by where each was
/// declared. Written with a `/` so that it composes inside a larger type —
/// `(List banana_a/Banana)` — and because that is the shape `prefix-types`
/// gives a disambiguating spelling anyway.
let showTypeName (name: string) : string =
    match typeKeyParts name with
    | Some(moduleName, typeName) -> moduleName + "/" + typeName
    | None -> name

/// Where a trait key or a method key divides: the length of the module part
/// and its `__`, or 0 for a name that is not a key.
///
/// The first `__` divides it, which `traitKey` makes true by keeping `__` out
/// of the module part. A suspending copy's `__bjo` is after the name, and is
/// not looked at.
let private traitKeyPrefixLength (key: string) : int =
    let stem = if key.EndsWith("__bjo", StringComparison.Ordinal) then key.Substring(0, key.Length - 5) else key

    match stem.IndexOf("__", StringComparison.Ordinal) with
    | i when i > 0 && i + 2 < stem.Length && not (stem.StartsWith("dyn ", StringComparison.Ordinal)) -> i + 2
    | _ -> 0

/// What the module of each REPL entry is called before its number:
/// `Bjo_Repl_7`.
let replEntryModulePrefix = "Bjo_Repl_"

/// Whether a module key, or the key of a type a module declared, is a REPL
/// entry's.
let isReplEntry (key: string) =
    (emittedTypeName key).StartsWith(replEntryModulePrefix, StringComparison.Ordinal)

/// Every trait key and method key this process has made or read, for
/// `Diagnostics.humanize`, which shows each as the name source wrote.
let traitKeys = System.Collections.Concurrent.ConcurrentDictionary<string, int>()

/// The name a declared trait — or one of its methods — is known by
/// everywhere except in source: `pretty_a__Pretty`, `pretty_a__pretty`.
///
/// A trait is nominal like a type, so two modules may each declare a
/// `Pretty` and mean two traits. Source goes on writing the bare name, which
/// is filed as a spelling of the key, as a type's is.
///
/// The module part is the module's flat name, without the namespace a type
/// key has: a trait's name goes into C# identifiers in many places — its
/// interface, the impl classes, the dictionary parameters — and each of them
/// is one identifier, not a path. A `__` in it is made `_`, so that the first
/// `__` of a key is where it divides, and a method's key can be made from its
/// trait's key alone (`traitMethodKey`). A facade passes on another module's
/// trait, and what it knows of the trait is the key.
///
/// A trait of the standard library keeps its bare name. The compiler names
/// several of them (`Eq`, `Ord`, `Num`, `Iterable`), and the library declares
/// one trait of each name. A trait of another module with the name of a
/// standard one is keyed, so it is a trait of its own.
///
/// A name that is a key already is left as it is, which is what a `.dll`'s
/// trait declarations look like read back. So a trait whose own name has `__`
/// in it is taken for a key.
let traitKey (moduleKey: string) (name: string) : string =
    if moduleKey = "" || isStdModuleKey moduleKey then
        name
    elif traitKeyPrefixLength name > 0 then
        traitKeys.TryAdd(name, 0) |> ignore
        name
    else
        let flat = (sanitizeIdent (moduleNameOfPath moduleKey)).TrimStart('@')

        let rec single (s: string) =
            if s.Contains "__" then single (s.Replace("__", "_")) else s

        let key = single flat + "__" + name
        traitKeys.TryAdd(key, 0) |> ignore
        key

/// The key of a method of the trait with key `traitKey`: the trait's module
/// part and the method's name. A method of a trait that is not keyed is not
/// keyed either.
let traitMethodKey (traitKey: string) (methodName: string) : string =
    match traitKeyPrefixLength traitKey with
    | 0 -> methodName
    | n ->
        let key = traitKey.Substring(0, n) + methodName
        traitKeys.TryAdd(key, 0) |> ignore
        key

/// The name source wrote, for a trait key or a method key. The inverse of
/// `traitKey` and `traitMethodKey`.
let bareTraitName (key: string) : string =
    match traitKeyPrefixLength key with
    | 0 -> key
    | n -> key.Substring n

/// How a trait or a method name reads in a diagnostic: the name source wrote.
///
/// A trait is shown without its module because a message about a trait names
/// one trait, nearly always: two traits of one name meet only in a program
/// that uses both, and there the import's prefix tells them apart.
let showTraitName (name: string) : string = bareTraitName name

/// Formats a type name for error messages, including the directory name only if it's necessary to distinguish it from another type with the same name. This prevents confusing errors like 'Expected Type but got Type'.
let showQualifiedTypeName (name: string) : string =
    if not (isModuleKey name) then
        showTypeName name
    else
        let ns = namespaceOfKey name
        let tag = ns.Substring(min ns.Length (moduleNamespaceRoot.Length + 1))

        if tag = "" then showTypeName name else tag + "/" + showTypeName name

// ---------------------------------------------------------------------------
// Trait Objects
// ---------------------------------------------------------------------------

/// The constructor key a trait object type — `(dyn ->str)` — carries as its
/// `TCon` name.
///
/// Spaces in the string are intentional: no user-defined type or .NET type can
/// contain spaces, guaranteeing that a `dyn` type key never conflicts with
/// declared types in `Implementations`, `ImplTargets`, or `Records`.
///
/// Associated type names are embedded in the key following the trait name in
/// declaration order, matching the positional `TCon` arguments. This allows
/// `Codegen.serializeHMType` and `DotNetInterop.showType` to format surface
/// syntax such as `(dyn Foldable #:item int)` without requiring access to a
/// trait registry.
let dynTypeName (traitName: string) (assocNames: string list) =
    String.concat " " ("dyn" :: traitName :: assocNames)

let isDynType (name: string) = name.StartsWith("dyn ", StringComparison.Ordinal)

/// The trait whose implementation a dynamic type erases.
let dynTraitOf (name: string) : string option =
    if isDynType name then
        Some(name.Split(' ')[1])
    else
        None

/// Names of associated types in declaration order, aligned with `TCon` argument
/// indices.
let dynAssocNamesOf (name: string) : string list =
    if isDynType name then
        name.Split(' ') |> Array.toList |> List.skip 2
    else
        []

/// Interface exposed by a dynamic box: trait methods with receiver parameter
/// omitted. This is the C# interface type emitted for `TCon(dynTypeName ...)`.
let dynInterfaceName (traitName: string) = traitName + "_Dyn"

/// Class name for the box holding the value and its dictionary.
let dynBoxName (traitName: string) = traitName + "_DynBox"

/// Static factory method name for the box. `::` signals `Codegen` to emit
/// class type arguments before the dot, matching conditional impl `Make` calls.
let dynBoxFactoryName (traitName: string) = dynBoxName traitName + "::Make"

/// Class name for the auto-generated trait implementation on the dyn type itself.
let dynImplName (traitName: string) = traitName + "_DynImpl"

/// The C# spelling of a Bjolang type parameter.
let typeParamName (name: string) = "T_" + name.TrimStart('\'')

/// The canonical key a type parameter is tracked under, independent of whether
/// the source wrote it quoted.
let typeParamKey (name: string) = name.TrimStart('\'')

// The key helpers above, for callers that hold names. Each converts at the
// edge and returns a name.

/// `typeKey` of a type name.
let typeKeyOf (moduleKey: string) (typeName: Name) : Name =
    Name.ofString (typeKey moduleKey (Name.text typeName))

/// `bareTypeName` of a type key.
let bareTypeNameOf (moduleName: string) (key: Name) : Name =
    Name.ofString (bareTypeName moduleName (Name.text key))

/// `traitMethodKey` of a trait key and a method name.
let traitMethodKeyOf (traitKey: Name) (methodName: Name) : Name =
    Name.ofString (traitMethodKey (Name.text traitKey) (Name.text methodName))

/// `bareTraitName` of a trait key.
let bareTraitNameOf (key: Name) : Name = Name.ofString (bareTraitName (Name.text key))

/// `qualifiedBinding` of a binding name.
let qualifiedBindingOf (moduleName: string) (name: Name) : Name =
    Name.ofString (qualifiedBinding moduleName (Name.text name))
