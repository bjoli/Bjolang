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

/// What a compiled module publishes about itself, and the only reader and
/// writer for it.
///
/// One string, the metadata section of the module's interface file
/// (`Bjolang.Runtime.BjoInterfaceFile`), read back by `Pipeline` when somebody
/// imports the resulting `.dll`. It carries everything an importer needs that
/// the emitted C# cannot express: the types of exported bindings, the traits
/// and impls those bindings dispatch through, the foreign imports they resolve
/// overloads against, the bodies that may be inlined at a call site, and the
/// names that are macros rather than functions.
///
/// Types are kept as Bjolang type syntax rather than a structure of their own.
/// They are re-resolved against the *importing* module's registry anyway, so a
/// second representation would be a second parser to keep in step with the
/// first.
module Bjolang.ModuleMetadata

open System.Text

/// Bumped whenever a field's meaning changes such that an older assembly would
/// be misread. Adding an optional field does not require it: a reader of the
/// same version writes and reads the same field list.
/// 2: a type name is a *key* — the module that declared it and the name it was
/// declared under — rather than the bare name source wrote. An assembly built
/// before this reads as though its types were somebody else's.
/// 3: a function with both keyword and rest parameters declares the rest array
/// under `Naming.restParamName` rather than its own name, because such a call
/// has to pass it by name. An assembly built before this declares it under the
/// name its source wrote, and a call that leaves a keyword out cannot be
/// written against it at all.
/// 4: `TypeDecls` holds the types the module *exported*, rather than every type
/// it declared. An assembly built before this offers its private types as
/// though they were public, and knows nothing of the `(Opaque ...)` shape an
/// `#:opaque` export is published as.
/// 5: a `def/trait` may carry a `(#:clr-constraint ...)` clause. Strictly an
/// added field, so a reader of this version is unaffected — but an assembly
/// built *after* this and read by a compiler built before it would fail in the
/// parser, naming the clauses a trait body may hold, rather than saying the
/// assembly is from another version.
/// 6: two lists about *bodies* rather than signatures. `BlockingDefs` names the
/// exports whose call parks the thread it runs on — an assembly built before
/// this offers none, so an importing module's blocking lint stops at every call
/// into it, silently, and at exactly the calls worth reporting since the whole
/// port surface lives behind one. `DoubleDefs` names the exports written with
/// `defbjouble`; without it an importer sees only the ordinary copy and a
/// bjoroutine calling one parks where it should suspend.
/// Version 7 metadata format: We now use fully namespace-qualified names (e.g. `BjoMod.std.set`) instead of just filenames to identify modules. This prevents collisions when a project imports two files that share the same name (like `utils.bjo`) from different directories.
/// 8: `ConstrainedBodies` carries the body of every exported function with a
/// `(where ...)`, so that an importer can monomorphise a call to one. An
/// assembly built before this publishes none, which is not an error and not
/// visible in any answer — every call into it keeps passing a dictionary, which
/// is what all of them did before the field existed.
/// 9: `HashMacros`, the `def/hash-extend`s, beside the other two macro lists.
/// 10: `ReExportedTypes`, the types a module publishes that it did not declare.
/// An assembly built before this offers none, and a facade built before this
/// would have been unable to say it anyway — the form was refused.
/// 11: `Deps` names a *module* where the dependency's source belongs to a
/// package — `(std prelude)` rather than `/home/someone/lib/std/prelude.dll`.
/// An assembly built before this names the directories of the machine it was
/// built on, so a package fetched into another project links against files that
/// are not there.
/// 12: `Frameworks`, the shared frameworks a module actually resolved types
/// from, plus what its own imports recorded. An executable's runtimeconfig is
/// built from the entry module's set, so an assembly built before this would
/// produce a program the host refuses to start — the field is positional, and
/// a reader of an older version could not find the fields after it either.
/// 13: an `#:opaque` type is published whole, `#:opaque` included, rather than
/// as an `(Opaque ...)` head, and a published body marks the code another
/// module wrote with `(%origin "key" ...)`. A reader of 12 would register the
/// representation as visible to all code, and read a marker as a call.
/// 14: a published union case with a payload is written `(: Case type ...)`.
/// A reader of 13 would refuse every such case as an unknown type form.
/// 15: an exported binding says whether it is a method. A reader of 14 would
/// read that flag as the next binding's name.
/// 16: `CarriedTypes`, other modules' types that what a module publishes names.
/// A reader of 15 would read the list as the extern declarations.
/// 17: `MacroTraitMethods`, the trait methods a macro's module sees. A reader
/// of 16 would read the list as the blocking definitions.
/// 18: `TraitOrigins`, the module that declared each trait a module re-exports.
/// A reader of 17 would read the list as the impl declarations.
/// 19: an exported binding says whether it is a `def/mutable`. A reader of 18
/// would read that flag as the next binding's name.
/// 20: a published body says whether it was written `#:inline`. A reader of 19
/// would read that flag as the next body's name.
/// 21: an exported binding says whether it is implicit: published only because
/// a published body names it. An importer binds such a name under its
/// qualified reference alone, so that source cannot call it and nothing of the
/// importer's can take it over. A reader of 20 would read that flag as the next
/// binding's name.
/// 22: an exported binding carries the text of its `(:deprecated ...)`, or
/// nothing. A reader of 21 would read that text as the next binding's name.
/// 23: a trait declared outside the standard library, and each of its methods,
/// is named by its key (`Naming.traitKey`), and its bare name is a spelling of
/// it. Read under the bare name, such a trait would be taken for another.
/// 24: an inline template names its implementation by `TypedAST.implKey`, which
/// holds the target's arguments where the head alone does not name it:
/// `List(int)` rather than `List`. A reader of 23 would file such a template
/// under a key no call names.
/// 25: `WaitingDefs`, the exports whose call waits for another thread, after
/// `BlockingDefs`. A reader of 24 would read the list as the `defbjouble`s.
/// 26: `RunTimeTypeParams`, the type parameters of each exported generic
/// function that it uses at run time, after `WaitingDefs`.
/// 27: `ClauseMacros`, the `def/loop-clause`s, after `HashMacros`. A reader of 26
/// would read the list as the trait methods a macro sees.
/// 28: a number type with a unit is written `(units double key^1 'u^1/2)`. A
/// reader of 27 would read it as a type constructor named `units`.
/// 29: `UnitDecls`, the module's `def/dimension`, `def/unit` and `def/prefix`
/// as source, after `Frameworks`.
/// 30: a constrained body carries its keyword parameters and their defaults,
/// after `Params`. A reader of 29 would read them as the body.
/// 31: a macro entry carries its transformer's name after the module, so that
/// a module can publish a macro it imported. A reader of 30 would read that
/// name as the next entry's.
/// 32: `AccMacros`, the `def/acc-clause`s, after `ClauseMacros`. A reader of 31
/// would read the list as the trait methods a macro sees.
/// 33: `ElsewhereParams`, the parameters that each exported function runs on
/// another thread, after `RunTimeTypeParams`. A reader of 32 would read the
/// list as the `defbjouble`s.
/// 34: `DefectTypes`, the exception types the module marks `#:defect`, after
/// `UnitDecls`. A reader of 33 would stop before it.
/// 35: a published `import/extern` or `import/class` clause can carry
/// `#:raises (T ...)` or `#:no-raise`, which a reader of 34 rejects.
/// 36: `RaisingDefs`, the conditions each export can raise, after
/// `DefectTypes`. A reader of 35 would stop before it.
/// 37: a published type definition can carry `#:carries (T ...)`, which a
/// reader of 36 rejects.
let currentVersion = 37

/// An exported binding: enough to bind its name and give it a type.
type ExportedDef = {
    Name: string
    /// Bjolang type syntax, as `Exports.exportedDef` wrote it.
    TypeText: string
    /// `(where ...)` as written, or `""` for an unconstrained binding.
    ConstraintsText: string
    /// The module and original name this export ultimately came from, when the
    /// exporting module was only a facade for it. The importer then emits a
    /// qualified reference to the origin instead of binding a local extern.
    Origin: (string * string) option
    /// A `defun`, at its origin. A reference to one may be passed as a lambda
    /// calling it; a `def` holding a function has to be read once.
    IsMethod: bool
    /// A `def/mutable`, which a REPL entry after it may `set!`.
    IsMutable: bool
    /// Not in the module's `(export ...)`: published only because a published
    /// body names it. An importer binds it under its qualified reference and
    /// under no name source can write, so a private helper stays private and
    /// two libraries' helpers of one name do not meet.
    IsImplicit: bool
    /// What to write in its place, from a `(:deprecated ...)`, or `""` for a
    /// binding that is not deprecated.
    Deprecated: string
}

/// A method body an importing module may splice at a call site.
type InlineTemplateEntry = {
    TraitName: string
    MethodName: string
    /// The implementation the body belongs to, by its `TypedAST.implKey`.
    ImplKey: string
    OriginModule: string
    /// Parameter names, body and qualification map stay three distinct fields.
    /// Bundling the parameters and body into a lambda would be worse than
    /// redundant: `infer`'s `EFun` case binds each parameter to a fresh
    /// metavariable in a scope of its own, discarding exactly the concrete
    /// argument types the inliner supplies.
    Params: string list
    /// A serialized Bjolang expression.
    Body: string
    Qualification: (string * string) list
}

/// The body of a constrained generic, so an importer can make a copy of it at a
/// ground instantiation and drop the dictionary.
///
/// The same four fields an `InlineTemplateEntry` carries, and for the same
/// reasons — the signature is not among them because it is already in `Defs`,
/// under this same name.
type ConstrainedBodyEntry = {
    Name: string
    OriginModule: string
    Params: string list
    /// The keyword parameters in the order they were declared, each with its
    /// default as a serialized Bjolang expression.
    Keywords: (string * string) list
    /// A serialized Bjolang expression.
    Body: string
    Qualification: (string * string) list
    /// Written `#:inline`, so an importer copies it at every plain call.
    Inline: bool
}

/// A type another module declared, published under a spelling of this one's.
///
/// The counterpart of `ExportedDef.Origin` for the type namespace, and it
/// carries more for the reason that makes the two different: a binding is
/// reached through a *reference*, and the importer can emit one as soon as it
/// knows where the member lives, whereas a type has to be *registered* before
/// a signature naming it will resolve. So the declaration travels along —
/// under the key its own module gave it, which is the whole point. Two modules
/// publishing the same declaration publish the same key, and a key resolves to
/// itself, so there is one type however many facades stand in front of it.
///
/// It is deliberately not in `TypeDecls`. Everything there was declared *here*
/// and is re-keyed to this module when it is read back; one of these is
/// already keyed and must not be.
type ReExportedType = {
    /// The spelling this module publishes it under, which is the name its
    /// `(re-export ...)` wrote.
    Name: string
    /// The key the declaring module gave it.
    Key: string
    /// That module, so that the importer registers the declaration as its
    /// owner's rather than as the facade's — and so that the bare spelling of
    /// each of a union's cases can be derived rather than published beside it.
    OriginModule: string
    /// The declaration itself, as `Exports.serializeTypeDef` wrote it.
    Decl: string
}

/// One macro an assembly publishes.
///
/// - `Name`: the name it is published under.
/// - `ModuleName`: the module that defines it, whose assembly holds the
///   transformer and whose exports its templates resolve against.
/// - `Transformer`: its name in that module. `Name` differs from it only for a
///   macro this module imported under another name and exports again.
///
/// The same shape for a pattern macro, which differs only in the table it is
/// registered into.
type MacroEntry =
    { Name: string
      ModuleName: string
      Transformer: string }

/// The imported macros the module being compiled names in its `(export ...)`
/// or `(re-export ...)`.
///
/// - Set by `Pipeline` when it parses that module, which takes the names out
///   of the declaration: a macro has no binding to check.
/// - Published by `Exports.metadata` beside the module's own macros, with the
///   module that defines each one, so an importer loads the transformer from
///   there.
let reExportedMacros = Compilation.Per<MacroEntry list>((fun () -> []))

/// The same, for the imported `def/pattern`s, `def/hash-extend`s,
/// `def/loop-clause`s and `def/acc-clause`s the module exports again.
let reExportedPatternMacros = Compilation.Per<MacroEntry list>((fun () -> []))
let reExportedHashMacros = Compilation.Per<MacroEntry list>((fun () -> []))
let reExportedClauseMacros = Compilation.Per<MacroEntry list>((fun () -> []))
let reExportedAccMacros = Compilation.Per<MacroEntry list>((fun () -> []))

/// What the templates of `reExportedMacros` may name: each binding of their
/// modules' exports, as (module, name). `Exports.metadata` publishes the ones
/// this module can see as implicit exports, so an importer that reaches the
/// macro only through this module can check its expansions.
let reExportedMacroScope = Compilation.Per<(string * string) list>((fun () -> []))

/// Declaration groups are separate fields because an importer has to read them
/// in this order: a trait's signature may name a type an `import/class` alias
/// introduced, and an impl's inline template may call an `import/extern` one.
type Metadata = {
    Version: int
    /// Assemblies to link. Transitive, and deliberately not imported: this is
    /// where the code of anything re-exported through this module lives.
    ///
    /// An entry is either a module name written as source writes it —
    /// `(std prelude)` — or an absolute path. The name is used wherever the
    /// dependency's source belongs to a package, because a path is a fact about
    /// the machine that did the build: a library fetched into a second project
    /// would otherwise link the first project's copy, or nothing at all. A path
    /// is what is left for an assembly with no source and for a file under no
    /// package, neither of which has a name to resolve.
    Deps: string list
    TypeDecls: string list
    /// The types this module re-exported: somebody else's declarations, under
    /// somebody else's keys. Read before `TypeDecls`, because one of this
    /// module's own types may name one of these.
    ReExportedTypes: ReExportedType list
    /// The declarations of other modules' types that something published here
    /// names, and of the types those name in turn. An importer that does not
    /// import the declaring module still has a value of such a type, and needs
    /// the declaration to read its fields or take it apart. Unlike a
    /// re-exported type, no spelling goes with it: `Name` is empty, and nothing
    /// comes into scope.
    CarriedTypes: ReExportedType list
    ExternDecls: string list
    TraitDecls: string list
    /// The module that declared each trait in `TraitDecls` another module
    /// declared, by trait name. A trait declared here is not listed.
    ///
    /// A trait's name is not a key the way a type's is, so without this an
    /// importer would take a re-exported trait for this module's: the REPL
    /// would look for its doc here, where none is published.
    TraitOrigins: (string * string) list
    ImplDecls: string list
    Defs: ExportedDef list
    InlineTemplates: InlineTemplateEntry list
    Macros: MacroEntry list
    /// The `def/pattern`s. A separate list because they are registered into a
    /// separate table: a name may be an ordinary export and a pattern macro.
    PatternMacros: MacroEntry list
    /// The `def/hash-extend`s, by bare name: `fl` for `#fl(...)`.
    HashMacros: MacroEntry list
    /// The `def/loop-clause`s: macros for the sequence of a loop's `:for`.
    ClauseMacros: MacroEntry list
    /// The `def/acc-clause`s: macros for the collector of a loop's `:acc`.
    AccMacros: MacroEntry list
    /// The trait methods the module sees, its own and those it imports, when it
    /// publishes a macro. A template's call to one dispatches on the trait where
    /// it expands, rather than reaching whatever the caller binds by that name.
    MacroTraitMethods: string list
    /// Exported definitions whose call parks the thread it runs on.
    ///
    /// A separate list rather than a flag on `ExportedDef` because it is about
    /// the *body*, and an `ExportedDef` is otherwise entirely about the
    /// signature — a re-exported facade has a signature to publish and no body
    /// to have analysed.
    BlockingDefs: string list
    /// Exported definitions whose call waits for another thread or fiber: a
    /// subset of `BlockingDefs`. An importer's initialiser that calls one while
    /// a thread uses the importer is a deadlock, which the compiler refuses.
    WaitingDefs: string list
    /// For each exported generic function that uses type parameters at run
    /// time (see `ClrConstraints.runTimeParams`): its name, and the index and
    /// name of each such parameter, written `name|0=a,2=c`.
    RunTimeTypeParams: string list
    /// For each exported function with an `#:elsewhere` marker: its name and
    /// the positions of the parameters named, counted from the last
    /// positional parameter, which is 0. Written `name|0,2`.
    ElsewhereParams: string list
    /// Exported definitions written with `defbjouble`, and so having a
    /// suspending copy beside them.
    ///
    /// The copy is published as an ordinary entry in `Defs`, under the name
    /// `Naming.suspendingCopy` gives it — so this list is written names only,
    /// and the reader derives the twin with the same function. Two spellings of
    /// one fact would be a pair that can disagree.
    DoubleDefs: string list
    /// The bodies of exported definitions carrying a `(where ...)`.
    ///
    /// Unlike `DoubleDefs`, the copy cannot be derived on the far side: which
    /// instantiations exist is the importer's business and not this module's,
    /// so what crosses is the body and the importer makes the copies it needs.
    ConstrainedBodies: ConstrainedBodyEntry list
    /// The shared frameworks this module needs at run time: the ones a type was
    /// actually resolved from while it was compiled, and the ones its imports
    /// recorded.
    ///
    /// Actually resolved rather than declared, which is the whole point: a pure
    /// router module inside a package that declares ASP.NET records nothing, so
    /// a command-line tool importing only the router runs on a machine with no
    /// ASP.NET runtime installed.
    Frameworks: string list
    /// The module's `def/dimension`, `def/unit` and `def/prefix`, as source,
    /// in the order written. An importer checks them as its own.
    UnitDecls: string list
    /// The exception types that the module's `import/class` clauses mark
    /// `#:defect`, by their .NET names (`DotNetInterop.clrTypeName`).
    ///
    /// A list of its own rather than a mark on the class import, because a
    /// class import crosses only when its alias is exported, and the kind of
    /// a type matters to an importer whatever the alias: an exported function
    /// can raise a type whose alias stays in the module. See `Defects`.
    DefectTypes: string list

    /// The conditions each export can raise (`RaiseGraph`), one entry per
    /// export that can raise one: `name|T1,T2`, the types by their .NET
    /// names. Transitive, as `BlockingDefs` is.
    RaisingDefs: string list
}

let empty = {
    Version = currentVersion
    Deps = []
    TypeDecls = []
    ReExportedTypes = []
    CarriedTypes = []
    ExternDecls = []
    TraitDecls = []
    TraitOrigins = []
    ImplDecls = []
    Defs = []
    InlineTemplates = []
    Macros = []
    PatternMacros = []
    HashMacros = []
    ClauseMacros = []
    AccMacros = []
    MacroTraitMethods = []
    BlockingDefs = []
    WaitingDefs = []
    RunTimeTypeParams = []
    ElsewhereParams = []
    DoubleDefs = []
    ConstrainedBodies = []
    Frameworks = []
    UnitDecls = []
    DefectTypes = []
    RaisingDefs = []
}

/// Nothing worth writing: an executable, or a library that exports nothing.
///
/// `BlockingDefs` is not among the tests: it names definitions that are already
/// in `Defs`, so it cannot be the only thing a module has.
let isEmpty (m: Metadata) =
    m.Deps.IsEmpty
    && m.TypeDecls.IsEmpty
    && m.ReExportedTypes.IsEmpty
    && m.ExternDecls.IsEmpty
    && m.TraitDecls.IsEmpty
    && m.ImplDecls.IsEmpty
    && m.Defs.IsEmpty
    && m.InlineTemplates.IsEmpty
    && m.Macros.IsEmpty
    && m.PatternMacros.IsEmpty
    && m.HashMacros.IsEmpty
    && m.ClauseMacros.IsEmpty
    && m.AccMacros.IsEmpty
    // A library that exports nothing but uses ASP.NET still has to say so: the
    // set travels to whatever links it, and an attribute that was never emitted
    // says nothing at all.
    && m.Frameworks.IsEmpty
    && m.UnitDecls.IsEmpty

/// Whether a module has an interface file (`Bjolang.Runtime.BjoInterfaceFile`):
/// it publishes metadata, or docs.
let hasInterface (m: Metadata) (docs: string) : bool = not (isEmpty m) || docs <> ""


// ---------------------------------------------------------------------------
// The format
// ---------------------------------------------------------------------------
//
// Every value is a length-prefixed string: `<chars>:<text>`. Lists write their
// count as one of those and then their items.
//
// Length prefixes rather than delimiters because the payload is arbitrary
// source text — an inline template body carries quotes, parentheses and
// newlines by construction, and every delimiter worth choosing appears in one.
// Nothing here escapes anything, so nothing here can disagree with an escaper
// about what it did.

let private putStr (sb: StringBuilder) (s: string) =
    sb.Append(s.Length).Append(':').Append(s) |> ignore

let private putList (sb: StringBuilder) (put: StringBuilder -> 'a -> unit) (items: 'a list) =
    putStr sb (string items.Length)
    for item in items do
        put sb item

let private putPair (sb: StringBuilder) (a: string, b: string) =
    putStr sb a
    putStr sb b

let private putOpt (sb: StringBuilder) (put: StringBuilder -> 'a -> unit) (x: 'a option) =
    match x with
    | Some v ->
        putStr sb "1"
        put sb v
    | None -> putStr sb "0"

type private Cursor = { Text: string; mutable Pos: int }

let private getStr (c: Cursor) : string =
    let colon = c.Text.IndexOf(':', c.Pos)

    if colon < 0 then
        failwith "Malformed module metadata: expected a length-prefixed value."

    let len =
        match System.Int32.TryParse(c.Text.Substring(c.Pos, colon - c.Pos)) with
        | true, n when n >= 0 && colon + 1 + n <= c.Text.Length -> n
        | _ -> failwith "Malformed module metadata: bad length prefix."

    let s = c.Text.Substring(colon + 1, len)
    c.Pos <- colon + 1 + len
    s

let private getList (get: Cursor -> 'a) (c: Cursor) : 'a list =
    let n = int (getStr c)
    [ for _ in 1..n -> get c ]

let private getPair (c: Cursor) : string * string =
    let a = getStr c
    let b = getStr c
    a, b

let private getOpt (get: Cursor -> 'a) (c: Cursor) : 'a option =
    if getStr c = "1" then Some(get c) else None

let private putDef (sb: StringBuilder) (d: ExportedDef) =
    putStr sb d.Name
    putStr sb d.TypeText
    putStr sb d.ConstraintsText
    putOpt sb putPair d.Origin
    putStr sb (if d.IsMethod then "1" else "0")
    putStr sb (if d.IsMutable then "1" else "0")
    putStr sb (if d.IsImplicit then "1" else "0")
    putStr sb d.Deprecated

let private getDef (c: Cursor) : ExportedDef =
    let name = getStr c
    let typeText = getStr c
    let constraintsText = getStr c
    let origin = getOpt getPair c
    let isMethod = getStr c = "1"
    let isMutable = getStr c = "1"
    let isImplicit = getStr c = "1"
    let deprecated = getStr c

    { Name = name
      TypeText = typeText
      ConstraintsText = constraintsText
      Origin = origin
      IsMethod = isMethod
      IsMutable = isMutable
      IsImplicit = isImplicit
      Deprecated = deprecated }

let private putTemplate (sb: StringBuilder) (t: InlineTemplateEntry) =
    putStr sb t.TraitName
    putStr sb t.MethodName
    putStr sb t.ImplKey
    putStr sb t.OriginModule
    putList sb putStr t.Params
    putStr sb t.Body
    putList sb putPair t.Qualification

let private getTemplate (c: Cursor) : InlineTemplateEntry =
    let traitName = getStr c
    let methodName = getStr c
    let implKey = getStr c
    let originModule = getStr c
    let params' = getList getStr c
    let body = getStr c
    let qualification = getList getPair c

    { TraitName = traitName
      MethodName = methodName
      ImplKey = implKey
      OriginModule = originModule
      Params = params'
      Body = body
      Qualification = qualification }

let private putConstrainedBody (sb: StringBuilder) (b: ConstrainedBodyEntry) =
    putStr sb b.Name
    putStr sb b.OriginModule
    putList sb putStr b.Params
    putList sb putPair b.Keywords
    putStr sb b.Body
    putList sb putPair b.Qualification
    putStr sb (if b.Inline then "1" else "0")

let private getConstrainedBody (c: Cursor) : ConstrainedBodyEntry =
    let name = getStr c
    let originModule = getStr c
    let params' = getList getStr c
    let keywords = getList getPair c
    let body = getStr c
    let qualification = getList getPair c
    let isInline = getStr c = "1"

    { Name = name
      OriginModule = originModule
      Params = params'
      Keywords = keywords
      Body = body
      Qualification = qualification
      Inline = isInline }

let private putReExportedType (sb: StringBuilder) (t: ReExportedType) =
    putStr sb t.Name
    putStr sb t.Key
    putStr sb t.OriginModule
    putStr sb t.Decl

let private getReExportedType (c: Cursor) : ReExportedType =
    let name = getStr c
    let key = getStr c
    let originModule = getStr c
    let decl = getStr c

    { Name = name
      Key = key
      OriginModule = originModule
      Decl = decl }

let private putMacro (sb: StringBuilder) (m: MacroEntry) =
    putStr sb m.Name
    putStr sb m.ModuleName
    putStr sb m.Transformer

let private getMacro (c: Cursor) : MacroEntry =
    let name = getStr c
    let moduleName = getStr c
    let transformer = getStr c

    { Name = name
      ModuleName = moduleName
      Transformer = transformer }

let serialize (m: Metadata) : string =
    let sb = StringBuilder()
    putStr sb (string m.Version)
    putList sb putStr m.Deps
    putList sb putStr m.TypeDecls
    putList sb putReExportedType m.ReExportedTypes
    putList sb putReExportedType m.CarriedTypes
    putList sb putStr m.ExternDecls
    putList sb putStr m.TraitDecls
    putList sb putPair m.TraitOrigins
    putList sb putStr m.ImplDecls
    putList sb putDef m.Defs
    putList sb putTemplate m.InlineTemplates
    putList sb putMacro m.Macros
    putList sb putMacro m.PatternMacros
    putList sb putMacro m.HashMacros
    putList sb putMacro m.ClauseMacros
    putList sb putMacro m.AccMacros
    putList sb putStr m.MacroTraitMethods
    putList sb putStr m.BlockingDefs
    putList sb putStr m.WaitingDefs
    putList sb putStr m.RunTimeTypeParams
    putList sb putStr m.ElsewhereParams
    putList sb putStr m.DoubleDefs
    putList sb putConstrainedBody m.ConstrainedBodies
    putList sb putStr m.Frameworks
    putList sb putStr m.UnitDecls
    putList sb putStr m.DefectTypes
    putList sb putStr m.RaisingDefs
    sb.ToString()

/// `assemblyPath` names the dependency in the error, because the fix is to
/// rebuild *it* and the compilation that fails is somebody else's.
let deserialize (assemblyPath: string) (text: string) : Metadata =
    let c = { Text = text; Pos = 0 }

    let version =
        match System.Int32.TryParse(getStr c) with
        | true, v -> v
        | _ ->
            failwithf
                $"'%s{assemblyPath}' has unreadable Bjolang metadata. Rebuild it with this compiler version."

    if version <> currentVersion then
        failwithf
            $"'%s{assemblyPath}' was built by a different version of the Bjolang compiler (metadata version %d{version}, this compiler reads %d{currentVersion}). Rebuild it with this compiler version."

    let deps = getList getStr c
    let typeDecls = getList getStr c
    let reExportedTypes = getList getReExportedType c
    let carriedTypes = getList getReExportedType c
    let externDecls = getList getStr c
    let traitDecls = getList getStr c
    let traitOrigins = getList getPair c
    let implDecls = getList getStr c
    let defs = getList getDef c
    let templates = getList getTemplate c
    let macros = getList getMacro c
    let patternMacros = getList getMacro c
    let hashMacros = getList getMacro c
    let clauseMacros = getList getMacro c
    let accMacros = getList getMacro c
    let macroTraitMethods = getList getStr c
    let blockingDefs = getList getStr c
    let waitingDefs = getList getStr c
    let runTimeTypeParams = getList getStr c
    let elsewhereParams = getList getStr c
    let doubleDefs = getList getStr c
    let constrainedBodies = getList getConstrainedBody c
    let frameworks = getList getStr c
    let unitDecls = getList getStr c
    let defectTypes = getList getStr c
    let raisingDefs = getList getStr c

    { Version = version
      Deps = deps
      TypeDecls = typeDecls
      ReExportedTypes = reExportedTypes
      CarriedTypes = carriedTypes
      ExternDecls = externDecls
      TraitDecls = traitDecls
      TraitOrigins = traitOrigins
      ImplDecls = implDecls
      Defs = defs
      InlineTemplates = templates
      Macros = macros
      PatternMacros = patternMacros
      HashMacros = hashMacros
      ClauseMacros = clauseMacros
      AccMacros = accMacros
      MacroTraitMethods = macroTraitMethods
      BlockingDefs = blockingDefs
      WaitingDefs = waitingDefs
      RunTimeTypeParams = runTimeTypeParams
      ElsewhereParams = elsewhereParams
      DoubleDefs = doubleDefs
      ConstrainedBodies = constrainedBodies
      Frameworks = frameworks
      UnitDecls = unitDecls
      DefectTypes = defectTypes
      RaisingDefs = raisingDefs }
