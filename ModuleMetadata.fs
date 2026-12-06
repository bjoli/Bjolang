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
/// The metadata section of the module's interface file
/// (`Bjolang.Runtime.BjoInterfaceFile`), binary, read back by `Pipeline` when
/// somebody imports the resulting `.dll`. It carries everything an importer needs that
/// the emitted C# cannot express: the types of exported bindings, the traits
/// and impls those bindings dispatch through, the foreign imports they resolve
/// overloads against, the bodies that may be inlined at a call site, and the
/// names that are macros rather than functions.
///
/// Types are kept as Bjolang type syntax rather than a structure of their own.
/// They are re-resolved against the *importing* module's registry anyway, so a
/// second representation would be a second parser to keep in step with the
/// first.
///
/// Code (bodies, declarations, signatures) is a type parameter of the records:
/// - `Exports` builds them with source text (`Published`).
/// - `deserialize` returns them with `Code`, the forms the reader made of that
///   text when the module was written. An importer parses those, and does not
///   lex or read the text again.
module Bjolang.ModuleMetadata

open System.Collections.Generic
open System.IO
open System.Text
open Bjolang.Ast
open Bjolang.Lexer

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
/// 38: the section is binary: a string table, the names to reserve, and each
/// code field as forms rather than text (see "The format" below). An exported
/// binding carries its signature as one declaration.
/// 39: a form's range is two positions, each relative to the one before it. A
/// reader of 38 would read them as four absolute numbers.
let currentVersion = 39

/// Published code as an importer reads it: the forms the reader made of one
/// text, decoded from the interface file when asked for.
///
/// - `Forms shift` decodes the forms, every line moved down by `shift`. Each
///   call decodes again: a caller that needs them twice keeps them.
/// - `Lines`, `Start` and `End` are those of the text. `formsOf` uses `Lines`
///   to give texts read as one the ranges of the text they would make joined
///   by newlines, which is how the importer read them before.
/// - A range's `File` is the assembly's path and its `Module` is `""`, as
///   lexing the text there made them.
type Code =
    { Lines: int
      Start: Lexer.Position
      End: Lexer.Position
      Forms: int -> SExpr list }

/// The forms of `codes`, read as one text: each one's lines follow the
/// previous one's.
let formsOf (codes: Code list) : SExpr list =
    let rec go (shift: int) (codes: Code list) =
        match codes with
        | [] -> []
        | c :: rest -> c.Forms shift @ go (shift + c.Lines) rest

    go 0 codes

/// An exported binding: enough to bind its name and give it a type.
type ExportedDef<'code> = {
    Name: string
    /// The declaration `(: name type)` or `(: name type (where ...))`, as
    /// `signatureText` writes it. One declaration rather than its parts, so
    /// that an importer parses what the writer read.
    Signature: 'code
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
type InlineTemplateEntry<'code> = {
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
    Body: 'code
    Qualification: (string * string) list
}

/// The body of a constrained generic, so an importer can make a copy of it at a
/// ground instantiation and drop the dictionary.
///
/// The same four fields an `InlineTemplateEntry` carries, and for the same
/// reasons — the signature is not among them because it is already in `Defs`,
/// under this same name.
type ConstrainedBodyEntry<'code> = {
    Name: string
    OriginModule: string
    Params: string list
    /// The keyword parameters in the order they were declared, each with its
    /// default as a serialized Bjolang expression.
    Keywords: (string * 'code) list
    /// A serialized Bjolang expression.
    Body: 'code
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
type ReExportedType<'code> = {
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
    Decl: 'code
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
type Metadata<'code> = {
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
    TypeDecls: 'code list
    /// The types this module re-exported: somebody else's declarations, under
    /// somebody else's keys. Read before `TypeDecls`, because one of this
    /// module's own types may name one of these.
    ReExportedTypes: ReExportedType<'code> list
    /// The declarations of other modules' types that something published here
    /// names, and of the types those name in turn. An importer that does not
    /// import the declaring module still has a value of such a type, and needs
    /// the declaration to read its fields or take it apart. Unlike a
    /// re-exported type, no spelling goes with it: `Name` is empty, and nothing
    /// comes into scope.
    CarriedTypes: ReExportedType<'code> list
    ExternDecls: 'code list
    TraitDecls: 'code list
    /// The module that declared each trait in `TraitDecls` another module
    /// declared, by trait name. A trait declared here is not listed.
    ///
    /// A trait's name is not a key the way a type's is, so without this an
    /// importer would take a re-exported trait for this module's: the REPL
    /// would look for its doc here, where none is published.
    TraitOrigins: (string * string) list
    ImplDecls: 'code list
    Defs: ExportedDef<'code> list
    InlineTemplates: InlineTemplateEntry<'code> list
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
    ConstrainedBodies: ConstrainedBodyEntry<'code> list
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
    UnitDecls: 'code list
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

/// What `Exports` builds and `serialize` writes: code as source text.
type Published = Metadata<string>

/// The declaration an `ExportedDef` carries for `name`, of type `typeText`,
/// with the `(where ...)` clause `constraintsText` unless it is `""`.
let signatureText (name: string) (typeText: string) (constraintsText: string) : string =
    if constraintsText = "" then
        $"(: %s{name} %s{typeText})"
    else
        $"(: %s{name} %s{typeText} %s{constraintsText})"

/// The text of `signature` (`signatureText name ...`) after the name: the type
/// and the constraints.
let signatureTypes (name: string) (signature: string) : string =
    signature.Substring(3 + name.Length, signature.Length - 4 - name.Length)

let empty<'code> : Metadata<'code> = {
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
let isEmpty (m: Metadata<'code>) =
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
let hasInterface (m: Metadata<'code>) (docs: string) : bool = not (isEmpty m) || docs <> ""




// ---------------------------------------------------------------------------
// The format
// ---------------------------------------------------------------------------
//
// Binary. Every integer is an unsigned LEB128 varint, and every string is an
// index into the string table.
//
// - The version, as a varint, so that a reader of another version stops there.
// - The string table: a count, then each string as a byte length and UTF-8.
// - The names to reserve: a count, then strings. Every symbol of every code
//   field, once. `deserialize` passes each to `Gensym.reserve`, which lexing
//   the text did when the text was what crossed.
// - The fields, in the order `serialize` writes them. A list is a count and
//   its items, an option is 0, or 1 and the value, and a flag is 0 or 1.
//
// A code field is the reader's forms of the text, not the text:
//
// - Its lines, the start of its first form and the end of its last, as varints
//   (line, then column).
// - The byte length of its forms, so that a reader can skip them and decode
//   them later (`Code.Forms`).
// - The forms: a count, then each form. A list is the byte 0, its start, a
//   count, its items and its end. An atom is its token's tag (`tokenTag`),
//   the token's payload, its start and its end.
// - A position is relative to the one written before it in the same code
//   field; the first is relative to line 1, column 0. One varint `v`: when
//   bit 0 is clear, the line is the same and `v >>> 1` is the column's
//   difference, zigzag-encoded. When it is set, `v >>> 1` is the line's
//   difference, zigzag-encoded, and the column follows as a varint. A
//   token's start and end are usually one byte each.
//
// Forms rather than text because lexing and reading the published code was
// about a tenth of every compile that imports the prelude. Forms rather than
// parsed declarations because parsing invents names (`Gensym.fresh`) and
// consults the macros of the importing compilation, and reading does neither
// for anything a module publishes: published code holds no `#(...)`, the one
// form the reader invents names for.

/// The byte that starts an atom whose token is `t`. A list starts with 0.
let private tokenTag (t: Lexer.Token) : byte =
    match t with
    | Lexer.Hash -> 1uy
    | Lexer.Quote -> 2uy
    | Lexer.LParen -> 3uy
    | Lexer.RParen -> 4uy
    | Lexer.LBracket -> 5uy
    | Lexer.RBracket -> 6uy
    | Lexer.LBrace -> 7uy
    | Lexer.RBrace -> 8uy
    | Lexer.Comma -> 9uy
    | Lexer.CommaAt -> 10uy
    | Lexer.SynQuote -> 11uy
    | Lexer.Colon -> 12uy
    | Lexer.Dot -> 13uy
    | Lexer.Spread -> 14uy
    | Lexer.StringLit _ -> 15uy
    | Lexer.CharLit _ -> 16uy
    | Lexer.BoolLit _ -> 17uy
    | Lexer.ResolvedSymbol _ -> 18uy
    | Lexer.NumberLit _ -> 19uy
    | Lexer.Keyword _ -> 20uy
    | Lexer.Symbol _ -> 21uy
    | Lexer.TypeVar _ -> 22uy
    | Lexer.QuotedSymbol _ -> 23uy

let private putUInt (out: Stream) (n: int) =
    let mutable v = uint32 n

    while v >= 0x80u do
        out.WriteByte(byte (v ||| 0x80u))
        v <- v >>> 7

    out.WriteByte(byte v)

/// The state of one `serialize`: the string table and the symbols to reserve,
/// both in the order first met, so that equal metadata gives equal bytes.
type private Writer =
    { Indices: Dictionary<string, int>
      Table: ResizeArray<string>
      Symbols: HashSet<int>
      SymbolOrder: ResizeArray<int>
      /// The position written last in the current code field (`putAt`).
      mutable Line: int
      mutable Column: int
      /// The forms of a text: read as a body (`true`) or as a type
      /// declaration (`false`). See `serialize`.
      Read: bool -> string -> SExpr list }

let private indexOf (w: Writer) (s: string) : int =
    match w.Indices.TryGetValue s with
    | true, i -> i
    | _ ->
        let i = w.Table.Count
        w.Indices[s] <- i
        w.Table.Add s
        i

let private putStr (w: Writer) (out: Stream) (s: string) = putUInt out (indexOf w s)

let private putFlag (out: Stream) (b: bool) = out.WriteByte(if b then 1uy else 0uy)

let private putList (out: Stream) (put: Stream -> 'a -> unit) (items: 'a list) =
    putUInt out items.Length

    for item in items do
        put out item

let private putPosition (out: Stream) (p: Lexer.Position) =
    putUInt out p.Line
    putUInt out p.Column

/// `n` as a non-negative number: 0, -1, 1, -2, ... become 0, 1, 2, 3, ...
let private zigzag (n: int) : int = (n <<< 1) ^^^ (n >>> 31)

let private unzigzag (n: int) : int = int (uint32 n >>> 1) ^^^ -(n &&& 1)

/// `p`, relative to the position written before it (see "The format").
let private putAt (w: Writer) (out: Stream) (p: Lexer.Position) =
    if p.Line = w.Line then
        putUInt out (zigzag (p.Column - w.Column) <<< 1)
    else
        putUInt out ((zigzag (p.Line - w.Line) <<< 1) ||| 1)
        putUInt out p.Column

    w.Line <- p.Line
    w.Column <- p.Column

let rec private putForm (w: Writer) (out: Stream) (form: SExpr) =
    match form with
    | SList(items, r) ->
        out.WriteByte 0uy
        putAt w out r.Start
        putList out (putForm w) items
        putAt w out r.End
    | SAtom t ->
        out.WriteByte(tokenTag t.Token)

        match t.Token with
        | Lexer.Symbol s ->
            let i = indexOf w (Name.text s)

            if w.Symbols.Add i then
                w.SymbolOrder.Add i

            putUInt out i
        | Lexer.StringLit s
        | Lexer.NumberLit s -> putStr w out s
        | Lexer.ResolvedSymbol s
        | Lexer.Keyword s
        | Lexer.TypeVar s
        | Lexer.QuotedSymbol s -> putStr w out (Name.text s)
        | Lexer.CharLit c -> putUInt out c
        | Lexer.BoolLit b -> putFlag out b
        | _ -> ()

        putAt w out t.Range.Start
        putAt w out t.Range.End

/// `text` as a code field, read as a body when `asBody`.
let private putCodeAs (asBody: bool) (w: Writer) (out: Stream) (text: string) =
    let forms = w.Read asBody text
    let lines = 1 + (text |> Seq.filter (fun c -> c = '\n') |> Seq.length)

    let start, finish =
        match forms with
        | [] -> { Line = 1; Column = 0 }, { Line = 1; Column = 0 }
        | first :: _ -> (getRange first).Start, (getRange (List.last forms)).End

    putUInt out lines
    putPosition out start
    putPosition out finish

    use blob = new MemoryStream()
    w.Line <- 1
    w.Column <- 0
    putList blob (putForm w) forms
    putUInt out (int blob.Length)
    blob.WriteTo out

let private putCode = putCodeAs true

let private putPair (w: Writer) (out: Stream) (a: string, b: string) =
    putStr w out a
    putStr w out b

let private putDef (w: Writer) (out: Stream) (d: ExportedDef<string>) =
    putStr w out d.Name
    putCode w out d.Signature

    match d.Origin with
    | Some origin ->
        putFlag out true
        putPair w out origin
    | None -> putFlag out false

    putFlag out d.IsMethod
    putFlag out d.IsMutable
    putFlag out d.IsImplicit
    putStr w out d.Deprecated

let private putTemplate (w: Writer) (out: Stream) (t: InlineTemplateEntry<string>) =
    putStr w out t.TraitName
    putStr w out t.MethodName
    putStr w out t.ImplKey
    putStr w out t.OriginModule
    putList out (putStr w) t.Params
    putCode w out t.Body
    putList out (putPair w) t.Qualification

let private putConstrainedBody (w: Writer) (out: Stream) (b: ConstrainedBodyEntry<string>) =
    putStr w out b.Name
    putStr w out b.OriginModule
    putList out (putStr w) b.Params

    putList
        out
        (fun out (name, text) ->
            putStr w out name
            putCode w out text)
        b.Keywords

    putCode w out b.Body
    putList out (putPair w) b.Qualification
    putFlag out b.Inline

let private putReExportedType (w: Writer) (out: Stream) (t: ReExportedType<string>) =
    putStr w out t.Name
    putStr w out t.Key
    putStr w out t.OriginModule
    putCodeAs false w out t.Decl

let private putMacro (w: Writer) (out: Stream) (m: MacroEntry) =
    putStr w out m.Name
    putStr w out m.ModuleName
    putStr w out m.Transformer

/// The metadata section for `m`.
///
/// - `read asBody text` returns the reader's forms of `text`, lexed with
///   `Lexer.joinQualified` when `asBody`. A type declaration is lexed without
///   it, as it always was; everything else is lexed with it.
/// - Lexing reserves the names it reads (`Gensym.reserve`) in the compilation
///   that writes. Call this after code generation, so that it changes no name.
let serialize (read: bool -> string -> SExpr list) (m: Published) : byte[] =
    let w =
        { Indices = Dictionary()
          Table = ResizeArray()
          Symbols = HashSet()
          SymbolOrder = ResizeArray()
          Line = 1
          Column = 0
          Read = read }

    use body = new MemoryStream()
    let strs = putList body (putStr w)

    strs m.Deps
    putList body (putCode w) m.TypeDecls
    putList body (putReExportedType w) m.ReExportedTypes
    putList body (putReExportedType w) m.CarriedTypes
    putList body (putCode w) m.ExternDecls
    putList body (putCode w) m.TraitDecls
    putList body (putPair w) m.TraitOrigins
    putList body (putCode w) m.ImplDecls
    putList body (putDef w) m.Defs
    putList body (putTemplate w) m.InlineTemplates
    putList body (putMacro w) m.Macros
    putList body (putMacro w) m.PatternMacros
    putList body (putMacro w) m.HashMacros
    putList body (putMacro w) m.ClauseMacros
    putList body (putMacro w) m.AccMacros
    strs m.MacroTraitMethods
    strs m.BlockingDefs
    strs m.WaitingDefs
    strs m.RunTimeTypeParams
    strs m.ElsewhereParams
    strs m.DoubleDefs
    putList body (putConstrainedBody w) m.ConstrainedBodies
    strs m.Frameworks
    putList body (putCode w) m.UnitDecls
    strs m.DefectTypes
    strs m.RaisingDefs

    use out = new MemoryStream()
    putUInt out m.Version
    putUInt out w.Table.Count
    let utf8 = UTF8Encoding(false)

    for s in w.Table do
        let bytes = utf8.GetBytes s
        putUInt out bytes.Length
        out.Write(bytes, 0, bytes.Length)

    putUInt out w.SymbolOrder.Count

    for i in w.SymbolOrder do
        putUInt out i

    body.WriteTo out
    out.ToArray()

let private malformed () =
    failwith "Malformed module metadata. Rebuild the module with this compiler version."

/// A position in the section, which every `get` moves past what it reads.
type private Cursor =
    { Bytes: byte[]
      mutable Pos: int
      Limit: int
      Strings: string[]
      /// The position read last in the current code field (`getAt`).
      mutable Line: int
      mutable Column: int }

let private getUInt (c: Cursor) : int =
    let mutable result = 0u
    let mutable shift = 0
    let mutable more = true

    while more do
        if c.Pos >= c.Limit || shift > 28 then
            malformed ()

        let b = c.Bytes[c.Pos]
        c.Pos <- c.Pos + 1
        result <- result ||| (uint32 (b &&& 0x7Fuy) <<< shift)
        shift <- shift + 7
        more <- b &&& 0x80uy <> 0uy

    if result > uint32 System.Int32.MaxValue then
        malformed ()

    int result

let private getByte (c: Cursor) : byte =
    if c.Pos >= c.Limit then
        malformed ()

    c.Pos <- c.Pos + 1
    c.Bytes[c.Pos - 1]

let private getStr (c: Cursor) : string =
    let i = getUInt c

    if i >= c.Strings.Length then
        malformed ()

    c.Strings[i]

let private getFlag (c: Cursor) : bool = getByte c <> 0uy

let private getList (get: Cursor -> 'a) (c: Cursor) : 'a list =
    let n = getUInt c
    List.init n (fun _ -> get c)

let private getPair (c: Cursor) : string * string =
    let a = getStr c
    let b = getStr c
    a, b

let private getPosition (c: Cursor) : Lexer.Position =
    let line = getUInt c
    let column = getUInt c
    { Line = line; Column = column }

/// The position at the cursor, written by `putAt`, every line moved down by
/// `shift`.
let private getAt (shift: int) (c: Cursor) : Lexer.Position =
    let v = getUInt c

    if v &&& 1 = 0 then
        c.Column <- c.Column + unzigzag (v >>> 1)
    else
        c.Line <- c.Line + unzigzag (v >>> 1)
        c.Column <- getUInt c

    { Line = c.Line + shift; Column = c.Column }

/// The forms at the cursor, in `file`, every line moved down by `shift`.
let rec private getForm (file: string) (shift: int) (c: Cursor) : SExpr =
    let range (start: Lexer.Position) (finish: Lexer.Position) : Lexer.Range =
        { Start = start
          End = finish
          File = file
          Module = "" }

    match getByte c with
    | 0uy ->
        let start = getAt shift c
        let items = getList (getForm file shift) c
        SList(items, range start (getAt shift c))
    | tag ->
        let token =
            match tag with
            | 1uy -> Lexer.Hash
            | 2uy -> Lexer.Quote
            | 3uy -> Lexer.LParen
            | 4uy -> Lexer.RParen
            | 5uy -> Lexer.LBracket
            | 6uy -> Lexer.RBracket
            | 7uy -> Lexer.LBrace
            | 8uy -> Lexer.RBrace
            | 9uy -> Lexer.Comma
            | 10uy -> Lexer.CommaAt
            | 11uy -> Lexer.SynQuote
            | 12uy -> Lexer.Colon
            | 13uy -> Lexer.Dot
            | 14uy -> Lexer.Spread
            | 15uy -> Lexer.StringLit(getStr c)
            | 16uy -> Lexer.CharLit(getUInt c)
            | 17uy -> Lexer.BoolLit(getFlag c)
            | 18uy -> Lexer.ResolvedSymbol(Name.ofString(getStr c))
            | 19uy -> Lexer.NumberLit(getStr c)
            | 20uy -> Lexer.Keyword(Name.ofString(getStr c))
            | 21uy -> Lexer.Symbol(Name.ofString(getStr c))
            | 22uy -> Lexer.TypeVar(Name.ofString(getStr c))
            | 23uy -> Lexer.QuotedSymbol(Name.ofString(getStr c))
            | _ -> malformed ()

        let start = getAt shift c
        SAtom { Token = token; Range = range start (getAt shift c) }

/// The code field at the cursor. Its forms stay undecoded until asked for.
let private getCode (file: string) (c: Cursor) : Code =
    let lines = getUInt c
    let start = getPosition c
    let finish = getPosition c
    let length = getUInt c
    let at = c.Pos

    if length > c.Limit - at then
        malformed ()

    c.Pos <- at + length
    let bytes, strings = c.Bytes, c.Strings

    { Lines = lines
      Start = start
      End = finish
      Forms =
        fun shift ->
            let forms =
                { Bytes = bytes
                  Pos = at
                  Limit = at + length
                  Strings = strings
                  Line = 1
                  Column = 0 }

            getList (getForm file shift) forms }

let private getDef (file: string) (c: Cursor) : ExportedDef<Code> =
    let name = getStr c
    let signature = getCode file c
    let origin = if getFlag c then Some(getPair c) else None
    let isMethod = getFlag c
    let isMutable = getFlag c
    let isImplicit = getFlag c
    let deprecated = getStr c

    { Name = name
      Signature = signature
      Origin = origin
      IsMethod = isMethod
      IsMutable = isMutable
      IsImplicit = isImplicit
      Deprecated = deprecated }

let private getTemplate (file: string) (c: Cursor) : InlineTemplateEntry<Code> =
    let traitName = getStr c
    let methodName = getStr c
    let implKey = getStr c
    let originModule = getStr c
    let params' = getList getStr c
    let body = getCode file c
    let qualification = getList getPair c

    { TraitName = traitName
      MethodName = methodName
      ImplKey = implKey
      OriginModule = originModule
      Params = params'
      Body = body
      Qualification = qualification }

let private getConstrainedBody (file: string) (c: Cursor) : ConstrainedBodyEntry<Code> =
    let name = getStr c
    let originModule = getStr c
    let params' = getList getStr c

    let keywords =
        getList
            (fun c ->
                let keyword = getStr c
                keyword, getCode file c)
            c

    let body = getCode file c
    let qualification = getList getPair c
    let isInline = getFlag c

    { Name = name
      OriginModule = originModule
      Params = params'
      Keywords = keywords
      Body = body
      Qualification = qualification
      Inline = isInline }

let private getReExportedType (file: string) (c: Cursor) : ReExportedType<Code> =
    let name = getStr c
    let key = getStr c
    let originModule = getStr c
    let decl = getCode file c

    { Name = name
      Key = key
      OriginModule = originModule
      Decl = decl }

let private getMacro (c: Cursor) : MacroEntry =
    let name = getStr c
    let moduleName = getStr c
    let transformer = getStr c

    { Name = name
      ModuleName = moduleName
      Transformer = transformer }

/// Reads the metadata section `section` of the assembly at `assemblyPath`.
///
/// - Reserves every symbol of the module's code (`Gensym.reserve`), as lexing
///   the code did when text crossed. Call it once per import, in the
///   compilation that imports.
/// - Code is decoded when its `Forms` is called. The ranges name
///   `assemblyPath` as their file.
/// - Raises for a section of another version or a malformed one, naming
///   `assemblyPath`: the fix is to rebuild that module, and the compilation
///   that fails is somebody else's.
let deserialize (assemblyPath: string) (section: System.ArraySegment<byte>) : Metadata<Code> =
    let c =
        { Bytes = section.Array
          Pos = section.Offset
          Limit = section.Offset + section.Count
          Strings = [||]
          Line = 1
          Column = 0 }

    let version =
        try
            getUInt c
        with _ ->
            failwithf $"'%s{assemblyPath}' has unreadable Bjolang metadata. Rebuild it with this compiler version."

    if version <> currentVersion then
        failwithf
            $"'%s{assemblyPath}' was built by a different version of the Bjolang compiler (metadata version %d{version}, this compiler reads %d{currentVersion}). Rebuild it with this compiler version."

    let strings =
        Array.init (getUInt c) (fun _ ->
            let length = getUInt c

            if length > c.Limit - c.Pos then
                malformed ()

            let s = Encoding.UTF8.GetString(c.Bytes, c.Pos, length)
            c.Pos <- c.Pos + length
            s)

    let c = { c with Strings = strings }

    for _ in 1 .. getUInt c do
        Gensym.reserve (Name.ofString(getStr c))

    let file = assemblyPath
    let deps = getList getStr c
    let typeDecls = getList (getCode file) c
    let reExportedTypes = getList (getReExportedType file) c
    let carriedTypes = getList (getReExportedType file) c
    let externDecls = getList (getCode file) c
    let traitDecls = getList (getCode file) c
    let traitOrigins = getList getPair c
    let implDecls = getList (getCode file) c
    let defs = getList (getDef file) c
    let templates = getList (getTemplate file) c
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
    let constrainedBodies = getList (getConstrainedBody file) c
    let frameworks = getList getStr c
    let unitDecls = getList (getCode file) c
    let defectTypes = getList getStr c
    let raisingDefs = getList getStr c

    if c.Pos <> c.Limit then
        malformed ()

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
