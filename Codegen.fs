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

module Bjolang.Codegen

open System
open System.Text
open Bjolang.TypedAST
open Bjolang.Ast

type UnionCaseInfo = {
    ParentTypeName: Name
    IsDataCase: bool
}

/// The loop a `TRecur` may jump to.
type LoopScope = {
    Members: TLoopMember list
    /// Set when the group was merged into a single switch-dispatched local
    /// function because its members tail-call each other.
    Merged: bool
    /// The state discriminant of a merged group.
    StateVar: string
    /// `switch` statements entered since the group's own dispatch switch. A
    /// `goto case` binds to the *nearest* enclosing switch, so a jump from
    /// inside a nested one has to go through the discriminant instead.
    NestedSwitches: int
    /// When true, this is a flattened inlined loop. Non-recur terminals leave
    /// the `while` loop instead of returning.
    IsInlineLoop: bool
    /// A label emitted just after an inlined loop, for exits that `break`
    /// cannot express because a `switch` stands in the way.
    ExitLabel: string
    /// Set when something actually jumped to `ExitLabel`. A label C# can see no
    /// jump to is a warning, so it is only emitted once it has been used —
    /// which is known only after the body has been generated.
    ExitLabelUsed: bool ref
    /// A label just before the loop's `while`, which a jump from a loop nested
    /// inline in its members goes to. Empty when no such jump exists, which
    /// `LoopLowering.jumpedToFromNested` knows before the body is generated.
    TopLabel: string
    /// The loop this one is emitted inline in, for a jump of a greater depth.
    /// `None` for a loop that starts a method of its own.
    Outer: LoopScope option
}

/// A `with-return` block an escape may leave.
///
/// Two shapes, and which one this is decides what `(ret e)` emits. When the
/// block *is* the method's value — the common case, and the whole of the worked
/// example — an escape is a plain C# `return` and there is no slot, no label,
/// no definite-assignment question and nothing for a relocated scratch buffer
/// to strand. Otherwise the value goes to a slot and control jumps to a label
/// past the body.
type ReturnScope =
    /// The block *is* the method's value, so an escape is a plain `return`.
    /// No slot, no label, no definite-assignment question, and nothing for a
    /// relocated scratch buffer to strand.
    | ReturnsFromMethod
    /// The value goes to the slot — absent when the block is void, which has
    /// nothing to carry out — and control jumps to the label.
    ///
    /// The `bool ref` is set when something actually jumped. A label C# can see
    /// no jump to is a warning, and whether one exists is known only once the
    /// body has been generated: exactly how `ExitLabelUsed` works for an
    /// inlined loop's exit, and modelled on it.
    | ExitsToLabel of slot: string option * label: string * used: bool ref

/// A non-recursive local function whose calls all stand in tail position of
/// its scope, emitted inline rather than as a C# local function.
type JoinPoint =
    /// Called from one tail site: emitted directly at that site with its
    /// parameters bound to the call arguments.
    | InlineOnce of params_: (Name * HMType) list * body: TypedExpr
    /// Called from several tail sites (or carrying an outer `TRecur`):
    /// `paramSlots` carries `Some` for parameters that vary across sites and
    /// `None` for invariant or unused parameters. When `breakLoopName` names
    /// the directly enclosing flat loop, exits at `NestedSwitches = 0` emit
    /// `break;` instead of `goto`.
    | JumpToLabel of
        paramSlots: (Name * HMType) option list *
        label: string *
        breakLoopName: Name option *
        gotoUsed: bool ref *
        breakUsed: bool ref

/// Stores the `#line` directive to be emitted before the next line of C# code.
///
/// Directives are buffered here rather than written immediately. This prevents 
/// emitting redundant directives when multiple syntax nodes ask for one before
/// any actual code is generated. It also allows us to determine the correct 
/// indentation offset when the line is finally emitted.
///
/// This state is mutable and shared by reference so it persists across 
/// nested `CodegenContext` records (e.g. during `withIndent`).
///
/// `Mapped` is set while a directive is in force. C# numbers every line after a
/// directive as the source lines following its start, so a brace or scaffolding
/// line with no directive of its own would claim a made-up source line — often
/// one inside the next function, where a breakpoint then binds. `indent` ends
/// such a mapping with `#line hidden`, so a directive maps one line only.
type LineState = { mutable Pending: Lexer.Range option; mutable Mapped: bool }

/// The constant literals lifted out of method bodies into static fields.
///
/// A keyword is emitted as `Keyword.Intern("k"u8)`, which is a hash of the bytes
/// and a `ConcurrentDictionary` probe, for a value that was fully known when the file
/// was compiled. Written in a loop it pays that per iteration. Interning is
/// idempotent and the table is process-wide, so one call per literal per
/// assembly answers every use with the same reference — which is all `eq?` and
/// pattern matching ever ask of it.
///
/// Shared by reference across every `CodegenContext` copy, exactly as
/// `LineState` is. `{ ctx with IndentLevel = ... }` makes a new record many
/// times per expression, and a table that copied with it would collect a
/// literal into one copy and emit the class from another.
type LiteralTable = {
    /// Initializer text -> the field holding it. Keyed by the *text* rather
    /// than by the literal's name, because that is exactly what has to agree
    /// for two uses to be able to share a field: `:a` and `a` have the same
    /// name and are not the same value.
    Fields: System.Collections.Generic.Dictionary<string, string>
    /// The field names already handed out. `sanitizeIdent` is deliberately not
    /// injective — `a-b` and `asubb` both come out as `asubb` — so a name can
    /// already be taken by a *different* literal and need a counter.
    Taken: System.Collections.Generic.HashSet<string>
    /// The declarations in the order they were first asked for, so that the
    /// same input emits the same text. The codegen tests diff emitted output.
    Decls: ResizeArray<string>
}

/// The class hoisted literals are emitted into.
///
/// One per assembly, sitting in the compilation's own namespace, rather than a
/// set of fields on each emitted class. Three reasons, in order of weight:
///
///   - A static field of a *generic* class exists once per closed
///     instantiation, so hoisting into the enclosing class would intern the
///     same name once per instantiation of every generic impl class. Correct,
///     since interning is idempotent, but it buys nothing after the first and
///     costs metadata for every one.
///   - A class with an explicit static constructor is not `beforefieldinit`,
///     and every static access to it then carries an initialization check.
///     Module classes with a `def` already have such a constructor; classes
///     without one must not grow one, and a holder with nothing but field
///     initializers cannot.
///   - One table, so deduplication is one lookup. A `defbjouble`'s two bodies
///     land in the same class and an `impl` method in another, and both share
///     a field without anyone tracking which class is being written.
///
/// The name is resolved without qualification at the use site: C# looks in the
/// enclosing namespace's own members before it consults that namespace's
/// `using` directives, and this class is declared there. The `internal` is what
/// keeps a dependency's copy out of the way — it is never visible across an
/// assembly boundary, so the `using` for a dependency's namespace cannot make
/// the name ambiguous.
let literalHolderClass = "__Literals"

/// The element of a vector loop's lane, as vector operations. See
/// `vectorLoopOf`.
type VectorExpr =
    /// The elements of an array at a cursor.
    | VLoad of array: TypedExpr * cursor: Name
    /// The values of a `Contiguous` driver, by its index, at a cursor.
    | VLoadSpan of driver: int * cursor: Name
    /// A value that the loop does not change, in all lanes.
    | VSplat of TypedExpr
    /// `+`, `-`, `*` or `/` of two vectors.
    | VBinary of string * VectorExpr * VectorExpr
    /// `Vector256.ConvertToDouble` or `Vector256.ConvertToSingle`.
    | VConvert of string * VectorExpr
    /// The values of a cursor, which are ints: the cursor in lane 0, the
    /// cursor plus 1 in lane 1, and so on.
    | VIndex of cursor: Name

/// A set of lanes: those of an Option value that are Some, or those for
/// which a test is true.
type VectorMask =
    | MAll
    | MNone
    /// The valid bits of a `Contiguous` driver, by its index.
    | MValid of int
    | MAnd of VectorMask * VectorMask
    | MOr of VectorMask * VectorMask
    | MNot of VectorMask
    /// `<`, `>`, `<=` or `>=` of two vectors.
    | MCompare of string * VectorExpr * VectorExpr

/// An accumulator that a vector loop adds lanes to.
type VectorReduction =
    /// `(counting x)`: the number of lanes.
    | RCount
    /// `(summing x)` of integers: the sum of the lanes, of the type.
    | RSum of VectorExpr * HMType

/// Where a cursor of a vector loop stops.
type VectorLimit =
    /// An int that the loop does not change: a range's end.
    | LimitInt of TypedExpr
    /// The length of an array.
    | LimitArray of TypedExpr
    /// The length of the values of a `Contiguous` driver, by its index.
    | LimitDriver of int

/// A driver whose type implements `Contiguous`.
type VectorDriver =
    { Seq: TypedExpr
      Cursor: Name
      /// The `Contiguous` dictionary of the driver's type.
      Dictionary: TypedExpr
      Value: HMType }

/// Where a vector loop puts its lanes.
type VectorSink =
    /// `(array-set! out i x)`, with `i` a cursor.
    | SinkArray of out: TypedExpr * cursor: Name
    /// The step of a `BlockCollector`: the collector, the accumulator slot,
    /// and the collector's `BlockCollector` dictionary.
    | SinkBlock of collector: TypedExpr * acc: Name * dictionary: TypedExpr

/// The values that a vector loop puts in an array or a collector.
type VectorStore =
    { Kind: VectorSink
      Value: VectorExpr
      /// The lanes whose values are Some. The others are None.
      Present: VectorMask
      /// The lanes that a `:when` keeps. The others are left out, and the
      /// lanes that are kept are put next to each other.
      Keep: VectorMask
      /// The type of a value.
      Type: HMType }

/// A loop that `Codegen` writes a vector part for. See `vectorLoopOf`.
type VectorLoop =
    { Cursors: (Name * VectorLimit) list
      Drivers: VectorDriver list
      /// The arrays read or written, each with the cursor it is indexed by.
      Arrays: (TypedExpr * Name) list
      /// Where the values go.
      Sink: VectorStore option
      /// The accumulator slots that lanes are added to, each with the lanes
      /// that it takes.
      Reductions: (Name * VectorReduction * VectorMask) list
      /// Arrays that must not be the array written: each read array, the
      /// written array, and the two cursors when the read array may be the
      /// written one if the cursors are equal when the loop starts.
      AliasChecks: (TypedExpr * TypedExpr * (Name * Name) option) list
      /// The type of a lane, which decides the number of lanes.
      Lane: HMType }

type CodegenContext = {
    Builder: StringBuilder
    /// The directive owed to the next line written to `Builder`.
    Line: LineState
    /// The literals hoisted so far, shared by reference across copies.
    Literals: LiteralTable
    IndentLevel: int
    UnionCases: Map<Name, UnionCaseInfo>
    /// Visible name -> the module class holding it and the member it is
    /// spelled as there. The two names differ for an alias and for an import
    /// brought in under a modifier; an empty module means a name with no class
    /// of its own, emitted bare.
    GlobalBindings: Map<Name, string * Name>
    /// The names that stand for a module function, here or imported.
    ///
    /// A reference to one as a value writes its type arguments out, and that is
    /// only correct where the emitted method takes them in the order of the
    /// binding's scheme variables. A `TDefun` does, because it is emitted from
    /// that same list; a builtin's C# is hand-written and a local function's
    /// type parameters are collected from its type instead, so neither belongs
    /// here.
    ModuleFunctions: Set<Name>
    /// The module functions compiled here, by module and name. Each has:
    /// - the parameter count of its general entry;
    /// - that of its keyword-free entry, if it has one (`needsKeywordFreeEntry`);
    /// - the C# names of its keyword parameters that are an `Option`.
    /// Read by the binding check.
    LocalFunctions: Map<string * Name, int * int option * Set<string>>
    /// The C# local functions in scope, each with its own type parameters and
    /// its declared type. A loop member has none and its type is not read.
    /// Read by the binding check.
    LocalMethods: Map<Name, Name list * HMType>
    /// The names that are C# methods: the builtins, the module functions
    /// compiled here, and the imports whose metadata says so. Any other may be
    /// a `def` holding a function, and a reference to that has to read the
    /// field once, not on every call.
    Methods: Set<Name>
    /// Where `generateExpr` may hoist statement-shaped operands to. `None` in
    /// the three contexts C# gives no statement position: optional-parameter
    /// defaults, `case ... when` guards, and switch-expression arms.
    Prelude: ResizeArray<string> option
    /// The innermost loop in scope.
    Loop: LoopScope option
    /// The `with-return` blocks in scope, by the label inference gave them.
    ///
    /// By label rather than by source name: two nested blocks may be written
    /// with the same name, and after a macro's renaming they may be written
    /// with names that differ but mean the same escape. The label is the
    /// identity, and inference is what decided it.
    Returns: Map<Name, ReturnScope>
    /// Tail-only non-recursive local functions in scope, emitted inline or as
    /// post-scope labels instead of C# local functions.
    Joins: Map<Name, JoinPoint>
    /// True inside a `try` body (`TTryFinally` or `TTryCatch`), used to avoid
    /// writing a loop slot before subsequent bindings that might throw.
    InTry: bool
    /// Type parameters the enclosing method or class already introduced.
    TypeParams: Set<string>
    /// The module function whose body is being emitted, and its C# type
    /// parameters in declaration order. `None` outside one, and in a method
    /// hoisted out of one.
    ///
    /// - Read by a direct recursive call. Inside its own body a function is
    ///   bound monomorphically, so the call records no type arguments.
    /// - Monomorphic recursion makes them the method's own parameters, which
    ///   the call writes out where C# cannot infer them.
    SelfCall: (Name * string list) option
    /// True inside the iterator method a `seq` was emitted as. `yield` is a
    /// property of the *method* it appears in, not of the lexical form, so any
    /// construct that opens a new C# method — a lambda, a local function, a
    /// non-inlined loop member — clears this.
    InSeq: bool
    /// What the type checker ended the module with. Only the type tables are
    /// read from it: a record field or a union payload is written as an
    /// `FType`, so resolving one to the type C# names it by needs the same
    /// alias table inference resolved it against. Resolved against an empty
    /// registry a payload of alias type came out as a C# class named after the
    /// alias, which nothing declares.
    Registry: TraitRegistry
    /// The C# `where` clause a module function's CLR constraints amount to,
    /// by function name, for the functions that have any.
    ///
    /// Keyed by name, as `GlobalBindings` is, because that is the only handle a
    /// `TDefun` offers: which constraints a function carries lives on its
    /// `Scheme` in the environment, and a `CodegenContext` holds the registry
    /// but not the bindings. We format the type string directly here, because
    /// keeping type-spelling logic centralized makes it easier to maintain.
    ClrConstraints: Map<Name, string>
    /// Which parameters of a module function, this module's or an imported
    /// one's, are keyword and rest ones, by name. A call is written from it:
    /// the flat arrow alone cannot tell a rest array from a last parameter
    /// that is an array.
    FunMetas: NameMap<FunMeta>
    /// Does the enclosing C# method return `void`?
    ///
    /// Only a function whose *inferred* return type came from a statement-shaped
    /// form does — `(defun (f) (set! x 1))` with no signature. One that says
    /// `(-> ... void)` returns `Unit`, and a body ending in a void expression
    /// then has to produce a value the expression does not have. Which of the
    /// two it is cannot be read off the body, so it is carried down: like
    /// `InSeq`, it is a property of the method, and every construct opening a
    /// new one sets it afresh.
    ReturnsVoid: bool
    /// Set by `emitTerminal` for the one `generateExpr` call that emits a
    /// void expression as a statement of its own. `generateExpr` clears it
    /// before it emits the operands.
    ///
    /// - Without it, a void expression is in a value position, and
    ///   `generateExpr` hoists it: the statement goes first, and the value is
    ///   the unit.
    OwnStatement: bool
    /// The loops that get a vector part, by the name of their loop member.
    /// Found before the code is written: see `findVectorLoops`.
    VectorLoops: System.Collections.Generic.Dictionary<Name, VectorLoop>
    /// Maps a loop member body (by reference) to hoisted `(localName, stringExpr)` pairs.
    /// Populated by `hoistStringBounds`.
    StringBounds: System.Collections.Generic.Dictionary<TypedExpr, (string * TypedExpr) list>
    /// The names that a `set!` assigns or a `let-mutable` or `def/mutable`
    /// binds anywhere in the module. Names are unique here.
    Assigned: Set<Name>
}

let inline append (ctx: CodegenContext) (s: string) =
    ctx.Builder.Append(s) |> ignore

let inline appendLine (ctx: CodegenContext) (s: string) =
    ctx.Builder.AppendLine(s) |> ignore

/// Checks if the file in the given range is an actual source file on disk.
///
/// This prevents generating `#line` directives for virtual files (like `<repl>`) 
/// or dependency assemblies (`.dll`), which would confuse debuggers by mapping 
/// source lines to binary files. We check the file extension rather than disk 
/// existence to tolerate files moving after a build.
let private isBjoSource (file: string) =
    not (String.IsNullOrEmpty file)
    && (file.EndsWith(".bjo", StringComparison.OrdinalIgnoreCase)
        || file.EndsWith(".protobjo", StringComparison.OrdinalIgnoreCase))

/// Checks if a source range is valid for a `#line` span directive.
///
/// Synthesized ranges (created by the compiler rather than the lexer) might 
/// contain invalid line/column data. This validation prevents us from 
/// generating malformed directives that would cause C# compilation errors.
let private hasUsableSpan (r: Lexer.Range) =
    r.Start.Line >= 1
    && r.End.Line >= r.Start.Line
    && (r.End.Line > r.Start.Line || r.End.Column >= r.Start.Column)

/// Flushes any pending `#line` directive before emitting the next line of code.
///
/// We pass `indentWidth` so that the directive's column mapping correctly accounts 
/// for the generated line's indentation.
/// Note: Our `Range` columns are 0-based, but C# directives require 1-based columns.
/// Although we emit a full span, only the starting position actually matters for 
/// breakpoints and stack traces in the resulting PDB.
let private flushLine (ctx: CodegenContext) (indentWidth: int) =
    match ctx.Line.Pending with
    | None ->
        if ctx.Line.Mapped then
            ctx.Line.Mapped <- false
            ctx.Builder.AppendLine("#line hidden") |> ignore
    | Some r ->
        ctx.Line.Pending <- None
        ctx.Line.Mapped <- isBjoSource r.File

        if not (isBjoSource r.File) then
            // Not skipped: skipping would leave the *previous* directive in
            // force, which numbers this line as a continuation of source it has
            // nothing to do with. Saying there is no source is the true answer,
            // and it also keeps a debugger from stepping into a prelude body
            // the user never wrote.
            ctx.Builder.AppendLine("#line hidden") |> ignore
        else
            let path = r.File.Replace("\\", "\\\\").Replace("\"", "\\\"")

            if hasUsableSpan r then
                ctx.Builder.AppendLine(
                    $"#line ({r.Start.Line}, {r.Start.Column + 1}) - ({r.End.Line}, {r.End.Column + 1}) {indentWidth} \"{path}\""
                )
                |> ignore
            else
                ctx.Builder.AppendLine($"#line {r.Start.Line} \"{path}\"") |> ignore

// Not `inline`: it flushes a pending directive, which is real work and reaches
// module-private helpers.
let indent (ctx: CodegenContext) =
    flushLine ctx (ctx.IndentLevel * 4)
    ctx.Builder.Append(String(' ', ctx.IndentLevel * 4)) |> ignore

let withIndent (ctx: CodegenContext) (f: CodegenContext -> unit) =
    f { ctx with IndentLevel = ctx.IndentLevel + 1 }

/// Requests a `#line` directive to map the next generated statement to its source.
///
/// We request this per statement to ensure fine-grained debugger mapping. 
/// The request is buffered in `LineState` rather than written immediately.
let lineDirective (ctx: CodegenContext) (r: Lexer.Range) =
    ctx.Line.Pending <- Some r

/// Ends the current `#line` mapping by emitting `#line hidden`.
///
/// This ensures that compiler-generated boilerplate (e.g., scaffolding, entry points) 
/// is not incorrectly mapped to the preceding user source code. It also clears 
/// any pending directive requests to prevent them from being applied incorrectly.
let hiddenDirective (ctx: CodegenContext) =
    ctx.Line.Pending <- None
    ctx.Line.Mapped <- false
    ctx.Builder.AppendLine("#line hidden") |> ignore

/// A user-facing code generation failure. A loud error at compile time beats
/// invalid generated C#, a silent wrong answer, or a stack overflow at run time.
let codegenError (where: Lexer.Range) (message: string) : 'a =
    failwithf $"Codegen Error at %s{Lexer.formatPos where}: %s{message}"

/// A fresh C# local name.
let private freshName (prefix: string) = Name.text (Gensym.fresh prefix)

/// A fresh binding name, for a node the generator builds itself.
let private freshBinding (prefix: string) = Gensym.fresh prefix

let mapPrimitiveType (name: string) =
    match name with
    | "System.Int32" -> "int"
    | "System.Byte" -> "byte"
    | "System.Int16" -> "short"
    | "System.UInt16" -> "ushort"
    | "System.UInt32" -> "uint"
    | "System.Int64" -> "long"
    | "System.UInt64" -> "ulong"
    | "System.Double" -> "double"
    | "System.Decimal" -> "decimal"
    | "System.String" -> "string"
    | "String" -> "BjoString.Utf8String"
    | "System.Boolean" -> "bool"
    | "System.Void" -> "void"
    // The unit *value*. `System.Void` above is the interop void, which is not a
    // type C# can hold — see `TypeConstants.unitType`.
    | "Unit" -> "Bjoml.Unit"
    | "System.Object" -> "object"
    | "Vec" -> "Bjolang.Runtime.Rrb.RrbList"
    // Builders and cursors. Both live inside the runtime's static class, which
    // `using static` also imports the nested types of — but a declaration
    // spells the type out, so they are qualified here.
    | "ListBuilder" -> "SchemeList.SchemeListBuilder"
    | "VecCursor" -> "BjolangRuntime.VecCursor"
    | "SeqEnumerator" -> "BjolangRuntime.SeqEnumerator"
    | "StringCursor" -> "BjoString.StringCursor"
    // Compiler-internal type created by `hoistStringBounds`.
    | "StringBounds" -> "BjoString.StringBounds"
    | "StringBuilder" -> "BjoString.Utf8StringBuilder"
    | "VecBuilder" -> "Bjolang.Runtime.Rrb.RrbBuilder"
    | "List" -> "SchemeList.SchemeList"
    // A `seq` is a C# iterator, so its type is the one C# iterators produce.
    | "Seq" -> "System.Collections.Generic.IEnumerable"
    | "Option" -> "BjolangRuntime.Option"
    | "Result" -> "BjolangRuntime.Result"
    | "Param" -> "BjolangRuntime.Param"
    | "DynEnv" -> "BjolangRuntime.DynEnv"
    // The concurrency surface. A promise is what `bjo` hands back and what a
    // fiber's core already is; an event is an interface, because a `choose` of
    // two events has to be one.
    | "Promise" -> "Bjoml.Promise"
    | "Event" -> "Bjoml.IEvent"
    | "Chan" -> "Bjoml.Channel"
    // The inbox, and the request/reply pair a call is. See
    // `DotNetInterop.genericTypeCorrespondence`, which this has to agree with.
    | "Inbox" -> "Bjoml.Inbox"
    | "Call" -> "Bjoml.Call"
    // `Task` and `(Task %a)`: the same name at two arities, as in C#.
    | "Task" -> "System.Threading.Tasks.Task"
    // A cancellation token *is* a promise of a reason, so it needs no type of
    // its own here — the whole newtype lives in the Bjolang type system, where
    // it keeps `promise-join` and `detach` off a value neither of them means
    // anything for. Spelled with its argument already applied because the
    // Bjolang type takes none: a token is a promise of exactly one thing.
    | "CancelToken" -> "Bjoml.Promise<BjolangRuntime.CancelReason>"
    // Why a scope was cancelled. A builtin union for the same reason `Syntax`
    // is one: the runtime constructs values of it — `spawn-evt`'s nack, the
    // deadline watcher — and is compiled below anything a `def/type` could be
    // written in.
    | "CancelReason" -> "BjolangRuntime.CancelReason"
    // A cancellation scope, which owns the fibers started inside it. Opaque:
    // the only Bjolang that names one is the expansion of `with-cancel` and its
    // two siblings.
    | "Scope" -> "BjolangRuntime.Scope"
    // The handle `own!` hands back. Opaque in the same way a scope is, and with
    // one operation on it rather than five.
    | "Owned" -> "BjolangRuntime.Owned"
    | "AsyncSeq" -> "System.Collections.Generic.IAsyncEnumerable"
    | "Keyword" | "Bjolang.Keyword" -> "BjolangRuntime.Keyword"
    | "Symbol" | "Bjolang.Symbol" -> "BjolangRuntime.Symbol"
    // A macro's input and output. Qualified for the same reason `BjoChar` is:
    // it lives in `Bjolang.Runtime`, not in the static class the generated file
    // has a `using static` for. Its cases are seeded into `UnionCases` in
    // `generateProgram`, so patterns and construction take the ordinary union
    // paths.
    | "Syntax" -> "Bjolang.Runtime.Syntax"
    // Fully qualified: `BjoChar` lives in the `Bjolang.Runtime` namespace,
    // while `Keyword` and `Symbol` are nested in the global `BjolangRuntime`
    // static class that the generated file has a `using static` for.
    | "Char" | "Bjolang.Char" -> "Bjolang.Runtime.BjoChar"
    | _ -> name

/// A .NET type named in a static call, a static member or a constructor, as
/// C# writes it. A nested type's name holds `+` and arity marks, see
/// `DotNetInterop.clrTypeName`, and C# writes `Outer.Inner`.
let private clrTypeSpelling (name: string) =
    if DotNetInterop.isNestedClrName name then DotNetInterop.showNestedClrName name else name

// Promoted to `Bjolang.Naming`, which the passes that run before code
// generation also need: an inlined body has to be able to name the module a
// free variable came from.
let sanitizeIdent = Naming.sanitizeIdent

/// `sanitizeIdent` of a name's text.
let sanitizeName (name: Name) = Naming.sanitizeIdent (Name.text name)

/// The C# parameter a keyword argument arrives in. Spelled by the declaration
/// and by every call site, so it has one definition.
let keywordParamName = Naming.keywordParamName

/// The C# parameter a rest argument arrives in, where the function also takes
/// keyword arguments and the array therefore has to be passed by name.
let restParamName = Naming.restParamName

/// Does this `::` name qualify a binding to the module class that defines it,
/// rather than name a method of a trait implementation? See `Naming`, which
/// owns the test because the passes that strip the qualifier need it too.
let private isModuleQualified (name: string) = Naming.isModuleQualified name

/// The C# class a module's declarations are emitted into.
///
/// A module is named after its source file, so the name can hold characters no
/// C# identifier may hold — or start with a digit, as `006_lib.bjo` does. Every
/// site that spells this class has to agree on the answer: the class definition,
/// the `using static` for it, a qualified reference to one of its bindings, and
/// the generated entry point.
let moduleClassName = Naming.moduleClassName

/// The module class names that more than one module linked into the file being
/// generated has — `core_Module` for `(bjosql core)` and `(bjosqlite core)` —
/// mapped to nothing: a reference to one of them has to name its namespace,
/// since `using` both makes the bare name ambiguous. Set per file.
let private ambiguousModuleClasses = Compilation.Per<Set<string>>((fun () -> Set.empty))

/// Reduces an associated-type projection whose implementor is concrete by now.
/// Inference can record a projection while its implementor is still open, as
/// in a local function whose parameter type only its call site says. The tree
/// then keeps the projection after the implementor is known. Set per file,
/// because only the file's registry knows the implementations.
let private reduceProjection = Compilation.Per<HMType -> HMType option>((fun () -> fun _ -> None))

/// The `(Newtype T)` types the file can see, by key: their parameters and
/// what each is at run time. Set per file, from the registry.
let private newtypes = Compilation.Per<Map<Name, Name list * HMType>>((fun () -> Map.empty))

/// Whether `name` is a newtype's key.
let private isNewtypeKey (name: Name) = Map.containsKey name newtypes.Value

/// What `t` is at run time: see `eraseNewtypesIn`. A newtype exists for the
/// checker only, so every C# spelling of a type goes through this.
let eraseNewtypes (t: HMType) : HMType = eraseNewtypesIn newtypes.Value t

/// Every keyword default emitted as a C# constant, as `owner #:name = value`.
/// The C# compiler copies these into callers, so they are part of what an
/// importer is compiled against without being in the metadata. Set per file.
let emittedConstantDefaults = Compilation.Per<string list>((fun () -> []))

/// The C# spelling of a module class given as `Namespace.Class` or `Class`.
let private moduleClassReference (qualified: string) =
    let bare =
        match qualified.LastIndexOf '.' with
        | -1 -> qualified
        | i -> qualified.Substring(i + 1)

    if qualified.Contains '.' && Set.contains bare ambiguousModuleClasses.Value then
        "global::" + qualified
    else
        sanitizeIdent bare

/// The C# spelling of a Bjolang type parameter.
let typeParamName = Naming.typeParamName

/// `typeParamName` of a type variable's name.
let typeParamNameOf (name: Name) = Naming.typeParamName (Name.text name)

/// The field name a hoisted literal is given.
///
/// `sanitizeIdent` first, so that the result is spelled the way the rest of the
/// generated code spells a name, and then filtered down to the characters a C#
/// identifier may hold: a keyword's name can contain anything the reader
/// accepts, and `sanitizeIdent` has a table for the operators but no reason to
/// have one for every character. The `kind` prefix is what keeps a name out of
/// the reserved set — `:base` sanitizes to `@base`, and `Kw_base` needs no
/// escape — and it is also what keeps a keyword and a symbol of the same name
/// from wanting the same field.
let private literalFieldBase (kind: string) (name: string) =
    let sb = StringBuilder()

    for c in sanitizeIdent name do
        if Char.IsLetterOrDigit c || c = '_' then sb.Append(c) |> ignore

    // A vec literal has no name to be called after, and comes through here with
    // an empty one: `Vec`, `Vec_2`, `Vec_3` by the counter below.
    if sb.Length = 0 then kind else $"%s{kind}_%s{sb.ToString()}"

/// The C# element type, and the size in bytes, of each `Ast.includeBytesNames`.
let private includeBytesElement (name: string) : string * int =
    match name with
    | "%include-bytes-byte" -> "byte", 1
    | "%include-bytes-int" -> "int", 4
    | "%include-bytes-long" -> "long", 8
    | _ -> failwithf $"Internal error: '%s{name}' is not an include-bytes builtin."

/// The data of an `(include-bytes ...)` as a property of the literal class,
/// and how a use site names it.
///
/// - The property is `static ReadOnlySpan<T> P => new T[] { ... };`. C#
///   compiles that to a view of the assembly's data, so a read allocates and
///   copies nothing, and nothing runs when the class is initialized.
/// - `data` is the base64 of the file; an element of more than one byte is
///   read little-endian. The same data shares one property.
let private hoistIncludeBytes (ctx: CodegenContext) (name: string) (data: string) : string =
    let elem, size = includeBytesElement name
    let table = ctx.Literals
    let key = $"%s{elem}:%s{data}"

    match table.Fields.TryGetValue key with
    | true, existing -> $"%s{literalHolderClass}.%s{existing}"
    | _ ->
        let wanted = literalFieldBase "Bytes" elem
        let mutable field = wanted
        let mutable n = 2

        while not (table.Taken.Add field) do
            field <- $"%s{wanted}_%d{n}"
            n <- n + 1

        table.Fields[key] <- field
        let bytes = Convert.FromBase64String data
        let count = bytes.Length / size
        let sb = StringBuilder()
        sb.Append($"public static System.ReadOnlySpan<%s{elem}> %s{field} => new %s{elem}[] {{") |> ignore

        for i in 0 .. count - 1 do
            if i % 32 = 0 then sb.Append("\n    ") |> ignore
            let at = i * size

            match size with
            | 1 -> sb.Append($"0x%02x{bytes[at]},") |> ignore
            | 4 -> sb.Append(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan(bytes, at, 4))).Append(',') |> ignore
            | _ -> sb.Append(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(ReadOnlySpan(bytes, at, 8))).Append("L,") |> ignore

        sb.Append("\n};") |> ignore
        table.Decls.Add(sb.ToString())
        $"%s{literalHolderClass}.%s{field}"

/// The builtin and the data of an `(include-bytes ...)` call, as `Pipeline`
/// writes it.
let private (|IncludeBytes|_|) (expr: TypedExpr) : (string * string) option =
    match expr.Node with
    | TApply({ Node = TIdent(name, _) }, [ { Node = TString data } ], []) when Ast.isIncludeBytesName name -> Some(Name.text name, data)
    | _ -> None

/// The literal types that are structs. A literal of one of these is held in a
/// `StrongBox`, because the JIT does not inline a method of another assembly
/// that reads a static field of a struct type. A string literal in a function
/// of the prelude made every caller in a program call it. A static field of a
/// class type does not stop the inlining, and the box costs one load more.
let private structLiteralTypes = set [ "BjoString.Utf8String" ]

/// Lifts a constant literal into a static field and answers how the use site
/// names it.
///
/// `init` is both the value emitted into the field and the deduplication key:
/// two uses share a field exactly when they would have emitted the same text,
/// which is the only condition under which sharing is sound.
let private hoistLiteral (ctx: CodegenContext) (kind: string) (name: string) (csType: string) (init: string) : string =
    let table = ctx.Literals

    let field =
        match table.Fields.TryGetValue init with
        | true, existing -> existing
        | _ ->
            let wanted = literalFieldBase kind name
            let mutable field = wanted
            let mutable n = 2

            // `Taken.Add` answers false when the name is already spoken for, by
            // a literal that sanitized to the same thing. The counter is only
            // reached in that case, so the common name stays readable.
            while not (table.Taken.Add field) do
                field <- $"%s{wanted}_%d{n}"
                n <- n + 1

            table.Fields[init] <- field

            if Set.contains csType structLiteralTypes then
                let box = $"System.Runtime.CompilerServices.StrongBox<%s{csType}>"
                table.Decls.Add $"public static readonly %s{box} %s{field} = new(%s{init});"
            else
                table.Decls.Add $"public static readonly %s{csType} %s{field} = %s{init};"

            field

    if Set.contains csType structLiteralTypes then
        $"%s{literalHolderClass}.%s{field}.Value"
    else
        $"%s{literalHolderClass}.%s{field}"

/// Does this type stand on its own, with no type parameter left in it?
///
/// Asked of a vec literal's type before hoisting it, because the holder class
/// is not generic and cannot hold a field of `T_a`. An unresolved metavariable
/// counts as *not* ground: it is a variable inference never settled, and what
/// it is spelled as is not this function's business.
let private isGroundType (t: HMType) =
    let rec leaf t =
        match t with
        | TVar _ -> [ () ]
        | TMeta { Value = Some inner } -> foldType leaf inner
        | TMeta _ -> [ () ]
        | _ -> []

    List.isEmpty (foldType leaf t)

/// Is this dictionary the same value wherever it is built?
///
/// A conditional implementation has no singleton, so `Lowering` builds its
/// dictionary with the factory, `X::Make`, where it is used. When every
/// dictionary the factory is given is a singleton or such a factory call in
/// turn, and every type argument is ground, the result is the same at every
/// evaluation: a dictionary holds only other dictionaries, and a type has one
/// implementation of a trait. Such a dictionary is built once, in a field.
/// One that reads a dictionary parameter, or the implementation's own `self`,
/// depends on the caller and is built where it is used, as before.
let rec private isClosedEvidence (e: TypedExpr) =
    match e.Node with
    | TIdent (name, tArgs) -> (Name.text name).EndsWith "::Instance" && List.forall isGroundType tArgs
    | TApply ({ Node = TIdent (name, tArgs) }, args, []) ->
        (Name.text name).EndsWith "::Make"
        && not tArgs.IsEmpty
        && List.forall isGroundType tArgs
        && List.forall isClosedEvidence args
    | _ -> false

/// Is this expression a literal whose value is fixed at compile time?
///
/// Deliberately short. It answers a question about *sharing*: may one instance
/// stand for every evaluation of this expression? For a scalar that is
/// trivially so, and for a vec it is so because a `Vec` cannot be written to —
/// `vec-set` answers a new one. It is emphatically **not** so for an array
/// literal, which `Docs/Syntax.org` promises is a fresh array per evaluation
/// and which `036_array.bjo` and `187_array_literals.bjo` test; `TArrayMake` is
/// absent from this list on purpose and must stay absent.
///
/// Nothing cleverer belongs here either. An element that mentions a
/// module-level `def` is constant in the sense that it never changes, but
/// hoisting it would move its evaluation ahead of the static constructor that
/// assigns it, and read a zeroed field.
let rec private isSharableLiteral (expr: TypedExpr) =
    match expr.Node with
    | TInt _
    | TString _
    | TBool _
    | TChar _
    | TKeyword _
    | TSymbol _ -> true
    | TVecMake items -> isGroundType expr.Type && items |> List.forall isSharableLiteral
    | _ -> false

/// The class holding a CLR-constraint trait's members, as generic methods.
///
/// Named after the trait and emitted into the module that declares it, exactly
/// as an impl class is, so an importing module reaches it the same way.
let clrHelperClassName (traitName: string) = Naming.sanitizeIdent traitName + "_Clr"

/// The canonical key a type parameter is tracked under, independent of whether
/// the source wrote it quoted.
let typeParamKey (name: Name) = Naming.typeParamKey (Name.text name)



/// The C# spelling of a type constructor's name.
///
/// The single answer to "what is this type called in the generated code", so
/// that one type cannot be spelled two ways in two emitters.
///
/// A module declaring its own `Result` needs nothing special here any more: its
/// declaration is keyed by the module that wrote it, so it arrives as
/// `main__Result` and the runtime type it shadows arrives as `Result`. They are
/// two names because they are two types.
let private conBaseName (key: Name) =
    let name = Name.text key

    // A trait object type emits the erased interface exposed by the box, e.g.
    // `ToStr_Dyn`. Because a dynamic type name contains spaces, it cannot be
    // sanitized directly as an identifier; it is reconstructed from the trait instead.
    if Naming.isDynType name then
        sanitizeIdent (Naming.dynInterfaceName (Naming.dynTraitOf name).Value)
    else

    let mapped = mapPrimitiveType name
    if mapped = name then sanitizeIdent name else mapped

/// C# spellings of a Bjolang tuple. Every site that emits a tuple type, value,
/// pattern or element access goes through these, so they agree on the shape:
/// - Arity 0 is the unit: the non-generic `ValueTuple`.
/// - Arity 1 is `ValueTuple<T>`, because C# tuple syntax needs two elements.
/// - Arity 2 and up use tuple syntax `(T1, …, Tn)`. Roslyn nests elements past
///   the 7th in `TRest`, which `ValueTuple<T1, …, Tn>` would not do.
module private CSharpTuple =
    /// Returns the C# type for a tuple with the given element types.
    let typeName (elements: string list) : string =
        match elements with
        | [] -> "ValueTuple"
        | [ single ] -> $"ValueTuple<%s{single}>"
        | _ -> "(" + String.concat ", " elements + ")"

    /// Returns the text before and after the comma-separated element values
    /// of a tuple construction. The element types are needed only for arity 1.
    let constructionDelimiters (elements: string list) : string * string =
        match elements with
        | [] -> "default(ValueTuple)", ""
        | [ single ] -> $"new ValueTuple<%s{single}>(", ")"
        | _ -> "(", ")"

    /// Returns the text before and after the comma-separated subpatterns of a
    /// tuple pattern.
    let patternDelimiters (elements: string list) : string * string =
        match elements with
        | [] -> "default(ValueTuple)", ""
        | [ single ] -> $"ValueTuple<%s{single}> {{ Item1: ", " }"
        | _ -> "(", ")"

    /// Returns the C# member that holds element `i` (0-based). Tuple syntax
    /// exposes `Item8` and up directly, through the `TRest` nesting.
    let itemName (i: int) : string = $"Item%d{i + 1}"

/// Namnet en typ *deklareras* under.
///
/// Returns the bare name of a type for use in its declaration.
/// We don't need the full namespace here because the C# code will already be inside the correct `namespace` block.
let private declaredTypeName (key: Name) =
    sanitizeIdent (Naming.emittedTypeName (Name.text key))

let rec typeToString (hm: HMType) : string =
    match hm with
    | TCon (name, _) when isNewtypeKey name -> typeToString (eraseNewtypes hm)
    // The implementor of an implementation for function types: the delegate.
    | TCon ((Name.Is ProcedureCtor), [ functionType ]) -> typeToString functionType
    | TCon ((Name.Is "Array"), [elemType]) ->
        $"{typeToString elemType}[]"
    // A nested .NET type: each level takes its own arguments, and the levels
    // are joined with `.` as C# writes them.
    | TCon (name, args) when DotNetInterop.isNestedClrName (Name.text name) ->
        DotNetInterop.nestedClrTypeSpelling (Name.text name) (args |> List.map elementTypeToString)
    | TCon (name, args) ->
        let baseName = conBaseName name
        if args.IsEmpty then baseName
        else
            let argsStr = args |> List.map elementTypeToString |> String.concat ", "
            $"%s{baseName}<%s{argsStr}>"
    | TNum (carrier, _) -> typeToString carrier
    | TVar name -> typeParamNameOf name
    // A function *value*. `Action` only for the interop void — a Bjolang
    // `(-> %a void)` is `(-> %a Unit)` and comes out as `Func<T_a, Bjoml.Unit>`.
    //
    // That uniformity is the reason `Unit` exists. A generic `(-> %a %b)`
    // instantiated at `%b = Unit` has to be spelled *something*, and nothing at
    // this point knows whether `%b` will turn out to be unit — so a delegate
    // type that depends on the answer cannot be emitted at all.
    //
    // The effect decides which delegate this is: an `EAsync` arrow's C#
    // counterpart returns `ValueTask<TRet>` rather than `TRet`, so it is
    // `Func<..., ValueTask<TRet>>`. An effect *variable* has no spelling at all
    // — C# cannot be generic over async-ness — which is the whole reason a
    // polymorphic body has to be emitted once per ground effect rather than
    // once behind a wider delegate type.
    | TFun (args, ret, eff) ->
        let argsStr = args |> List.map typeToString |> String.concat ", "
        // A bjoroutine value returns a `ValueTask`, so its delegate is
        // always a `Func` — `ValueTask<Bjoml.Unit>` is a real type even where
        // the payload is nothing, which is the second reason the unit had to
        // become a value before any of this could work.
        // Grounded, because by here a delegate's colour may be sitting in a
        // solved cell rather than written on the arrow, and an unsolved cell
        // defaults rather than being an error: nothing forced it either way,
        // which is precisely when the enclosing member's colour decides.
        let eff = groundEffect eff

        let retStr =
            match eff with
            | ESync -> typeToString ret
            | _ ->
                let payload = if typeToString ret = "void" then "Bjoml.Unit" else typeToString ret
                $"System.Threading.Tasks.ValueTask<%s{payload}>"

        if eff = ESync && typeToString ret = "void" then
            if args.IsEmpty then "Action" else $"Action<%s{argsStr}>"
        else
            if args.IsEmpty then $"Func<%s{retStr}>" else $"Func<%s{argsStr}, %s{retStr}>"
    // `ValueTuple<>` is not a type. The zero-element tuple is the unit type, and
    // C# spells it `ValueTuple` — the non-generic struct — so it needs its own
    // case rather than falling out of the general one. Reachable without ever
    // writing `(Tuple)`: `()` parses as an empty tuple, and so does a body with
    // no forms in it.
    | TTuple types -> CSharpTuple.typeName (types |> List.map elementTypeToString)
    | TMeta m ->
        match m.Value with
        | Some t -> typeToString t
        | None -> "object /* unresolved meta */"
    // Projected out of a type variable, an associated type is spelled as the
    // synthesized type parameter that stands for it.
    | TAssoc (_, assocName, TVar implVar) -> typeParamNameOf (assocTypeVar implVar assocName)
    | TAssoc (traitName, assocName, TMeta { Value = Some inner }) ->
        typeToString (TAssoc(traitName, assocName, inner))
    | TAssoc _ as projection ->
        match reduceProjection.Value projection with
        | Some(TAssoc _)
        | None -> "object /* unresolved assoc */"
        | Some reduced -> typeToString reduced

/// A type argument of a generic type, or an element of a tuple. C# has no
/// `void` there: the interop void is the unit, which is the value a void
/// expression has in a value position (see `generateExpr`).
and private elementTypeToString (t: HMType) : string =
    match typeToString t with
    | "void" -> "Bjoml.Unit"
    | s -> s

/// How C# writes a call of a user-defined operator, which it refuses to call
/// by name (CS0571): `BigInteger.op_Implicit(x)` is `((BigInteger)(x))`, and
/// `op_Addition(a, b)` is `(a + b)`. `None` for any other method.
///
/// A conversion is a cast to the method's return type, so C# chooses among
/// the overloads by the argument, as it would for the cast written by hand.
let private operatorCall (methodName: string) (mark: string) (returnType: HMType) (args: string list) : string option =
    let binary =
        match methodName with
        | "op_Addition" -> Some "+"
        | "op_Subtraction" -> Some "-"
        | "op_Multiply" -> Some "*"
        | "op_Division" -> Some "/"
        | "op_Modulus" -> Some "%"
        | "op_BitwiseAnd" -> Some "&"
        | "op_BitwiseOr" -> Some "|"
        | "op_ExclusiveOr" -> Some "^"
        | "op_LeftShift" -> Some "<<"
        | "op_RightShift" -> Some ">>"
        | "op_UnsignedRightShift" -> Some ">>>"
        | "op_Equality" -> Some "=="
        | "op_Inequality" -> Some "!="
        | "op_LessThan" -> Some "<"
        | "op_GreaterThan" -> Some ">"
        | "op_LessThanOrEqual" -> Some "<="
        | "op_GreaterThanOrEqual" -> Some ">="
        | _ -> None

    let unary =
        match methodName with
        | "op_UnaryNegation" -> Some "-"
        | "op_UnaryPlus" -> Some "+"
        | "op_OnesComplement" -> Some "~"
        | "op_LogicalNot" -> Some "!"
        | _ -> None

    match methodName, args, binary, unary with
    | ("op_Implicit" | "op_Explicit"), [ a ], _, _ -> Some $"(%s{mark}(%s{typeToString returnType})(%s{a}))"
    | _, [ a; b ], Some op, _ -> Some $"(%s{mark}%s{a} %s{op} %s{b})"
    | _, [ a ], _, Some op -> Some $"(%s{mark}%s{op}(%s{a}))"
    | _ -> None

/// How C# writes the runtime's `Spans.Ref` and `Spans.Length`, which the
/// prelude's span functions import: as an index into the span and its
/// `Length`. `None` for any other method.
///
/// A call copies the span, also when .NET inlines it. In a large method,
/// such as code that `scan` expands to, the copies stop .NET from proving
/// that an index is in the span, and each read is then checked twice.
let private spanAccess (clrType: string) (methodName: string) (args: string list) : string option =
    match clrType, methodName, args with
    | "Bjolang.Runtime.Spans", "Ref", [ s; i ] -> Some $"(%s{s})[%s{i}]"
    | "Bjolang.Runtime.Spans", "Length", [ s ] -> Some $"(%s{s}).Length"
    | _ -> None

/// A numeric literal, spelled for the type the checker gave it.
///
/// Two things happen here that did not used to. The digits are no longer
/// emitted verbatim — `21uy` is Bjolang's spelling of a byte and not C#'s, so
/// `(byte->string 21uy)` was a program that type-checked and would not compile
/// — and a literal that settled at a *type parameter* is built through the
/// implementor's own `CreateChecked`, which is the only way to write a number
/// at a type C# does not know yet.
///
/// `CreateChecked` is a member of `INumberBase`, so it is legal exactly when
/// the enclosing function carries the `Num` that `collectTraitConstraints`
/// reads off the literal. Checked rather than truncating: a literal too large
/// for the type it is used at is a mistake, and one `Inference` has already
/// refused — this is what the run-time answer would be if it had not.
/// A C# type's text, without the comments it may carry, for a binding mark:
/// a comment would end the mark.
let private markedType (t: string) =
    System.Text.RegularExpressions.Regex.Replace(t, @"/\*.*?\*/", "").Trim()

/// The binding check's mark for a call Codegen writes as fixed text: the
/// overload's documentation-comment ID, then the type arguments of a generic
/// method as C# types. Empty unless `BJOLANG_CHECK_BINDING=1`.
let private fixedMark (identity: string) (typeArgs: string list) : string =
    if DotNetInterop.DocId.checkBinding then
        let marked = identity :: List.map markedType typeArgs |> String.concat "|"
        $"/*@bind %s{marked}*/"
    else
        ""

/// `fixedMark` for the only method named `methodName` of the .NET type
/// `typeName`.
let private soleMark (typeName: string) (methodName: string) (typeArgs: string list) : string =
    if DotNetInterop.DocId.checkBinding then
        let identity =
            match DotNetInterop.tryResolveType typeName with
            | Some t ->
                match t.GetMethods() |> Array.filter (fun m -> m.Name = methodName) with
                | [| m |] -> DotNetInterop.DocId.ofMethod m
                | several -> $"unresolved (%d{several.Length} methods %s{methodName})"
            | None -> $"unresolved (no type %s{typeName})"

        fixedMark identity typeArgs
    else
        ""

/// The binding check's mark for `new Exception(message)`.
let private exceptionMark () = fixedMark "M:System.Exception.#ctor(System.String)" []

/// `spelled`, the C# of a literal at `t`, with the binding check's mark for
/// what it calls, for a number C# has no literal for:
/// - `((T)(5L))`, a user-defined conversion from `long` or `ulong`;
/// - `T.Parse("...", culture)`;
/// - `new T(n, d)`, the constructor of a rational from two `long`s or two
///   `BigInteger`s.
/// - Unchanged for any other literal, and unless `BJOLANG_CHECK_BINDING=1`.
let private literalMark (t: HMType) (spelled: string) : string =
    let insertAt (i: int) (identity: string) = spelled.Insert(i, $"/*@bind %s{identity}*/")

    let ofResult (r: Result<System.Reflection.MethodBase, string>) =
        match r with
        | Ok m -> DotNetInterop.DocId.ofMethod m
        | Error reason -> $"unresolved (%s{reason})"

    match DotNetInterop.tryClrTypeOf t with
    | Some clr when DotNetInterop.DocId.checkBinding && not clr.IsPrimitive ->
        let parse = clr.Name + ".Parse("

        if spelled.StartsWith "((" then
            let source = if spelled.EndsWith "UL))" then typeof<uint64> else typeof<int64>
            insertAt 1 (DotNetInterop.resolveConversion source clr |> Result.map (fun m -> m :> System.Reflection.MethodBase) |> ofResult)
        elif spelled.StartsWith "new " then
            let parameters = if spelled.Contains ".Parse(" then [| typeof<System.Numerics.BigInteger>; typeof<System.Numerics.BigInteger> |] else [| typeof<int64>; typeof<int64> |]

            let ctor =
                match clr.GetConstructor parameters with
                | null -> Error "no constructor"
                | c -> Ok(c :> System.Reflection.MethodBase)

            insertAt (spelled.IndexOf '(' + 1) (ofResult ctor)
        elif spelled.Contains parse then
            let method =
                match clr.GetMethod("Parse", [| typeof<string>; typeof<System.IFormatProvider> |]) with
                | null -> Error "no Parse(string, IFormatProvider)"
                | m -> Ok(m :> System.Reflection.MethodBase)

            insertAt (spelled.IndexOf parse + parse.Length) (ofResult method)
        else
            spelled
    | _ -> spelled

let private numericLiteral (where: Lexer.Range) (t: HMType) (text: string) : string =
    // A literal at a newtype is one at the number type it wraps.
    match NumericLiteral.settled (eraseNewtypes t) with
    | TVar _ as v ->
        // `CreateChecked<TOther>` of `INumberBase<T>`, at the type of the C#
        // literal: `int`, else `long`, else `ulong`, else `double`.
        let digits = NumericLiteral.digits text

        let mark =
            if DotNetInterop.DocId.checkBinding then
                let other =
                    let invariant = System.Globalization.CultureInfo.InvariantCulture
                    let style = System.Globalization.NumberStyles.AllowLeadingSign

                    if fst (System.Int32.TryParse(digits, style, invariant)) then [ "int" ]
                    elif fst (System.Int64.TryParse(digits, style, invariant)) then [ "long" ]
                    elif fst (System.UInt64.TryParse(digits, style, invariant)) then [ "ulong" ]
                    elif digits.StartsWith "0x" || digits.StartsWith "-0x" then []
                    else [ "double" ]

                fixedMark $"member CreateChecked System.Numerics.INumberBase<%s{markedType (typeToString v)}>" other
            else
                ""

        $"%s{typeToString v}.CreateChecked(%s{mark}%s{digits})"
    | concrete ->
        match NumericLiteral.csharp concrete text with
        | Some spelled -> literalMark concrete spelled
        | None -> codegenError where $"'%s{text}' is a number, and the type it reached emission at is not one."

/// Does this expression yield no C# value at all?
///
/// True for a foreign method reflected as `System.Void`, and for the
/// statement-shaped forms — `set!`, `yield` — that are given the same type. It
/// is *false* for `Unit`, which is an ordinary value: that is the whole
/// distinction, and every emission site below turns on it.
let private isVoidType (t: HMType) = typeToString t = "void"

/// The type a C# local holding a value of `t` is declared with: `var`, unless
/// C# cannot infer it. A lambda has no type of its own (CS8917), and neither
/// has a tuple with one in it (CS0815), so a function's type, or a tuple's
/// with a function in it, is written out.
let private localDeclarationType (t: HMType) : string =
    let rec holdsFunction (t: HMType) =
        match t with
        | TMeta { Value = Some inner } -> holdsFunction inner
        | TFun _ -> true
        | TTuple items -> List.exists holdsFunction items
        | _ -> false

    if holdsFunction t then typeToString t else "var"

/// A type as an explicit C# type argument. `void` is not a type argument, so a
/// generic instantiated at void, such as `(tx-retry tx)` in a void position,
/// is instantiated at the unit.
let private typeArgToString (t: HMType) =
    if isVoidType t then "Bjoml.Unit" else typeToString t

/// What a method of this colour actually returns in C#.
///
/// A bjoroutine's declared return type is what it hands back to *its caller in
/// Bjolang*; the C# method returns a `ValueTask` of it, and the caller's
/// `await` unwraps it. So the Bjolang type is the payload, not the
/// return type, and `(: fetch (-> string string))` compiles to
/// `async ValueTask<string> fetch(string)`.
///
/// A bjoroutine that yields nothing yields the *unit* rather than a
/// non-generic `ValueTask`, and spelling it `ValueTask<Bjoml.Unit>` keeps one
/// shape for every colour: one awaited-result rule, and one `Promise<T>` for
/// `bjo` to hand back later.
let private returnTypeString (effect: Effect) (retType: HMType) : string =
    match groundEffect effect with
    | ESync -> typeToString retType
    | EAsync ->
        let payload = if isVoidType retType then "Bjoml.Unit" else typeToString retType
        $"System.Threading.Tasks.ValueTask<%s{payload}>"
    // The wall: C# cannot be generic over async-ness, so an arrow that has not
    // been pinned to one colour has no single string to return. `groundEffect`
    // has already defaulted everything that could be defaulted, so what is left
    // is a *named* effect variable — which nothing constructs.
    | EPoly
    | EMeta _
    | EEffVar _ -> failwith "Internal error: cannot emit a method whose effect is still undecided"

/// The C# spelling of the unit value. One place, because it is written both
/// where a unit is returned and where one is discarded.
let private unitValue = "default(Bjoml.Unit)"

/// The C# element type of a single-argument container type such as the runtime
/// `SchemeList<T>` or `Vec<T>`.
///
/// If the type checker couldn't figure out the exact type, we just emit it as
/// a C# `object`. This prevents the compiler from crashing during the code
/// generation phase due to an unresolved type.
let rec private elementTypeString (t: HMType) =
    match eraseNewtypes t with
    | TCon (_, [ elemT ]) -> elementTypeToString elemT
    | TMeta { Value = Some inner } -> elementTypeString inner
    | _ -> "object"

/// Every type variable mentioned by `t`, in source spelling.
///
/// Not built on `TypedAST.foldType`, which calls its leaf function on the `TVar`
/// itself: the `TAssoc` case here has to be recognized one level *above* that
/// `TVar`, because the name it yields is made from the projection.
let rec collectTypeVars (t: HMType) : Name list =
    match t with
    | TVar name -> [ name ]
    | TFun (args, ret, _) -> (args |> List.collect collectTypeVars) @ collectTypeVars ret
    | TCon (_, args) -> args |> List.collect collectTypeVars
    | TTuple types -> types |> List.collect collectTypeVars
    | TMeta m ->
        match m.Value with
        | Some t' -> collectTypeVars t'
        | None -> []
    // The projection is itself a type parameter, not a mention of the
    // implementor: `Foldable %c`'s element type is `T_c_item`, and a local
    // function that uses it must not redeclare it.
    | TAssoc (_, assocName, TVar implVar) -> [ assocTypeVar implVar assocName ]
    | TAssoc (_, _, implType) -> collectTypeVars implType
    | TNum (carrier, _) -> collectTypeVars carrier

/// The type parameters a C# local function of type `funType` declares: the
/// type variables it mentions that the enclosing scope does not declare.
let private localTypeParams (inScope: Set<string>) (funType: HMType) : Name list =
    collectTypeVars funType
    |> List.distinct
    |> List.filter (fun v -> not (Set.contains (typeParamKey v) inScope))

/// The type each type variable of `declared` stands for in `actual`, found by
/// matching the two types' shapes. A variable that matches nothing is left out.
let rec private bindTypeVars (acc: Map<Name, HMType>) (declared: HMType) (actual: HMType) : Map<Name, HMType> =
    match declared, actual with
    | TMeta { Value = Some d }, _ -> bindTypeVars acc d actual
    | _, TMeta { Value = Some a } -> bindTypeVars acc declared a
    | TVar v, a -> if acc.ContainsKey v then acc else Map.add v a acc
    | TFun(ps, r, _), TFun(qs, q, _) when ps.Length = qs.Length -> List.fold2 bindTypeVars (bindTypeVars acc r q) ps qs
    | TCon(_, xs), TCon(_, ys) when xs.Length = ys.Length -> List.fold2 bindTypeVars acc xs ys
    | TTuple xs, TTuple ys when xs.Length = ys.Length -> List.fold2 bindTypeVars acc xs ys
    | TNum(c, _), TNum(d, _) -> bindTypeVars acc c d
    | _ -> acc

/// What is to become of the value a block produces.
///
/// Every case but `Effect` describes a *terminal* position: once the value is
/// discharged, the block is over, and inside an inlined loop that means leaving
/// the loop. `Effect` is the other thing a block can be — one statement among
/// several, after which control simply continues — and the two must not be
/// confused. Spelling both as `Discard` made every intermediate `(println x)`
/// in a named `let` compile to `println(x); break;`.
type BlockTarget =
    | Return
    | Assign of string
    | DeclareAndAssign of string * string
    /// Terminal, but the value is thrown away.
    | Discard
    /// Not terminal: run it for its effect, then fall through to the statements
    /// that follow.
    | Effect

/// How a type constructor is spelled in published metadata.
///
/// Intentionally the inverse of only part of `Annotations.typeNameMap`: an entry
/// added here changes what every `.dll` already on disk reads back as.
let private shortPrimitiveName (key: Name) : string =
    let name = Name.text key

    match name with
    | _ when name = TypeConstants.Int32Name -> "int"
    | _ when name = TypeConstants.StringName -> "string"
    | _ when name = TypeConstants.BooleanName -> "bool"
    | _ when name = TypeConstants.VoidName -> "void"
    | _ -> name

let rec serializeHMType (t: HMType) : string =
    match t with
    // A trait object type is serialized as written in source syntax, e.g.
    // `(dyn Foldable #:item int)`, so `parseType` can read it back. The
    // internal name contains spaces and is not valid surface syntax.
    | TCon (name, args) when Naming.isDynType (Name.text name) ->
        let assocs =
            List.zip (Naming.dynAssocNamesOf (Name.text name)) args
            |> List.collect (fun (assocName, t) -> [ "#:" + assocName; serializeHMType t ])

        "(" + String.concat " " ("dyn" :: (Naming.dynTraitOf (Name.text name)).Value :: assocs) + ")"
    | TCon (name, args) ->
        let baseName = shortPrimitiveName name
        if args.IsEmpty then baseName
        else $"(%s{baseName} " + String.concat " " (List.map serializeHMType args) + ")"
    | TVar name -> Name.text name
    // The arrow head carries the effect, so an `ESync` signature — every
    // signature that exists today — serializes exactly as it always did and
    // every `.dll` already on disk still reads back.
    | TFun (args, ret, eff) ->
        let head = arrowHead eff
        if args.IsEmpty then $"(%s{head} %s{serializeHMType ret})"
        else $"(%s{head} " + String.concat " " (List.map serializeHMType args) + $" %s{serializeHMType ret})"
    | TTuple types ->
        $"(Tuple " + String.concat " " (List.map serializeHMType types) + ")"
    | TMeta m ->
        match m.Value with
        | Some v -> serializeHMType v
        | None -> "object"
    // An unresolved associated type has to survive into the metadata as an
    // associated type. Flattening it to `object` used to make an imported
    // signature unusable: `fold`'s element type is `%item`, and `object` will
    // not unify with the `int` the caller actually has.
    | TAssoc (traitName, assocName, implType) ->
        $"(assoc %s{Name.text traitName} %s{Name.text assocName} %s{serializeHMType implType})"
    // `(units double key^1 key^-2 'u^1/2)`: unit atoms by key, read back by
    // `Annotations.resolveWith`.
    | TNum (carrier, unit) ->
        "(units " + String.concat " " (serializeHMType carrier :: Units.toMetadataParts unit) + ")"


/// A trait signature that mentions the implementor applied.
///
/// The hole is written as the implementor variable in applied position —
/// `('m 'a)`. We format it this way because `parseType` specifically recognizes
/// this syntax as a macro hole. If we didn't do this, it would just parse it
/// as a normal type constructor named `m`.
let rec serializeTplType (implementorVar: string) (t: TplType) : string =
    let go = serializeTplType implementorVar

    match t with
    | TplCon(name, args) ->
        let baseName = shortPrimitiveName name

        if args.IsEmpty then baseName
        else $"(%s{baseName} " + String.concat " " (List.map go args) + ")"
    | TplVar name -> Name.text name
    | TplFun(args, ret, eff) ->
        let head = arrowHead eff
        if args.IsEmpty then $"(%s{head} %s{go ret})"
        else $"(%s{head} " + String.concat " " (List.map go args) + $" %s{go ret})"
    | TplTuple types -> "(Tuple " + String.concat " " (List.map go types) + ")"
    | TplHole args ->
        "('" + implementorVar.TrimStart('\'') + " " + String.concat " " (List.map go args) + ")"

let rec serializeFType (ft: Ast.FType) : string =
    match ft with
    | Ast.TName(n, _) -> Name.text n
    | Ast.TApp(n, args, _) -> $"(%s{Name.text n} " + String.concat " " (List.map serializeFType args) + ")"
    | Ast.TArrow(mandatory, keywords, restOpt, ret, colour, _) ->
        let mandatoryStrs = mandatory |> List.map serializeFType
        let keywordStrs = keywords |> List.map (fun (n, t) -> $"(#:%s{Name.text n} {serializeFType t})")
        let restStrs = match restOpt with Some t -> [$"#:rest {serializeFType t}"] | None -> []
        let allParts = mandatoryStrs @ keywordStrs @ restStrs @ [serializeFType ret]
        // The head carries the colour, and it is the only place it can: an
        // importing module has no definition to read it off.
        "(" + arrowHead (colourEffect colour) + " " + String.concat " " allParts + ")"

// ---------------------------------------------------------------------------
// Untyped expressions, for inline templates
// ---------------------------------------------------------------------------

/// What has to survive a round trip through the reader.
///
/// The metadata string is escaped again on its way into a C# attribute, so
/// backslashes have to be doubled *here* as well as there; escaping only quotes
/// used to turn `\"` into `\\"`, which closes the C# literal.
let private escapeSexpr (s: string) =
    s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\t", "\\t")

/// A local function's parameters, refused if they are anything a `(fun ...)`
/// cannot say.
///
/// A keyword parameter is a calling convention and a spliced body carries no
/// call to hold it. Refusing here rather than emitting something lossy is what
/// keeps the round trip honest: `isSerializableTemplate` catches this, the
/// template is simply not published, and the landing pad — always emitted —
/// answers instead.
let private serializableParams (args: Ast.DefunArg list) : string list =
    let names = Ast.mandatoryNames args

    if names.Length <> args.Length then
        failwith "an inline template body may not contain a local function with keyword or rest parameters"

    names |> List.map Name.text

/// A local `defun`'s parameters as it was written, with the types given to
/// them. A type on a parameter is what ties the function to the enclosing
/// signature's type variables, and without it the function is generalized on
/// its own when the body is read back.
let private serializableDefunParams (args: Ast.DefunArg list) : string list =
    args
    |> List.map (function
        | Ast.MandatoryArg(n, Some t) -> $"(: %s{Name.text n} %s{serializeFType t})"
        | Ast.MandatoryArg(n, None) -> Name.text n
        | _ -> failwith "an inline template body may not contain a local function with keyword or rest parameters")

/// A published body's code is marked with the module that wrote it where that
/// is not the module of its surroundings, so that `Ast.readOrigins` can give it
/// back the same access to `#:opaque` representations it had where it was
/// written. `cur` is the surroundings' module, and `""` writes no markers.
let private marked (cur: string) (own: string) (text: string) =
    if cur <> "" && own <> "" && own <> cur then
        $"(%s{Ast.originMarker} \"%s{escapeSexpr own}\" %s{text})"
    else
        text

let private within (cur: string) (own: string) = if cur = "" || own = "" then cur else own

let rec private serializeExprAt (cur: string) (e: Ast.Expr) : string =
    let own = (Ast.exprRange e).Module
    marked cur own (serializeExprNode (within cur own) e)

and private serializeExprNode (here: string) (e: Ast.Expr) : string =
    let list (parts: string list) = "(" + String.concat " " parts + ")"

    match e with
    | Ast.EInt(v, _) -> v
    | Ast.EString(v, _) -> "\"" + escapeSexpr v + "\""
    | Ast.EChar(c, _) -> $"#\\x%X{c}"
    | Ast.EBool(b, _) -> if b then "#t" else "#f"
    | Ast.EResolved(n, _) -> Name.text n
    | Ast.EQuotedSymbol(s, _) -> "'" + Name.text s
    | Ast.EKeyword(k, _) -> "#:" + Name.text k
    | Ast.EIdent(n, _) -> Name.text n
    | Ast.ETuple(items, _) -> list ("Tuple" :: List.map (serializeExprAt here) items)
    // Read back as the form it was written as, which the importer resolves for
    // the colour of wherever the body lands.
    | Ast.EApp(Ast.EResolved(marker, _), [ syncBody; bjoBody ], _) when marker = Ast.byColourMarker ->
        list
            [ "by-colour"
              list [ "#:sync"; serializeExprAt here syncBody ]
              list [ "#:bjo"; serializeExprAt here bjoBody ] ]
    | Ast.EApp(target, args, _) -> list (serializeExprAt here target :: List.map (serializeExprAt here) args)
    | Ast.ECast(t, v, _) -> list [ "cast"; serializeFType t; serializeExprAt here v ]
    | Ast.EDynPack(traitName, v, _) -> list [ "dyn"; Name.text traitName; serializeExprAt here v ]

    // Round-trips as its own form: re-importing it as a plain `let` would put
    // the generalization back, which is the whole thing it exists to prevent.
    | Ast.ELetMono(n, value, body, _) ->
        list [ "let/mono"; Name.text n; serializeExprAt here value; serializeExprAt here body ]

    // A local function goes back out as the `defun` it was read from, in a body
    // block of its own. `SeqFusion` recognizes a loop's functions only in that
    // shape, and a `(fun ...)` bound by `let` reads back as a lambda value.
    // A function whose body names an outer binding of its own name stays a
    // `let`: as a `defun` that name would read back as the function itself.
    // The annotation of a function is its return type, written after `:`.
    | Ast.ELet(n, true, args, ann, value, body, _)
        when not (Set.contains n (Ast.freeNames (Set.ofList (Ast.mandatoryNames args)) value)) ->
        list [ "let"; "()"
               serializeLocalDefun here n args ann value
               serializeExprAt here body ]

    // An annotation is written as `(: value T)`, which reads back as an
    // annotation. A `cast` converts and does not check, and a value such as
    // `as-delegate` takes its type from the annotation.
    | Ast.ELet(n, isFun, args, ann, value, body, _) ->
        let annotatedValue (v: string) =
            match ann with
            | Some t -> list [ ":"; v; serializeFType t ]
            | None -> v

        let annotated =
            if isFun then
                list [ "fun"; list (serializableParams args); annotatedValue (serializeExprAt here value) ]
            else
                annotatedValue (serializeExprAt here value)

        // We emit exactly one binding per `let`. This isn't just for neatness:
        // if we grouped multiple bindings into a single `let`, the variables
        // would shadow each other incorrectly when parsed back, because a single
        // `let` evaluates all its bindings simultaneously.
        list [ "let"; list [ list [ Name.text n; annotated ] ]; serializeExprAt here body ]

    | Ast.ELetRec(bindings, body, _) ->
        // A body block: consecutive `def`/`defun` forms are collected back into
        // one mutually-recursive group by the reader.
        let defs =
            bindings
            |> List.map (fun (n, isFun, args, ann, value) ->
                if isFun then
                    serializeLocalDefun here n args ann value
                else
                    let binder =
                        match ann with
                        | Some t -> list [ ":"; Name.text n; serializeFType t ]
                        | None -> Name.text n

                    list [ "def"; binder; serializeExprAt here value ])

        list ([ "let"; "()" ] @ defs @ [ serializeExprAt here body ])

    | Ast.ELetMutable(n, _, value, body, _) ->
        list [ "let"; "()"; list [ "def/mutable"; Name.text n; serializeExprAt here value ]; serializeExprAt here body ]

    | Ast.ESet(n, v, _) -> list [ "set!"; Name.text n; serializeExprAt here v ]
    | Ast.EIf(c, t, f, _) -> list [ "if"; serializeExprAt here c; serializeExprAt here t; serializeExprAt here f ]
    | Ast.EWhen(c, b, negated, _) ->
        list [ (if negated then "unless" else "when"); serializeExprAt here c; serializeExprAt here b ]
    | Ast.EFun(args, body, colour, _) ->
        let head = match colour with Ast.Suspending -> "bjoroutine" | Ast.Ordinary -> "fun"
        list [ head; list (List.map Name.text args); serializeExprAt here body ]
    | Ast.ERecordUpdate(n, fields, _) ->
        list ("record-set" :: Name.text n :: (fields |> List.map (fun (k, v) -> list [ Name.text k; serializeExprAt here v ])))
    | Ast.ERecordSet(n, fields, _) ->
        list ("record-set!" :: Name.text n :: (fields |> List.map (fun (k, v) -> list [ Name.text k; serializeExprAt here v ])))
    | Ast.EGetField(target, f, _) -> list [ "record-ref"; serializeExprAt here target; Name.text f ]
    | Ast.EVec(items, _) -> "[" + String.concat " " (List.map (serializeExprAt here) items) + "]"
    | Ast.EArray(items, _) -> "#[" + String.concat " " (List.map (serializeExprAt here) items) + "]"

    | Ast.EMatch(target, clauses, _) ->
        let clauseStrs =
            clauses
            |> List.map (fun (pat, guard, body) ->
                match guard with
                | Some g -> list [ serializePatternAt here pat; "#:when"; serializeExprAt here g; serializeExprAt here body ]
                | None -> list [ serializePatternAt here pat; serializeExprAt here body ])

        list ("match" :: serializeExprAt here target :: clauseStrs)

    | Ast.ESeq(body, _) -> list [ "seq"; serializeExprAt here body ]
    // The kind is written back as the surface form it came from, so the reader
    // needs nothing new: `(spawn ...)` parses to the same node it serialized
    // from.
    | Ast.EBjo(body, kind, _) ->
        let head =
            match kind with
            | Ast.SpawnScoped -> "bjo"
            | Ast.SpawnUnit -> "spawn"
            | Ast.SpawnDaemon -> "spawn/daemon"
            | Ast.SpawnDetached -> "spawn/detached"

        list [ head; serializeExprAt here body ]
    | Ast.ETaskEvent(body, _) -> list [ "task->event"; serializeExprAt here body ]
    | Ast.EYield(v, _) -> list [ "yield"; serializeExprAt here v ]
    | Ast.EYieldFrom(s, _) -> list [ "yield-from"; serializeExprAt here s ]

    | Ast.EWithReturn(name, body, _) -> list [ "with-return"; Name.text name; serializeExprAt here body ]

    // A `def` holds the rest of the body it was written in, and the reader
    // gives it that sequel back by position rather than from the form itself.
    // So it is written out as a *body* — `begin` splices in body position, and
    // `parseBody` hands the form whatever follows it there, which is exactly
    // the sequel that went in.
    //
    // One clause per form, which is what a `def*` was already read as: its
    // clauses nest, so each of them writes itself back as a `def` of its own.
    | Ast.EDefMatch(binder, scrutinee, failure, sequel, _) ->
        let failureForms =
            match failure with
            | Ast.FailNone -> []
            | Ast.FailPropagate -> [ ":propagate" ]
            // The `def` of the binder that `:default` became is written out
            // beside it, so what is left of the form here leaves with the value.
            | Ast.FailLeaveWith value
            | Ast.FailDefault value -> [ ":leave-with"; serializeExprAt here value ]
            | Ast.FailLeave arms ->
                ":leave" :: (arms |> List.map (fun (pat, body) -> list [ serializePatternAt here pat; serializeExprAt here body ]))

        let bindForm =
            list ([ "def"; serializePatternAt here binder; serializeExprAt here scrutinee ] @ failureForms)

        list [ "begin"; bindForm; serializeExprAt here sequel ]

    // `(def (a b) pair)`. Written with the `Tuple` head so that a first name
    // starting with a capital does not read back as a constructor pattern.
    | Ast.ELetTuple(names, value, body, _) ->
        list [ "begin"; list [ "def"; list ("Tuple" :: List.map Name.text names); serializeExprAt here value ]; serializeExprAt here body ]

    // No reader form produces these, so none can appear in a template body.
    | Ast.EList _ -> failwith "an inline template body may not contain a bare list literal"
    // `,@` is spellable only inside a quote, and a quote of a list is the
    // `EList` refused on the line above — so this is reachable for a quoted
    // *vec* alone. It goes the same way, and for the same reason: there is no
    // source spelling for a splice on its own, so writing one out would produce
    // something the reader cannot read back. `isSerializableTemplate` catches
    // this, the template is not published, and the landing pad answers instead.
    | Ast.ESplice _ -> failwith "an inline template body may not contain a spliced literal"
    // A `(loop ...)` desugars to one: see `LoopDesugar.guardLoop`.
    | Ast.ETryFinally(body, cleanup, _) ->
        list [ "try"; serializeExprAt here body; "#:finally"; serializeExprAt here cleanup ]
    | Ast.ETryCatch _ -> failwith "an inline template body may not contain try/catch"
    | Ast.EHoist(body, _) -> list [ "please-hoist-i-promise-i-am-not-naughty"; serializeExprAt here body ]

/// A local `defun` as it was written: its parameters with their types, and
/// its return type after `:`.
and private serializeLocalDefun
    (here: string)
    (name: Name)
    (args: Ast.DefunArg list)
    (ret: Ast.FType option)
    (value: Ast.Expr)
    : string =
    let returns =
        match ret with
        | Some t -> [ ":"; serializeFType t ]
        | None -> []

    "("
    + String.concat
        " "
        ([ "defun"; "(" + String.concat " " (Name.text name :: serializableDefunParams args) + ")" ]
         @ returns
         @ [ serializeExprAt here value ])
    + ")"

/// A pattern, written back as source.
///
/// In this group because a pattern holds an expression: a view's step. A
/// pattern macro is not written back, and cannot be — it expanded while the
/// module holding this body was parsed, and what is stored is what it produced.
and private serializePatternAt (cur: string) (p: Ast.Pattern) : string =
    let own = (Ast.patternRange p).Module
    marked cur own (serializePatternNode (within cur own) p)

and private serializePatternNode (here: string) (p: Ast.Pattern) : string =
    match p with
    | Ast.PWildcard _ -> "_"
    | Ast.PIdent(n, _) -> Name.text n
    | Ast.PInt(v, _) -> v
    | Ast.PString(v, _) -> "\"" + escapeSexpr v + "\""
    // Always the hex spelling: it round-trips through the lexer for every
    // codepoint, including ones with no name and ones that are not printable.
    | Ast.PChar(c, _) -> $"#\\x%X{c}"
    | Ast.PBool(b, _) -> if b then "#t" else "#f"
    | Ast.PKeyword(k, _) -> "#:" + Name.text k
    | Ast.PQuotedSymbol(s, _) -> "'" + Name.text s
    // Always parenthesized, even with no arguments. A bare name reads back as a
    // constructor only when it happens to start with a capital, and that is not
    // something to rely on.
    | Ast.PConstruct(n, args, _) ->
        "(" + String.concat " " (Name.text n :: List.map (serializePatternAt here) args) + ")"
    | Ast.PList(items, tailOpt, _) -> serializeSeqPattern here "List" items tailOpt
    | Ast.PVec(items, tailOpt, _) -> serializeSeqPattern here "Vec" items tailOpt
    | Ast.PArray(items, tailOpt, _) -> serializeSeqPattern here "Array" items tailOpt
    | Ast.PTuple(items, _) -> "(" + String.concat " " ("Tuple" :: List.map (serializePatternAt here) items) + ")"
    | Ast.PTypeTest(t, binder, _) ->
        "(:is " + String.concat " " (t :: (binder |> Option.map Name.text |> Option.toList)) + ")"
    | Ast.POr(alts, _) -> "(or " + String.concat " " (List.map (serializePatternAt here) alts) + ")"
    | Ast.PAnd(alts, _) -> "(and " + String.concat " " (List.map (serializePatternAt here) alts) + ")"
    // The step is written as the function it already is, so it reads back
    // without the `&` form being re-derived.
    | Ast.PView(step, inner, _) ->
        "(:view " + serializeExprAt here step + " " + serializePatternAt here inner + ")"
    // Back as the form it was written as.
    | Ast.PCompare(bounds, _) ->
        let form =
            match bounds with
            | [ ">=", lo; "<=", hi ] -> [ ":between"; serializePatternAt here lo; serializePatternAt here hi ]
            | [ ">=", b ] -> [ ":at-least"; serializePatternAt here b ]
            | [ "<=", b ] -> [ ":at-most"; serializePatternAt here b ]
            | [ ">", b ] -> [ ":greater-than"; serializePatternAt here b ]
            | [ "<", b ] -> [ ":less-than"; serializePatternAt here b ]
            | _ -> failwith "Internal error: a comparison the parser does not write"

        "(" + String.concat " " form + ")"
    // Both readings, so that the importer, which may not have the pattern
    // macro, takes the one this module took.
    | Ast.PFieldOr(label, field, other, _) ->
        let otherText =
            match other with
            | Ok p -> serializePatternAt here p
            | Error message -> $"(%s{Ast.patternErrorMarker} \"%s{escapeSexpr message}\")"

        $"(%s{Ast.fieldOrPatternMarker} (%s{Name.text label} %s{serializePatternAt here field}) %s{otherText})"

and private serializeSeqPattern (here: string) (head: string) items tailOpt =
    let itemStrs = items |> List.map (serializePatternAt here)
    let tailStrs =
        match tailOpt with
        | Some t -> [ serializePatternAt here t; "..." ]
        | None -> []
    "(" + String.concat " " (head :: (itemStrs @ tailStrs)) + ")"

/// Writes an untyped expression as source the reader accepts again.
///
/// The *untyped* expression is what an inline template stores: `HMType` is full
/// of mutable metavariable cells that mean nothing outside the compilation that
/// made them, and re-inferring the body at the call site is exactly what gives
/// the method a type its trait signature could not express.
let serializeExpr (e: Ast.Expr) : string = serializeExprAt "" e

/// The same, for a body published in metadata, which the importer reads back
/// with `Ast.readOrigins home`.
let serializeExprFrom (home: string) (e: Ast.Expr) : string = serializeExprAt home e

/// A pattern, written back as source.
let serializePattern (p: Ast.Pattern) : string = serializePatternAt "" p

/// Can this body be written out and read back at all? A template that cannot be
/// serialized is simply not exported; its landing pad still is.
let isSerializableTemplate (e: Ast.Expr) : bool =
    try
        serializeExpr e |> ignore
        true
    with _ ->
        false

let getUnionTypeString (hm: HMType) (parentName: Name) : string =
    let rec findCon t =
        match t with
        | TCon(n, args) when n = parentName -> Some (n, args)
        | TFun(_, ret, _) -> findCon ret
        | TMeta m ->
            match m.Value with
            | Some t' -> findCon t'
            | None -> None
        | _ -> None
    match findCon hm with
    | Some (n, args) ->
        let baseName = conBaseName n
        if args.IsEmpty then baseName
        else
            let argsStr = args |> List.map elementTypeToString |> String.concat ", "
            $"%s{baseName}<%s{argsStr}>"
    | None ->
        sanitizeName parentName

/// Backslashes are doubled *first*: escaping only the quotes turns a `\` the
/// source already had into the start of an escape sequence C# does not
/// recognize, and `"a\c"` emits source that does not parse.
///
/// C# also ends a line at U+0085, U+2028 and U+2029, and a regular string
/// literal cannot hold a line end, so these are written as `\u` escapes.
let escapeStringLiteral (s: string) =
    s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t")
     .Replace("\u0085", "\\u0085").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029")

/// A pattern that cannot fail.
///
/// A tuple counts when its parts do: a tuple has exactly one shape, so there is
/// nothing for the pattern to fail against. The same holds for a record or
/// struct pattern. That is not a nicety — C# proves the
/// same thing, and rejects the fallback arm of a switch expression whose arms
/// already cover the type (CS8510). Anything else may fail: a list pattern can
/// meet `Nil`, a vector pattern a shorter vector, a constructor pattern another
/// case of its union.
let rec private isIrrefutablePattern (p: TypedPattern) =
    match p.Node with
    | TPWildcard
    | TPIdent _ -> true
    | TPTuple items -> items |> List.forall isIrrefutablePattern
    | TPRecord(_, fields) -> fields |> List.forall (snd >> isIrrefutablePattern)
    // Every conjunct has to match, so the conjunction fails as soon as any of
    // them can.
    | TPAnd alts -> alts |> List.forall isIrrefutablePattern
    // One alternative that cannot fail is enough. C# proves this too, and
    // rejects a fallback arm after `(3 or _)` (CS8510).
    | TPOr alts -> alts |> List.exists isIrrefutablePattern
    | _ -> false

/// A clause that matches unconditionally; anything after it is dead code.
let private isIrrefutable (c: TMatchClause) =
    c.Guard.IsNone && isIrrefutablePattern c.Pattern

/// Whether an irrefutable clause can be *moved into* a `default:` section.
///
/// A `default:` carries no pattern, so it can only stand in for a clause with
/// nothing to bind or a single name to alias. An irrefutable tuple has parts to
/// destructure, so it stays an ordinary `case` and the `default:` after it keeps
/// its unreachable throw — which a switch *statement*, unlike a switch
/// expression, is content to carry and which the definite-assignment analysis
/// still wants.
let private fitsDefaultSection (c: TMatchClause) =
    isIrrefutable c
    && (match c.Pattern.Node with
        | TPWildcard
        | TPIdent _ -> true
        | _ -> false)

/// The last clause of a match on a declared union, when the clauses above it
/// cover every other case of the union, so that a value that reaches it can
/// only be of its case.
///
/// Such a clause is emitted as the `default:` section, with no type test and
/// no throw after it: `Exhaustiveness` already refuses a match that does not
/// cover its type, and this checks the cover again for the shapes it uses
/// rather than rely on that. The clause must have no guard, and its fields
/// must be names or `_`, which `Deconstruct` binds.
///
/// A switch whose last case is a type test leaves the JIT a test, a null test
/// and a throw, and the JIT gives such a method synthesized profile data where
/// the `default:` shape gets dynamic profile data, and is inlined into its own
/// recursion. A walk of a binary tree with `match` took 1.2 to 1.5 times as
/// long as with the default.
let private impliedLastCase (registry: TraitRegistry) (clauses: TMatchClause list) : TMatchClause option =
    let binderOnly (p: TypedPattern) =
        match p.Node with
        | TPIdent _
        | TPWildcard -> true
        | _ -> false

    let unionCasesOf (t: HMType) =
        match t with
        // The built-in Option and Result are structs with a flag and a field
        // for each payload: a last case of either is read from those fields
        // (see `optionField`).
        | TCon((Name.Is "Option"), _) -> Some [ Name.ofString "Some"; Name.ofString "None" ]
        | TCon((Name.Is "Result"), _) -> Some [ Name.ofString "Ok"; Name.ofString "Err" ]
        | TCon(key, _) ->
            Map.tryFind key registry.Unions |> Option.map (fun (_, cases) -> cases |> List.map fst)
        | _ -> None

    match List.rev clauses with
    | last :: revEarlier when last.Guard.IsNone ->
        match last.Pattern.Node with
        // Cons and Nil are list classes, not cases of a declared union.
        | TPConstruct(name, args) when args |> List.forall binderOnly && Name.text name <> "Cons" && Name.text name <> "Nil" ->
            match unionCasesOf (NumericLiteral.settled last.Pattern.Type) with
            | Some cases when List.contains name cases ->
                let covered =
                    revEarlier
                    |> List.filter (fun c -> c.Guard.IsNone)
                    |> List.collect (fun c ->
                        match c.Pattern.Node with
                        | TPOr alts -> alts
                        | _ -> [ c.Pattern ])
                    |> List.choose (fun p ->
                        match p.Node with
                        | TPConstruct(n, a) when a |> List.forall isIrrefutablePattern -> Some n
                        | _ -> None)
                    |> Set.ofList

                if cases |> List.forall (fun n -> n = name || Set.contains n covered) then
                    Some last
                else
                    None
            | _ -> None
        | _ -> None
    | _ -> None

/// The field of the runtime's `Option` or `Result` struct that holds the
/// payload of case `name`, or None for another case. A module that declares
/// a case of the same name has its own union, which is matched as one.
let private optionField (unionCases: Map<Name, _>) (name: Name) : string option =
    if Map.containsKey name unionCases then
        None
    else
        match name with
        | Name.Is "Some" -> Some "Value"
        | Name.Is "Ok" -> Some "OkValue"
        | Name.Is "Err" -> Some "ErrValue"
        | _ -> None

/// Do these clauses cover `bool` between them?
///
/// The one type a program can exhaust by listing its values, and C# knows it:
/// a fallback arm after both `true` and `false` is CS8510, an error in
/// generated code. `(case b ((#t) ...) ((#f) ...))` makes that shape ordinary,
/// so it is worth the check.
///
/// Guarded clauses do not count. A guard may fail, and then the value is still
/// unmatched.
let private coversBool (clauses: TMatchClause list) =
    let labels =
        clauses
        |> List.filter (fun c -> c.Guard.IsNone)
        |> List.collect (fun c ->
            match c.Pattern.Node with
            | TPOr alts -> alts
            | _ -> [ c.Pattern ])

    let has b =
        labels
        |> List.exists (fun l ->
            match l.Node with
            | TPBool v -> v = b
            | _ -> false)

    has true && has false

/// Does the pattern hold a comparison, such as `(:at-least 0)`, anywhere?
///
/// C# proves from relational patterns which values they cover, and in a
/// switch *expression* it refuses an arm it can prove unreachable (CS8510),
/// also the fallback arm this emitter adds. `Exhaustiveness` reports what
/// Bjolang's own check sees of the same ranges, but the two checks are not the
/// same code. A match that holds a comparison is therefore emitted as a switch
/// statement, which accepts a `default:` after cases that cover everything.
let rec private holdsComparison (pat: TypedPattern) : bool =
    match pat.Node with
    | TPCompare _ -> true
    | _ ->
        let mutable found = false

        pat
        |> TypeVisitor.mapPatternChildrenWith
            id
            (fun child ->
                found <- found || holdsComparison child
                child)
        |> ignore

        found

/// Every clause, having checked that none of them is dead.
///
/// C# rejects arms it can prove are unreachable (CS8510). `Exhaustiveness`
/// reports a clause after an irrefutable one as an error, so nothing reaching
/// here has any — and a clause list that does was built by a pass rather than
/// written, which is a bug here rather than in the program.
let private liveClauses (clauses: TMatchClause list) =
    match clauses |> List.rev with
    | _ :: earlier when earlier |> List.exists isIrrefutable ->
        failwith "internal error: a match clause follows an irrefutable one"
    | _ -> clauses

// ---------------------------------------------------------------------------
// Keyword defaults
// ---------------------------------------------------------------------------

/// The C# constant a keyword parameter's default can be written as, when it can
/// be written as one at all.
///
/// A keyword default is in general an arbitrary expression, evaluated in the
/// callee on every call that omits the argument — see `generateArgumentPrologue`
/// for the machinery that costs. When the default is a literal, none of that is
/// needed: C# can carry the value in the signature itself, and the parameter
/// becomes an ordinary optional one that a keyword-free call does no work for.
///
/// Both halves of the answer matter, which is why the *type* is consulted and
/// not only the node:
///
///   - A C# optional parameter's default must be a constant expression. `1.5`
///     is; `new Bjolang.Runtime.BjoChar(32)`, `BjolangRuntime.Keyword.Intern("k"u8)`
///     and a hoisted `Utf8String` field are how `char`, a keyword and a string
///     are emitted, and are not. Nor is `@true` — the runtime spells the boolean
///     literals as static fields — so `true` and `false` are emitted here
///     directly rather than through `generateExpr`.
///   - A type *parameter* admits no constant default but `default`, so a
///     generic keyword slot is never eligible however literal its default
///     looks.
///
/// One thing does change, and is the price of the whole optimization: a C#
/// optional parameter's default is baked into the *call site* by the C#
/// compiler, so a library that changes a default value only reaches callers
/// that are recompiled. The defaults are part of a library's interface digest
/// (`emittedConstantDefaults`), so a changed one makes its importers stale —
/// `Pipeline.ensureLibrary` — and cannot outlive the build that changed it.
/// Nothing else is observable: the value is a constant, so evaluating it at the
/// call site and evaluating it in the callee cannot be told apart.
let private csharpConstantDefault (kwType: HMType) (kwDefault: TypedExpr) : string option =
    match kwDefault.Node, typeToString kwType with
    // Spelled for its type rather than emitted verbatim — see `numericLiteral`
    // above, which is the same table. A parenthesised cast is still a constant
    // expression, so `((byte)21)` is a legal default. The types are listed
    // rather than defaulted to eligible because `mapPrimitiveType` is free to
    // grow a case that a bare numeral is not a constant of.
    | TInt text, ("int" | "byte" | "short" | "ushort" | "uint" | "long" | "ulong" | "double" | "decimal") ->
        NumericLiteral.csharp kwType text
    | TBool b, "bool" -> Some(if b then "true" else "false")
    | _ -> None

/// Which of a keyword-taking function's two entry points is being emitted.
///
/// A default that is not a constant has to be evaluated somewhere, and the
/// general entry evaluates it in a branch: the argument arrives as an `Option`,
/// and the callee asks whether it was there. A call that passes no keywords at
/// all pays for a question it already knows the answer to.
///
/// So such a function is emitted twice, as two C# overloads of one name. The
/// second takes no keyword parameters and binds every default outright. C# then
/// picks between them with no help from anyone: an overload all of whose
/// parameters have arguments beats one that has to substitute a default, so a
/// keyword-free call selects the keyword-free entry — including across an
/// assembly boundary, where the caller cannot see the defaults at all and does
/// not need to. Call sites are emitted exactly as they were.
type private KeywordEntry =
    /// Keyword parameters in the signature; a default is evaluated only for an
    /// argument this call left out.
    | KeywordParameters
    /// No keyword parameters at all; every default is bound unconditionally.
    | KeywordDefaultsOnly

/// Whether a keyword-free entry point is worth emitting for these parameters.
///
/// Only a default that is *not* a constant costs anything to leave out: a
/// constant one is already carried in the signature, so the general entry is
/// the fast one and a second copy of the body would buy nothing.
let private needsKeywordFreeEntry (kwArgs: (Name * HMType * TypedExpr) list) : bool =
    kwArgs |> List.exists (fun (_, kwType, kwDefault) -> (csharpConstantDefault kwType kwDefault).IsNone)

// ---------------------------------------------------------------------------
// Call shape
// ---------------------------------------------------------------------------

/// The callee's flat parameter types, seen through whatever metavariables
/// inference left in the way.
let rec private funArgTypes (t: HMType) : HMType list option =
    match t with
    | TFun (argTypes, _, _) -> Some argTypes
    | TMeta { Value = Some inner } -> funArgTypes inner
    | _ -> None

/// Whether the callee's last parameter is the array a `#:rest` resolves to.
///
/// Read off the flat type, because that is all a call site has: `FunMeta`
/// records which parameters are really keyword and rest ones, and it does not
/// reach code generation. A function whose last *mandatory* parameter happens
/// to be an array is therefore indistinguishable from one with a rest
/// parameter — a pre-existing limit of reading the shape off the type, and
/// harmless while such a function has no keyword parameters, which is the only
/// case where the two are treated differently.
///
/// The call's last argument has to be an array too: `Inference` always passes
/// the rest arguments as one, so a call whose last argument is anything else
/// has none. Without that, a keyword parameter that comes last and happens to
/// be an array — `make-array`'s `#:fill`, for an array of arrays — reads as a
/// rest parameter, and the last mandatory argument is passed as the array.
///
/// A module function's `FunMeta` answers it outright, and is asked first: a
/// function whose last mandatory parameter and last keyword parameter are
/// both arrays looks, by its type, as if it had a rest parameter.
let private calleeHasRest (funMetas: NameMap<FunMeta>) (target: TypedExpr) (args: TypedExpr list) : bool =
    let isArray t =
        match t with
        | TCon ((Name.Is "Array"), _) -> true
        | _ -> false

    match target.Node with
    | TIdent(name, _) when funMetas.ContainsKey name -> funMetas[name].RestParam.IsSome
    | _ ->

    match funArgTypes target.Type with
    | Some argTypes when not argTypes.IsEmpty && not args.IsEmpty ->
        isArray (List.last argTypes) && isArray (List.last args).Type
    | _ -> false

/// Whether the callee *declares* keyword parameters — which is a different
/// question from whether this call supplies any, and the one that decides how
/// the call has to be written.
///
/// The flat type is mandatory ++ keyword ++ rest?, and a call's positional
/// arguments are mandatory ++ the rest array, so whatever the type has over the
/// arguments is the keyword slots.
let private calleeDeclaresKeywords (target: TypedExpr) (args: TypedExpr list) : bool =
    match funArgTypes target.Type with
    | Some argTypes -> argTypes.Length > args.Length
    | None -> false

// ---------------------------------------------------------------------------
// Statement shape
// ---------------------------------------------------------------------------

/// A call to a void method whose value is its outs. A void call cannot be an
/// operand of a C# tuple, so the call is a statement and the outs are read
/// after it. A guarded one is a statement already.
let private isVoidOutCall (meta: DotNetMethodMetadata) : bool =
    meta.Exceptions.IsEmpty
    && (match meta.Outs with
        | Some outs -> outs.Form = OutTuple && not outs.KeepsReturn
        | None -> false)

/// A foreign call or constructor imported with `#:exceptions`. Its `Result` is
/// produced by a `try`/`catch` statement, so it needs a statement position.
let private isGuardedCall (expr: TypedExpr) : bool =
    match expr.Node with
    | TNewObject(_, _, Some meta) -> not meta.Exceptions.IsEmpty
    | TForeignStaticCall(_, _, _, Some meta)
    | TDotMethodCall(_, _, _, Some meta) -> not meta.Exceptions.IsEmpty
    | _ -> false

/// True when *this node* has no C# expression form and `generateExpr` therefore
/// has to hoist it into a preceding statement.
///
/// A node whose operands merely *contain* something statement-shaped is not
/// itself statement-shaped: those operands are hoisted individually, which keeps
/// the node an expression.
let rec isStatementShaped (expr: TypedExpr) : bool =
    match expr.Node with
    | TForeignStaticCall(_, _, _, Some meta)
    | TDotMethodCall(_, _, _, Some meta) when isVoidOutCall meta -> true
    | _ when isGuardedCall expr -> true
    | TLet _
    | TLetRec _
    | TLetTuple _
    | TLetMutable _
    | TSet _
    // A write to a record's field. Void like `set!`, and with more than one
    // field it is several statements rather than one expression anyway.
    | TRecordSet _
    // A `#:set` import. C# does have an assignment *expression*, but its value
    // is the value assigned and Bjolang says the form is void — so it is
    // emitted where `set!` is, for the reason `set!` is.
    | TDotPropertySet _
    | TForeignStaticSet _
    // A `#:event` import: the handler's delegate is made and added in
    // statements of their own.
    | TEventHandler _
    | TThrow _
    | TTryFinally _
    // Emitted as a `try`/`catch` statement assigning the `Result` to a local,
    // so that it needs no lambda (and no closure or delegate allocation).
    | TTryCatch _
    | TLoop _
    | TRecur _
    // A C# iterator is a *method*: the body has to be emitted as one, and this
    // node's value is a call to it.
    | TSeq _
    // `bjo` binds each operand to a local of its own before spawning, so that
    // the operands are evaluated here rather than in the child. Those bindings
    // need a statement position, which is what this asks for.
    | TBjo _
    // `task->event` does the same, and needs it more: its lambda is called at
    // every sync, and a `guard` may sync the same event twice. An argument
    // emitted inside the lambda would be evaluated again each time.
    | TTaskEvent _
    | TYield _
    | TYieldFrom _
    // All three are jumps or hold one, and C# has no expression that jumps.
    | TWithReturn _
    | TReturn _
    | TDefMatch _ -> true

    // A conditional stays `c ? t : f` as long as it yields a value and neither
    // arm needs statements. Hoisting out of an arm would evaluate it
    // unconditionally, so an arm that needs a statement forces the whole node
    // into an `if`. The condition is evaluated unconditionally, so whatever it
    // hoists can safely go ahead of the conditional.
    | TIf (_, t, f) -> isVoidType expr.Type || containsHoist t || containsHoist f

    // One-armed and void: there is no C# expression with that shape.
    | TWhen _ -> true

    // A `switch` expression cannot yield void, cannot contain the `continue` or
    // `goto` a jump compiles to, and gives its arms and guards no statement
    // position of their own.
    | TMatch (_, clauses) ->
        isVoidType expr.Type
        || clauses |> List.exists (fun c -> holdsComparison c.Pattern)
        || liveClauses clauses
           |> List.exists (fun c ->
               containsHoist c.Body
               || (c.Guard |> Option.map containsHoist |> Option.defaultValue false))

    | _ -> false

/// True when evaluating `expr` will hoist statements into the enclosing
/// statement position — which moves that work earlier than the expression it
/// came from.
///
/// A lambda body is a block of its own, so nothing inside one can need a
/// statement position out here.
and containsHoist (expr: TypedExpr) : bool =
    isStatementShaped expr
    // A void expression has no C# value: in a value position it is hoisted.
    || isVoidType expr.Type
    || operandsHoist expr

/// True when evaluating an operand of `expr` will hoist statements. Not `expr`
/// itself: see `containsHoist`.
and operandsHoist (expr: TypedExpr) : bool =
    match expr.Node with
       // Both open a block of their own, so nothing inside can need a statement
       // position out here.
       | TLambda _
       | TSeq _
       // A hoisted form's body is a method of its own too. See `hoistForm`.
       | THoist _ -> false
       | _ -> TypeVisitor.existsChild containsHoist expr

/// How the ambient cancellation token reaches a .NET call.
///
/// §7.2's second rule: nearly every async BCL method takes a
/// `CancellationToken` as a trailing parameter, and the emitter fills it in
/// rather than the caller. Written once here because the plain and the guarded
/// emission paths both need it and must agree.
let private ambientTokenArgument = "BjolangRuntime.AmbientCancellation()"

/// The `<...>` a generic foreign call is written with, or nothing.
///
/// Always written out when there is one, never left to C#'s own inference. The
/// call was *typed* against this instantiation during inference, and generated
/// code naming a method resolves it a second time — so spelling the arguments
/// is what keeps the second answer equal to the first, which is the same reason
/// a widened argument is emitted with its cast. It is also the only thing that
/// can make a call C# could not infer at all compile: a nullary `Empty<T>()`
/// takes its argument from the context, and the context is Bjolang's.
let private foreignTypeArguments (meta: DotNetMethodMetadata option) =
    match meta with
    | Some m when not m.TypeArguments.IsEmpty ->
        "<" + (m.TypeArguments |> List.map typeArgToString |> String.concat ", ") + ">"
    | _ -> ""

/// The binding check's mark of a resolved member, written right after the `(`
/// of its call. Empty unless `BJOLANG_CHECK_BINDING` is set; see
/// `DotNetInterop.DocId`.
let private bindMarkOf (m: System.Reflection.MethodBase option) : string =
    match m with
    | Some m when DotNetInterop.DocId.checkBinding -> $"/*@bind %s{DotNetInterop.DocId.ofMethod m}*/"
    | _ -> ""

/// The mark of a property, field or event access, written before the
/// member's name: `x./*@bind P:T.Name*/Name`.
let private memberMark (m: System.Reflection.MemberInfo option) : string =
    match m with
    | Some m when DotNetInterop.DocId.checkBinding -> $"/*@bind %s{DotNetInterop.DocId.ofMember m}*/"
    | _ -> ""

/// The mark of an indexer access, written after its `[`: the indexer
/// property the accessor belongs to.
let private indexerMark (meta: DotNetMethodMetadata) : string =
    match meta.Member with
    | Some m when DotNetInterop.DocId.checkBinding -> $"/*@bind %s{DotNetInterop.DocId.ofIndexerAccessor m}*/"
    | _ -> ""

let private bindMark (meta: DotNetMethodMetadata option) : string =
    bindMarkOf (meta |> Option.bind (fun m -> m.Member))

let private ctorMark (meta: DotNetConstructorMetadata option) : string =
    bindMarkOf (meta |> Option.bind (fun m -> m.Member |> Option.map (fun c -> c :> System.Reflection.MethodBase)))

/// The declaring type of a static call, as C# writes it: with the type
/// arguments of a generic type, as in `System.ReadOnlyMemory<byte>`.
let private staticCallTarget (clrType: string) (meta: DotNetMethodMetadata option) =
    match meta with
    | Some m when not m.DeclaringTypeArguments.IsEmpty ->
        clrTypeSpelling clrType
        + "<"
        + (m.DeclaringTypeArguments |> List.map typeArgToString |> String.concat ", ")
        + ">"
    | _ -> clrTypeSpelling clrType

/// A view met while a label was emitted.
///
/// The label carries `Name` as a `var` designation where the view stood, and
/// the test itself goes into the clause's guard — which is the only place a
/// pattern may run code. `Applied` is the step already applied to that name.
///
/// `TypeTests` is set for a fragment that holds a `(:is ...)`. Its `Inner` is
/// then emitted with each type test as a C# type pattern, which is legal there
/// because the guard is not a label C# checks for subsumption.
type ViewFragment =
    { Name: Name
      Applied: TypedExpr
      Inner: TypedPattern
      TypeTests: bool }

/// The same pattern with its binders spelled as `locals` says.
///
/// A top-level destructuring is what needs it. The designations a pattern emits
/// are C# locals, and one spelled like the module field it fills would hide
/// that field from the assignment below it.
let rec renamePatternBinders (locals: Map<Name, Name>) (pat: TypedPattern) : TypedPattern =
    let renamed name =
        Map.tryFind name locals |> Option.defaultValue name

    let node =
        match pat.Node with
        | TPIdent name -> TPIdent(renamed name)
        | TPTypeTest(clrType, binder) -> TPTypeTest(clrType, Option.map renamed binder)
        | TPAs(inner, name) -> TPAs(renamePatternBinders locals inner, renamed name)
        | _ -> (TypeVisitor.mapPatternChildrenWith id (renamePatternBinders locals) pat).Node

    { pat with Node = node }

/// The text written before and after a .NET method's call to convert its
/// answer of type `clrType` to the Bjolang value inference typed the call as.
///
/// A .NET string, or an array of them, goes through a runtime helper; see
/// `ForeignTyping.bjolangViewOf`. A span, which only a `#:copy` import lets
/// through, is copied into a new array by its own `ToArray`, in the same
/// expression, so no local ever holds the span.
let clrResultConversion (clrType: HMType) : (string * string) option =
    match clrType with
    | TCon((Name.Is TypeConstants.ClrStringName), []) -> Some("BjolangRuntime.StringFromClr(", ")")
    | TCon((Name.Is "Array"), [ TCon((Name.Is TypeConstants.ClrStringName), []) ]) -> Some("BjolangRuntime.StringsFromClr(", ")")
    | TCon(((Name.Is "System.ReadOnlySpan") | (Name.Is "System.Span")), [ _ ]) -> Some("(", ").ToArray()")
    | _ -> None

/// A pattern of one or more string literals: a `var` designation in the label,
/// and a view whose step compares the bound value with each literal.
let private generateStringTest
    (ctx: CodegenContext)
    (views: ResizeArray<ViewFragment>)
    (pat: TypedPattern)
    (values: string list)
    : unit =
    let name = freshBinding "__str"
    let at node t : TypedExpr = { Type = t; Range = pat.Range; Node = node }
    let bound = at (TIdent(name, [])) pat.Type
    let isLiteral value = at (TDotMethodCall(bound, "Equals", [ at (TString value) pat.Type ], None)) TypeConstants.boolType

    let test =
        values
        |> List.map isLiteral
        |> List.reduceBack (fun a rest -> at (TIf(a, at (TBool true) TypeConstants.boolType, rest)) TypeConstants.boolType)

    let isTrue: TypedPattern =
        { Type = TypeConstants.boolType
          Range = pat.Range
          Node = TPBool true }

    views.Add { Name = name; Applied = test; Inner = isTrue; TypeTests = false }
    append ctx $"var %s{Name.text name}"

/// Whether the case `name` of the union type `t` is `null` at run time.
let private isNullCase (registry: TraitRegistry) (t: HMType) (name: Name) : bool =
    match NumericLiteral.settled t with
    | TCon(key, _) -> nullCaseOf registry key = Some name
    | _ -> false

/// The C# property that reads field `i` (from 0) of the case `caseName` of a
/// struct union.
let private structFieldName (caseName: Name) (i: int) = $"%s{declaredTypeName caseName}_Item%d{i + 1}"

/// The tag of the case `name` of the union type `t`, if that union is a struct
/// at run time.
let private structCaseTag (registry: TraitRegistry) (t: HMType) (name: Name) : int option =
    match NumericLiteral.settled t with
    | TCon(key, _) ->
        structUnionLayout registry key
        |> Option.bind (fun layout -> layout.Cases |> List.tryFindIndex (fun (n, _) -> n = name))
    | _ -> None

/// The cases of the union `key`, in declaration order, when its case classes
/// carry their index in that order as `__Tag`.
///
/// - Every union emitted as classes has the tag: not a struct union, not one
///   with a case that is `null` at run time (`null` has no tag to read), and
///   not a built-in union, whose classes the runtime declares.
/// - `generateMatch` switches on the tag for a union of
///   `taggedMatchMinCases` cases or more.
let private taggedUnionCases (registry: TraitRegistry) (key: Name) : Name list option =
    match Name.text key with
    | "Option"
    | "Result"
    | "Syntax"
    | "CancelReason"
    | "List" -> None
    | _ ->
        match Map.tryFind key registry.Unions with
        | Some(_, cases) when (structUnionLayout registry key).IsNone && (nullCaseOf registry key).IsNone ->
            Some(cases |> List.map fst)
        | _ -> None

/// The fewest cases a union has for `generateMatch` to switch on the tag.
///
/// A switch on the tag costs a virtual call and a jump table whatever the
/// number of cases. A switch on the type tests the cases in turn, and each
/// test is a call to a runtime helper in ReadyToRun and Tier0 code.
let private taggedMatchMinCases = 4

/// The C# type of a union case, as a pattern on `pat`'s type names it.
///
/// Cons and Nil are builtins backed by SchemeList.Cons<T> and SchemeList.Nil<T>,
/// not cases of a declared union, so they are spelled apart.
let private caseTypeString (ctx: CodegenContext) (pat: TypedPattern) (name: Name) : string =
    match name with
    | Name.Is "Cons" -> $"SchemeList.Cons<%s{elementTypeString pat.Type}>"
    | Name.Is "Nil" -> $"SchemeList.Nil<%s{elementTypeString pat.Type}>"
    | _ ->
        match Map.tryFind name ctx.UnionCases with
        | Some info -> $"{getUnionTypeString pat.Type info.ParentTypeName}.{declaredTypeName name}"
        | None -> $"{typeToString pat.Type}.{declaredTypeName name}"

/// The case `e` is when `e` is a union case without fields, used as a value.
///
/// - `None`, a case of a struct union, a case that is `null` at run time, and
///   a case of a declared union.
/// - Not `Nil`, which lists compare through their own `Eq`.
/// - Not a case that takes fields: used as a value, that has a function type.
let private nullaryCaseOf (ctx: CodegenContext) (e: TypedExpr) : Name option =
    let t = NumericLiteral.settled e.Type

    match e.Node, t with
    | _, TFun _ -> None
    | TIdent((Name.Is "Nil"), _), _ -> None
    | TIdent((Name.Is "None") as name, _), _ -> Some name
    | TIdent(name, _), _ when (structCaseTag ctx.Registry t name).IsSome || isNullCase ctx.Registry t name -> Some name
    | TIdent(name, _), _ when Map.containsKey name ctx.UnionCases -> Some name
    | _ -> None

/// Whether a `(:is ...)` stands anywhere in the pattern.
let rec private holdsTypeTest (pat: TypedPattern) : bool =
    match pat.Node with
    | TPTypeTest _ -> true
    | _ ->
        let mutable found = false

        pat
        |> TypeVisitor.mapPatternChildrenWith
            id
            (fun child ->
                found <- found || holdsTypeTest child
                child)
        |> ignore

        found

/// The binding check's mark for the member `identity` names: `field name
/// Type` or `property name Type`, the member of that kind declared on `Type`.
/// Empty unless `BJOLANG_CHECK_BINDING=1`.
let private dataMark (identity: string) : string =
    if DotNetInterop.DocId.checkBinding then $"/*@bind %s{identity}*/" else ""

/// The binding check's mark for what a pattern reads, written after the `:`
/// of a property subpattern or the `(` of a positional one:
/// - `field name Type` or `property name Type`, the member of that kind
///   declared on `Type`;
/// - `member Deconstruct Type` for a positional pattern; `none` where there is
///   no `Deconstruct`, as for a tuple.
/// - Its text starts `pattern `, which the bindings log keeps: what a pattern
///   reads depends on how C# lowers it, so those lines are told apart.
/// Empty unless `BJOLANG_CHECK_BINDING=1`.
let private patternMark (identity: string) : string =
    if DotNetInterop.DocId.checkBinding then $"/*@bind pattern %s{identity}*/" else ""

/// `patternMark` for the member `memberText` (`field Value`) of the type of
/// `pat`, the scrutinee of a property pattern.
let private scrutineeMark (pat: TypedPattern) (memberText: string) : string =
    if DotNetInterop.DocId.checkBinding then
        patternMark $"%s{memberText} %s{markedType (typeToString (eraseNewtypes pat.Type))}"
    else
        ""

/// The binding check's mark for `Unsafe.As<T>(object)` at `typeText`, which
/// reads a reference as `T` without a type test.
let private unsafeAsMark (typeText: string) : string =
    if DotNetInterop.DocId.checkBinding then
        let method =
            typeof<System.Runtime.CompilerServices.Unsafe>.GetMethods()
            |> Array.find (fun m -> m.Name = "As" && m.GetGenericArguments().Length = 1)

        $"/*@bind pattern %s{DotNetInterop.DocId.ofMethod method}|%s{markedType typeText}*/"
    else
        ""

/// The member a `BjoChar` pattern reads its code point from.
let private charValue = "property Value Bjolang.Runtime.BjoChar"

/// Translates a typed pattern into C# pattern syntax.
///
/// Every view in the pattern is appended to `views` and stands in the label as
/// a designation. The caller emits the fragments as a guard; both callers are
/// clause emitters, and a clause is the only place a pattern is written.
///
/// A `(:is ...)` is a view too, unless `typeTests` is set. `Exhaustiveness`
/// counts a type test as covering nothing, but C# knows the class hierarchy and
/// refuses a label that an earlier type pattern covers (CS8120). In the guard,
/// C# proves nothing, so the two checks agree. An `(or ...)` that holds a type
/// test goes to the guard whole, because C# allows no designation inside an
/// `or` pattern.
let rec private generatePatternIn
    (typeTests: bool)
    (ctx: CodegenContext)
    (views: ResizeArray<ViewFragment>)
    (pat: TypedPattern)
    : unit =
    let generatePattern ctx pat = generatePatternIn typeTests ctx views pat

    let toGuard () =
        let name = freshBinding "__is"

        let bound: TypedExpr =
            { Type = pat.Type
              Range = pat.Range
              Node = TIdent(name, []) }

        views.Add { Name = name; Applied = bound; Inner = pat; TypeTests = true }
        append ctx $"var %s{Name.text name}"

    match pat.Node with
    | TPTypeTest _
    | TPOr _ when not typeTests && holdsTypeTest pat -> toGuard ()
    | TPWildcard -> append ctx "_"
    | TPIdent name -> append ctx $"var {sanitizeName name}"
    // A constant pattern, spelled for the scrutinee's type like any other
    // literal. `((byte)21)` is still a constant expression, which is all a
    // `case` label asks of it.
    | TPInt value -> append ctx (numericLiteral pat.Range pat.Type value)
    // A string is a struct, and C# has no constant of one, so the literal is
    // tested as a view is: the label binds the value and the guard compares it
    // with the hoisted literal. Alternatives of string literals share one
    // binding, since C# allows no designation inside an `or` pattern.
    | TPString value -> generateStringTest ctx views pat [ value ]
    | TPOr alts when alts |> List.forall (fun a -> match a.Node with TPString _ -> true | _ -> false) ->
        let values = alts |> List.map (fun a -> match a.Node with TPString v -> v | _ -> "")
        generateStringTest ctx views pat values
    // A property pattern rather than a constant: `BjoChar` is a record struct,
    // and C# has no literal syntax for one.
    | TPChar c -> append ctx $"Bjolang.Runtime.BjoChar {{ Value:%s{patternMark charValue} %d{c} }}"
    | TPBool b -> append ctx (if b then "true" else "false")
    // C#'s own or-pattern. Only reached where the alternatives share one
    // pattern position — a switch *expression* arm; a switch statement gives
    // them a label each instead, which is what makes a jump table.
    //
    // Parenthesised, as `and` is: C#'s `and` binds tighter than its `or`, so
    // `(and (or 1 2) x)` emitted bare would read as `1 or (2 and var x)`.
    | TPOr alts ->
        append ctx "("

        alts
        |> List.iteri (fun i alt ->
            if i > 0 then append ctx " or "
            generatePattern ctx alt)

        append ctx ")"

    // C#'s own and-pattern. A view inside one appends its designation to the
    // label and its test to the guard exactly as anywhere else, so several
    // views under an `and` come out as one `&&` chain and a later step is not
    // run when an earlier one fails.
    | TPAnd alts ->
        append ctx "("

        alts
        |> List.iteri (fun i alt ->
            if i > 0 then append ctx " and "
            generatePattern ctx alt)

        append ctx ")"
    // C#'s relational patterns, joined with `and`. A char is a `BjoChar`
    // record struct, so its comparison is on the property that holds the
    // code point, as its literal pattern is.
    // A `double` or a `decimal` is tested as a string literal is: the label
    // binds the value and a guard compares it. C# then proves nothing about
    // the ranges, which is what `Exhaustiveness` assumes of them: it does not
    // model NaN or the ends of a real range, so it counts such a comparison as
    // covering nothing.
    | TPCompare bounds when (NumericLiteral.integerRange pat.Type).IsNone
                            && NumericLiteral.settled pat.Type <> TypeConstants.charType ->
        let name = freshBinding "__cmp"
        let at node t : TypedExpr = { Type = t; Range = pat.Range; Node = node }
        let bool = TypeConstants.boolType
        let value = at (TIdent(name, [])) pat.Type

        let compare (op: string, b: TypedPattern) =
            let literal =
                match b.Node with
                | TPInt digits -> at (TInt digits) b.Type
                | _ -> failwith "Internal error: a comparison bound of a real number is not a number literal"

            let operator = at (TIdent(Name.ofString op, [])) (TFun([ pat.Type; pat.Type ], bool, ESync))
            at (TApply(operator, [ value; literal ], [])) bool

        let test =
            bounds
            |> List.map compare
            |> List.reduceBack (fun a rest -> at (TIf(a, rest, at (TBool false) bool)) bool)

        let isTrue: TypedPattern = { Type = bool; Range = pat.Range; Node = TPBool true }

        views.Add { Name = name; Applied = test; Inner = isTrue; TypeTests = false }
        append ctx $"var %s{Name.text name}"
    | TPCompare bounds ->
        let isChar =
            bounds
            |> List.forall (fun (_, b) ->
                match b.Node with
                | TPChar _ -> true
                | _ -> false)

        let bound (b: TypedPattern) =
            match b.Node with
            | TPChar c -> string c
            | TPInt value -> numericLiteral b.Range b.Type value
            | _ -> failwith "Internal error: a comparison bound is not a literal"

        let tests = bounds |> List.map (fun (op, b) -> $"%s{op} %s{bound b}") |> String.concat " and "

        if isChar then append ctx $"Bjolang.Runtime.BjoChar {{ Value:%s{patternMark charValue} %s{tests} }}"
        else append ctx $"(%s{tests})"
    | TPKeyword k ->
        let mark = patternMark "property Name BjolangRuntime.Keyword"
        append ctx $"BjolangRuntime.Keyword {{ Name:%s{mark} \"{escapeStringLiteral (Name.text k)}\" }}"
    | TPSymbol s ->
        let mark = patternMark "property Name BjolangRuntime.Symbol"
        append ctx $"BjolangRuntime.Symbol {{ Name:%s{mark} \"{escapeStringLiteral (Name.text s)}\" }}"
    // `Option` is the runtime's `Option<T>` struct — a flag and a value rather
    // than a pair of subclasses — so its constructors match as property
    // patterns. The type is left off: the scrutinee already has it, and a type
    // pattern naming a struct's own type reads as a tautology.
    | TPConstruct ((Name.Is "None"), _) -> append ctx ("{ Tag:" + scrutineeMark pat "property Tag" + " 0 }")
    | TPConstruct ((Name.Is "Some"), [ inner ]) ->
        append ctx ("{ Tag:" + scrutineeMark pat "property Tag" + " 1, Value:" + scrutineeMark pat "field Value" + " ")
        generatePattern ctx inner
        append ctx " }"

    // The built-in `Result` is a struct carrying a tag and both payloads, so its
    // constructors match as property patterns exactly as `Option`'s do. Guarded
    // on the case *not* being a declared one: a module with a `Result` union of
    // its own matches it as the ordinary union it is.
    | TPConstruct (((Name.Is "Ok") | (Name.Is "Err")) as name, args) when not (Map.containsKey name ctx.UnionCases) ->
        let tag, field = if Name.text name = "Ok" then 1, "OkValue" else 0, "ErrValue"

        let tagMark = scrutineeMark pat "property Tag"

        match args with
        | [ inner ] ->
            let fieldMark = scrutineeMark pat ("field " + field)
            append ctx $"{{ Tag:%s{tagMark} {tag}, {field}:%s{fieldMark} "
            generatePattern ctx inner
            append ctx " }"
        | _ -> append ctx $"{{ Tag:%s{tagMark} {tag} }}"

    // A .NET type test compiles to the C# type pattern it is: the name, and a
    // designation when the source asked for one.
    | TPTypeTest (clrName, binder) ->
        append ctx clrName

        match binder with
        | Some n -> append ctx $" %s{sanitizeName n}"
        | None -> ()

    // A property pattern over the fields that are matched. The type is left
    // off, as for `Option`: the scrutinee already has it, and leaving it off
    // means a generic record needs no type arguments spelled.
    | TPRecord (recordName, fields) ->
        let mutableFields = Traits.mutableFieldsOf ctx.Registry recordName

        let matched =
            fields
            |> List.filter (fun (_, p) ->
                match p.Node with
                | TPWildcard -> false
                | _ -> true)
        append ctx "{ "

        matched
        |> List.iteri (fun i (field, p) ->
            if i > 0 then append ctx ", "
            let kind = if List.contains field mutableFields then "field" else "property"
            let mark = scrutineeMark pat (kind + " " + sanitizeName field)
            append ctx $"%s{sanitizeName field}:%s{mark} "
            generatePattern ctx p)

        append ctx " }"

    // A case of a struct union is its tag and the fields that are matched.
    | TPConstruct (name, args) when (structCaseTag ctx.Registry pat.Type name).IsSome ->
        let tagMark = scrutineeMark pat "field Tag"
        append ctx $"{{ Tag:%s{tagMark} %d{(structCaseTag ctx.Registry pat.Type name).Value}"

        for i, argPat in List.indexed args do
            if argPat.Node <> TPWildcard then
                let mark = scrutineeMark pat ("property " + structFieldName name i)
                append ctx $", %s{structFieldName name i}:%s{mark} "
                generatePattern ctx argPat

        append ctx " }"
    // The case that is `null` at run time has no class to test for.
    | TPConstruct (name, []) when isNullCase ctx.Registry pat.Type name -> append ctx "null"
    | TPConstruct (name, args) ->
        append ctx (caseTypeString ctx pat name)
        // A positional record with an empty parameter list gets no Deconstruct
        // method, so nullary cases must be emitted as a bare type pattern.
        if not args.IsEmpty then
            append ctx "("
            // The runtime's `Cons` inherits its `Deconstruct` from `SchemeList`.
            let owner =
                match caseTypeString ctx pat name with
                | case when case.StartsWith "SchemeList.Cons<" -> "SchemeList.SchemeList<" + case.Substring 16
                | case -> case

            append ctx (patternMark $"member Deconstruct %s{markedType owner}")
            for i, argPat in List.indexed args do
                if i > 0 then append ctx ", "
                generatePattern ctx argPat
            append ctx ")"
    | TPList (items, tailOpt) ->
        // Lists are backed by SchemeList.SchemeList<T>. Desugar into nested
        // type patterns against the runtime Cons<T>/Nil<T> classes.
        let elemTypeStr = elementTypeString pat.Type
        let listTypeStr = typeToString pat.Type
        let rec desugar elements =
            match elements with
            | [] ->
                match tailOpt with
                | Some t -> generatePattern ctx t
                | None -> append ctx $"SchemeList.Nil<%s{elemTypeStr}>"
            | head :: rest ->
                append ctx $"SchemeList.Cons<%s{elemTypeStr}>("
                append ctx (patternMark $"member Deconstruct SchemeList.SchemeList<%s{markedType elemTypeStr}>")
                generatePattern ctx head
                append ctx ", "
                desugar rest
                append ctx ")"
        desugar items
    // Both are countable, indexable and sliceable, so C# list patterns apply
    // directly. A rest pattern becomes a slice pattern: `Slice()` hands one
    // back as an `RrbList<T>` for a Vec, and the compiler calls
    // `RuntimeHelpers.GetSubArray` for an array.
    | TPVec (items, tailOpt)
    | TPArray (items, tailOpt) ->
        append ctx "["

        match pat.Node with
        | TPVec _ -> append ctx (scrutineeMark pat "property Count")
        | _ -> append ctx (patternMark "property Length System.Array")

        for i, item in List.indexed items do
            if i > 0 then append ctx ", "
            generatePattern ctx item
        match tailOpt with
        | Some t ->
            if not items.IsEmpty then append ctx ", "
            append ctx ".. "
            generatePattern ctx t
        | None -> ()
        append ctx "]"
    | TPTuple items ->
        let opening, closing = CSharpTuple.patternDelimiters (items |> List.map (fun p -> elementTypeToString p.Type))
        append ctx opening
        if opening = "(" then append ctx (patternMark "none")
        for i, item in List.indexed items do
            if i > 0 then append ctx ", "
            generatePattern ctx item
        append ctx closing
    | TPAs _ ->
        failwithf $"'as' patterns have no C# equivalent (line %d{pat.Range.Start.Line})"

    // A view. The label binds the value under a name of its own and the test
    // moves to the guard, where C# allows a call — so a clause without a view
    // keeps its constant label and its place in the jump table.
    //
    // A step that is a one-parameter lambda is applied here rather than called:
    // the argument is a name, so substituting it into the body is the same
    // value and leaves a direct call where a closure would have been. That is
    // what makes the `&` form cost nothing.
    | TPApp(step, inner) ->
        let name = freshBinding "__view"

        let argument: TypedExpr =
            { Type = pat.Type
              Range = pat.Range
              Node = TIdent(name, []) }

        let applied: TypedExpr =
            match step.Node with
            | TLambda([ param ], body) -> AlphaRename.renameExpr (Map.ofList [ param, name ]) body
            | _ ->
                { Type = inner.Type
                  Range = pat.Range
                  Node = TApply(step, [ argument ], []) }

        views.Add { Name = name; Applied = applied; Inner = inner; TypeTests = false }
        append ctx $"var %s{Name.text name}"

/// A pattern in a label, with its views and type tests left to the guard.
let generatePattern (ctx: CodegenContext) (views: ResizeArray<ViewFragment>) (pat: TypedPattern) : unit =
    generatePatternIn false ctx views pat

/// A view's inner pattern, as the guard tests it.
let private generateViewInner (ctx: CodegenContext) (views: ResizeArray<ViewFragment>) (view: ViewFragment) : unit =
    generatePatternIn view.TypeTests ctx views view.Inner

// ---------------------------------------------------------------------------
// Operators
// ---------------------------------------------------------------------------

/// The binary operators that yield a value, as Bjolang name -> C# spelling.
///
/// The comparisons are not here: they yield `bool`, so `castPromoted` below has
/// nothing to undo for them.
let private infixOperators =
    [ "+", "+"
      "-", "-"
      "*", "*"
      "/", "/"
      "%", "%"
      "bitwise-and", "&"
      "bitwise-ior", "|"
      "bitwise-xor", "^"
      // `and` and `or` of two cheap, pure booleans: see `Simplify`.
      Name.text Simplify.strictAnd, "&"
      Name.text Simplify.strictOr, "|"
      "shift-left", "<<"
      "shift-right", ">>"
      "shift-right-logical", ">>>" ]
    |> List.map (fun (name, op) -> Name.ofString name, op)
    |> Map.ofList

/// A piece of a builtin's inline C# form. See `inlineBuiltins`.
type private InlinePart =
    | Literal of string
    | Operand of int
    /// The element type of the call's result: `E` in `(List E)`.
    | ResultElement

/// Builtins whose call is written as the C# expression that the runtime
/// wrapper stands for, not as a call to the wrapper.
///
/// A wrapper such as `listsubhead<T>` is a generic method that forwards to
/// another generic method. In concrete code the JIT inlines the chain and the
/// wrapper costs nothing. In shared generic code, which is a generic function
/// used at a reference type, each generic method in the chain must look up its
/// exact type at run time. Each level of wrapping thus adds dependent loads to
/// each call and allocation. A member of a generic class, such as
/// `SchemeList<T>.Car`, needs no lookup.
///
/// In a template, `$0`, `$1`, … are the operands and `$E` is the element type
/// of the result. Each operand occurs exactly once and in order, so the
/// expression evaluates the operands as the call would. A builtin used as a
/// value, not called, still goes through its wrapper.
let private inlineBuiltins: Map<string, InlinePart list> =
    let parse (name: string) (template: string) =
        let parts = ResizeArray<InlinePart>()
        let text = StringBuilder()
        let flush () =
            if text.Length > 0 then
                parts.Add(Literal(text.ToString()))
                text.Clear() |> ignore
        let mutable i = 0
        while i < template.Length do
            if template[i] = '$' && i + 1 < template.Length && template[i + 1] = 'E' then
                flush ()
                parts.Add ResultElement
                i <- i + 2
            elif template[i] = '$' && i + 1 < template.Length && Char.IsDigit template[i + 1] then
                flush ()
                parts.Add(Operand(int template[i + 1] - int '0'))
                i <- i + 2
            else
                text.Append(template[i]) |> ignore
                i <- i + 1
        flush ()
        let operands = parts |> Seq.choose (function Operand n -> Some n | _ -> None) |> List.ofSeq
        if operands <> [ 0 .. operands.Length - 1 ] then
            failwith $"internal error: the inline form of '%s{name}' must use each operand once, in order"
        name, List.ofSeq parts

    let cons = "((SchemeList.SchemeList<$E>)new SchemeList.Cons<$E>($0, $1))"
    let nil = "SchemeList.SchemeList<$E>.Empty"

    Map [ parse "Cons" cons
          parse "cons" cons
          parse "Nil" nil
          parse "list-empty" nil
          parse "list-head" "$0.Car"
          parse "list-tail" "$0.Cdr"
          parse "list-empty?" "$0.IsEmpty"
          parse "list-length" "$0.Length"
          parse "list-reverse" "$0.Reverse()"
          parse "list-ref" "$0[$1]"
          parse "listbuilder-length" "$0.Count"
          parse "array-ref" "$0[$1]"
          parse "array-length" "$0.Length"
          // Without `#:fill`: the call has keyword arguments otherwise, and
          // stays the wrapper's. See `inlineBuiltinFor` for an element that
          // is an array.
          parse "make-array" "new $E[$0]"
          parse "vec-ref" "$0[$1]"
          parse "vec-length" "$0.Count"
          parse "vec-empty?" "($0.Count == 0)"
          parse "vecbuilder-length" "$0.Count" ]

/// The runtime builtin that `name` calls, or None when it names something
/// else. A module binding with the name of a builtin is in `GlobalBindings`
/// under its module, and a local binding with the name of a builtin has been
/// renamed by `AlphaRename`.
let private builtinNamed (ctx: CodegenContext) (name: Name) : string option =
    match Map.tryFind name ctx.GlobalBindings with
    | Some("", member') -> Some(Name.text member')
    | Some _ -> None
    | None -> if Set.contains name Prelude.builtinNames then Some(Name.text name) else None

/// The branches of a `choose` call with two or three of them: its one
/// argument is the rest array, written out.
let private smallChoice (args: TypedExpr list) : TypedExpr list option =
    match args with
    | [ { Node = TArrayMake items } ] when items.Length = 2 || items.Length = 3 -> Some items
    | _ -> None

/// `a` in `(Event a)`.
let rec private eventElement (t: HMType) : HMType option =
    match t with
    | TCon(_, [ element ]) -> Some element
    | TMeta { Value = Some inner } -> eventElement inner
    | _ -> None

/// The `choose` of two to four `wrap`s that is the whole argument of a `sync`:
/// each branch's event and function, the element type of each event, and the
/// element type of the `choose`. None when a branch is not a `wrap`.
let private wrapChoice (ctx: CodegenContext) (args: TypedExpr list) : ((TypedExpr * TypedExpr) list * HMType list * HMType) option =
    match args with
    | [ { Node = TApply({ Node = TIdent(choose, _) }, [ { Node = TArrayMake items } ], []) } as chosen ] when
        builtinNamed ctx choose = Some "choose" && items.Length >= 2 && items.Length <= 4
        ->
        let branch (item: TypedExpr) =
            match item.Node with
            | TApply({ Node = TIdent(wrap, _) }, [ ev; f ], []) when builtinNamed ctx wrap = Some "wrap" ->
                eventElement ev.Type |> Option.map (fun element -> (ev, f), element)
            | _ -> None

        let branches = List.map branch items

        match List.forall Option.isSome branches, eventElement chosen.Type with
        | true, Some result ->
            let found = List.choose id branches
            Some(List.map fst found, List.map snd found, result)
        | _ -> None
    | _ -> None

/// The `chan-send` call that is the whole argument of a `sync`: its callee,
/// the channel and the value.
let private directSend (ctx: CodegenContext) (args: TypedExpr list) : (TypedExpr * TypedExpr * TypedExpr) option =
    match args with
    | [ { Node = TApply({ Node = TIdent(send, _) } as callee, [ ch; value ], []) } ] when
        builtinNamed ctx send = Some "chan-send"
        ->
        Some(callee, ch, value)
    | _ -> None

/// Whether C# reads this as a constant expression. It evaluates one while it
/// compiles, and checks it for overflow although the program runs unchecked:
/// `(* 2147483647 2)` wraps at run time and was CS0220. So arithmetic on
/// constants is emitted inside `unchecked(...)`, and means what it would mean
/// on variables.
let rec private isCsConstant (e: TypedExpr) =
    match e.Node with
    | TInt _ -> true
    | TCast(inner, _) -> isCsConstant inner
    | TApply({ Node = TIdent(name, _) }, args, []) ->
        (Map.containsKey name infixOperators || Name.text name = "negate" || Name.text name = "bitwise-not")
        && List.forall isCsConstant args
    | _ -> false

/// An integer literal that is zero. C# refuses to divide a constant by one
/// even inside `unchecked` (CS0020), so Bjolang says so first; a variable
/// divided by zero throws when it runs, as it would anywhere.
let private isZeroLiteral (e: TypedExpr) =
    match e.Node with
    | TInt text ->
        let d = (NumericLiteral.digits text).TrimStart('-').ToLowerInvariant()
        let d = if d.StartsWith "0x" || d.StartsWith "0b" then d.Substring 2 else d
        d.Length > 0 && Seq.forall (fun c -> c = '0') d
    | _ -> false

/// The size in bytes of a lane of type `t`, for the types that a vector loop
/// supports. All lanes of one loop have the same size, so that each vector has
/// the same number of lanes.
let private laneWidth (t: HMType) : int option =
    match NumericLiteral.settled t with
    | TCon(((Name.Is TypeConstants.DoubleName) | (Name.Is TypeConstants.Int64Name)), []) -> Some 8
    | TCon(((Name.Is TypeConstants.SingleName) | (Name.Is TypeConstants.Int32Name)), []) -> Some 4
    | _ -> None

let private isFloating (t: HMType) =
    match NumericLiteral.settled t with
    | TCon(((Name.Is TypeConstants.DoubleName) | (Name.Is TypeConstants.SingleName)), []) -> true
    | _ -> false

let private sameType (a: HMType) (b: HMType) =
    NumericLiteral.settled a = NumericLiteral.settled b

/// The element type of an array type.
let private arrayElement (t: HMType) : HMType option =
    match NumericLiteral.settled t with
    | TCon((Name.Is "Array"), [ e ]) -> Some(NumericLiteral.settled e)
    | _ -> None

/// `a` in `(Option a)`.
let private optionValue (t: HMType) : HMType option =
    match NumericLiteral.settled t with
    | TCon((Name.Is "Option"), [ e ]) -> Some(NumericLiteral.settled e)
    | _ -> None

/// The associated type `name` of the implementation of `traitName` for `t`,
/// such as the `%value` of a `Contiguous` driver.
let private associatedType (ctx: CodegenContext) (traitName: string) (name: string) (t: HMType) : HMType option =
    let t = Unification.prune ctx.Registry t
    [ Name.ofString name; Name.ofString("%" + name) ]
    |> List.tryPick (fun n ->
        try
            match Unification.associatedTypeAt ctx.Registry (Name.ofString traitName) n t with
            | Unification.Resolved r -> Some(NumericLiteral.settled (Unification.prune ctx.Registry r))
            | _ -> None
        with _ ->
            None)

/// Whether a mask is all lanes.
let rec private isAllMask (m: VectorMask) =
    match m with
    | MAll -> true
    | MAnd(a, b) -> isAllMask a && isAllMask b
    | _ -> false

/// `a` and `b`, with no `MAnd` for a mask that is all lanes.
let private andMask (a: VectorMask) (b: VectorMask) =
    if isAllMask a then b
    elif isAllMask b then a
    else MAnd(a, b)

/// What a name in the body of a vector loop stands for.
type private Lane =
    /// A vector of values of the type.
    | Plain of VectorExpr * HMType
    /// A vector of Options: the values, the lanes that are Some, and the type
    /// of a value. The values in the lanes that are None are unspecified.
    | Optional of VectorExpr * VectorMask * HMType
    /// A cursor, by its slot.
    | Index of Name

/// The vector loop that a flat loop member is, or None.
///
/// The member must be the lowered form of a loop whose drivers walk an int
/// cursor that steps by 1: a `range`, an `Array`, or a type that implements
/// `Contiguous` (see `VectorMarks`). Its test is `cursor >= limit` for each
/// cursor, joined by `or`. Its body binds names with `let`, and puts the
/// values in one `(array-set! out i x)`, with `i` a cursor, or in one step of
/// a `BlockCollector`, or in accumulators that count or sum integers. Then it
/// jumps back with each cursor plus 1.
///
/// Before the accumulators, a `:when` and a `:when-let` leave out elements:
/// they are a match on Options, or an `if`, whose other arm jumps back with
/// the accumulators as they were. They make a mask of the lanes that the
/// accumulators take. A test is a comparison of lanes, joined by `and`, `or`
/// and `not`.
///
/// The values may read arrays at a cursor, use names and literals that the
/// loop does not change, and apply `+`, `-`, `*`, and `/` on floating types.
/// A cast from `long` to `double` or from `int` to `float` is permitted.
/// Integer division is not, because it can throw. A value may be an Option:
/// `Some`, `None`, and a `match` whose arm for Some values gives an Option and
/// whose other arm gives None. The lanes that are None are then a mask.
///
/// Each element is written from elements at the same position only. Thus the
/// vector loop gives the same result as the scalar loop, also when `out` is
/// one of the arrays that are read.
let private vectorLoopOf
    (ctx: CodegenContext)
    (evidence: string -> TypedExpr -> TypedExpr option)
    (member_: TLoopMember)
    : VectorLoop option =
    let slots = member_.Slots |> List.map fst
    let slotTypes = Map.ofList member_.Slots
    let isSlot n = Map.containsKey n slotTypes
    let intSlot n =
        Map.tryFind n slotTypes |> Option.exists (fun t -> sameType t TypeConstants.intType)
    let builtin (f: TypedExpr) (name: string) =
        match f.Node with
        | TIdent(n, _) -> builtinNamed ctx n = Some name
        | _ -> false

    // The tests that end the loop: `cursor >= limit`, joined by `or`.
    let rec tests (e: TypedExpr) : (Name * TypedExpr) list option =
        match e.Node with
        | TIf(a, { Node = TBool true }, b) -> Option.map2 (@) (tests a) (tests b)
        | TApply({ Node = TIdent(op, _) }, [ a; b ], []) when op = Simplify.strictOr ->
            Option.map2 (@) (tests a) (tests b)
        | TApply({ Node = TIdent((Name.Is ">="), _) } as f, [ { Node = TIdent(cur, []) }; limit ], []) when
            intSlot cur && builtin f ">="
            ->
            Some [ cur, limit ]
        | _ -> None

    let ends, rest =
        match member_.Locals = slots, member_.Body.Node with
        | true, TIf(condition, _, rest) ->
            match tests condition with
            | Some ends -> ends, Some rest
            | None -> [], None
        | _ -> [], None
    let cursorSet = ends |> List.map fst |> Set.ofList
    let isCursor n = Set.contains n cursorSet

    let drivers = ResizeArray<VectorDriver>()
    let arrays = ResizeArray<TypedExpr * Name>()
    let reductions = ResizeArray<Name * VectorReduction * VectorMask>()
    let mutable sink: VectorStore option = None
    let driverOf cur = drivers |> Seq.tryFindIndex (fun d -> d.Cursor = cur)

    // A name or a literal that the loop does not change. The body assigns no
    // name, so a name that it does not bind keeps its value.
    // The names that the body binds. A name the body binds has a value for
    // each element, also one that is not a lane, such as an accumulator's
    // new value.
    let bound = System.Collections.Generic.HashSet<Name>()
    let invariant (env: Map<Name, Lane>) (e: TypedExpr) =
        match e.Node with
        | TInt _ -> true
        | TIdent(n, []) ->
            not (isSlot n) && not (Map.containsKey n env) && not (bound.Contains n) && builtinNamed ctx n = None
        | _ -> false

    let cursorOf (env: Map<Name, Lane>) (e: TypedExpr) =
        match e.Node with
        | TIdent(n, []) when isCursor n -> Some n
        | TIdent(n, []) ->
            match Map.tryFind n env with
            | Some(Index cur) -> Some cur
            | _ -> None
        | _ -> None

    let somePattern (p: TypedPattern) : Name option option =
        match p.Node with
        | TPConstruct((Name.Is "Some"), [ { Node = TPIdent x } ]) -> Some(Some x)
        | TPConstruct((Name.Is "Some"), [ { Node = TPWildcard } ]) -> Some None
        | _ -> None

    let rec lane (env: Map<Name, Lane>) (e: TypedExpr) : Lane option =
        let t = NumericLiteral.settled e.Type
        match e.Node with
        | TIdent(n, []) when Map.containsKey n env ->
            match env[n] with
            | Index cur -> Some(Plain(VIndex cur, TypeConstants.intType))
            | l -> Some l
        // The cursor itself, read where `Simplify` has removed the local that
        // was a copy of it: the same lane as that local.
        | TIdent(n, []) when isCursor n -> Some(Plain(VIndex n, TypeConstants.intType))
        | TIdent((Name.Is "None"), _) ->
            optionValue t
            |> Option.map (fun v -> Optional(VSplat { e with Type = v; Node = TInt "0" }, MNone, v))
        | (TIdent _ | TInt _) when invariant env e && (laneWidth t).IsSome -> Some(Plain(VSplat e, t))
        | TApply(f, [ arr; index ], []) when builtin f "array-ref" && invariant env arr ->
            match cursorOf env index, arrayElement arr.Type with
            | Some cur, Some element when (laneWidth element).IsSome ->
                arrays.Add(arr, cur)
                Some(Plain(VLoad(arr, cur), element))
            | _ -> None
        | TApply({ Node = TIdent((Name.Is "Some"), _) }, [ x ], []) ->
            match lane env x with
            | Some(Plain(v, vt)) -> Some(Optional(v, MAll, vt))
            | _ -> None
        | TApply({ Node = TIdent(op, _) }, [ a; b ], []) when
            (Name.text op = "+" || Name.text op = "-" || Name.text op = "*" || (Name.text op = "/" && isFloating t))
            && builtinNamed ctx op = Some(Name.text op)
            && sameType a.Type t && sameType b.Type t
            ->
            match lane env a, lane env b with
            | Some(Plain(va, _)), Some(Plain(vb, _)) -> Some(Plain(VBinary(Name.text op, va, vb), t))
            | _ -> None
        | TCast(inner, target) ->
            let source = NumericLiteral.settled inner.Type
            let target = NumericLiteral.settled target
            let converted f =
                match lane env inner with
                | Some(Plain(v, _)) -> Some(Plain(f v, target))
                | _ -> None
            if sameType source target then lane env inner
            elif target = TypeConstants.doubleType && source = TypeConstants.longType then
                converted (fun v -> VConvert("ConvertToDouble", v))
            elif target = TypeConstants.singleType && source = TypeConstants.intType then
                converted (fun v -> VConvert("ConvertToSingle", v))
            else None
        | TMatch(scrutinee, clauses) ->
            let isNoneArm (c: TMatchClause) =
                match lane env c.Body with
                | Some(Optional(_, MNone, _)) -> true
                | _ -> false
            match someArm env scrutinee clauses isNoneArm with
            | Some(env', masks, body) ->
                match lane env' body with
                | Some(Optional(bv, bm, bt)) -> Some(Optional(bv, List.fold (fun a m -> MAnd(a, m)) bm masks, bt))
                | _ -> None
            | None -> None
        | _ -> None

    // A match on Options with an arm for Some values and an other arm that
    // `isOther` accepts: the names that the Some arm binds, the lanes that
    // are Some, and the body of the Some arm.
    and someArm
        (env: Map<Name, Lane>)
        (scrutinee: TypedExpr)
        (clauses: TMatchClause list)
        (isOther: TMatchClause -> bool)
        : (Map<Name, Lane> * VectorMask list * TypedExpr) option =
        let other (c: TMatchClause) =
            c.Guard.IsNone
            && (match c.Pattern.Node with
                | TPWildcard
                | TPConstruct((Name.Is "None"), []) -> true
                | _ -> false)
            && isOther c
        let scrutinees, patternsOf =
            match scrutinee.Node with
            | TTupleMake items ->
                items,
                (fun (p: TypedPattern) ->
                    match p.Node with
                    | TPTuple ps when ps.Length = items.Length -> Some ps
                    | _ -> None)
            | _ -> [ scrutinee ], (fun p -> Some [ p ])
        let optionals =
            scrutinees
            |> List.map (fun s ->
                match lane env s with
                | Some(Optional(v, m, vt)) -> Some(v, m, vt)
                | _ -> None)
        let arms =
            match clauses with
            | [ a; b ] when other b -> Some a
            // A wildcard first would match each value, so only a None
            // pattern may come before the Some arm.
            | [ a; b ] when other a && (match a.Pattern.Node with
                                        | TPConstruct((Name.Is "None"), []) -> true
                                        | _ -> false) -> Some b
            | _ -> None
        match arms with
        | Some arm when arm.Guard.IsNone && List.forall Option.isSome optionals ->
            let optionals = optionals |> List.map Option.get
            match patternsOf arm.Pattern |> Option.map (List.map somePattern) with
            | Some bs when List.forall Option.isSome bs ->
                let env' =
                    List.zip (List.map Option.get bs) optionals
                    |> List.fold
                        (fun acc (binder, (v, _, vt)) ->
                            match binder with
                            | Some x -> Map.add x (Plain(v, vt)) acc
                            | None -> acc)
                        env
                Some(env', optionals |> List.map (fun (_, m, _) -> m), arm.Body)
            | _ -> None
        | _ -> None

    // The lanes for which a test is true.
    let rec mask (env: Map<Name, Lane>) (e: TypedExpr) : VectorMask option =
        match e.Node with
        | TApply({ Node = TIdent(op, _) }, [ a; b ], []) when
            (Name.text op = "<" || Name.text op = ">" || Name.text op = "<=" || Name.text op = ">=")
            && builtinNamed ctx op = Some(Name.text op)
            && sameType a.Type b.Type
            ->
            match lane env a, lane env b with
            | Some(Plain(va, _)), Some(Plain(vb, _)) -> Some(MCompare(Name.text op, va, vb))
            | _ -> None
        | TApply({ Node = TIdent(op, _) }, [ a; b ], []) when op = Simplify.strictAnd ->
            Option.map2 (fun x y -> MAnd(x, y)) (mask env a) (mask env b)
        | TApply({ Node = TIdent(op, _) }, [ a; b ], []) when op = Simplify.strictOr ->
            Option.map2 (fun x y -> MOr(x, y)) (mask env a) (mask env b)
        | TIf(a, b, { Node = TBool false }) -> Option.map2 (fun x y -> MAnd(x, y)) (mask env a) (mask env b)
        | TIf(a, { Node = TBool true }, b) -> Option.map2 (fun x y -> MOr(x, y)) (mask env a) (mask env b)
        | TIf(a, { Node = TBool false }, { Node = TBool true }) -> mask env a |> Option.map MNot
        | TApply({ Node = TIdent(op, _) }, [ a ], []) when op = Simplify.strictNot -> mask env a |> Option.map MNot
        | _ -> None

    // A jump back that leaves out the element: each cursor plus 1, and each
    // other slot as it was.
    let isNext (slot: Name) (arg: TypedExpr) =
        match arg.Node with
        | TApply({ Node = TIdent((Name.Is "+"), _) } as f, [ { Node = TIdent(c, []) }; { Node = TInt "1" } ], []) ->
            c = slot && builtin f "+"
        | _ -> false
    let isSkip (e: TypedExpr) =
        match e.Node with
        | TRecur(0, 0, args) when args.Length = slots.Length ->
            List.zip slots args
            |> List.forall (fun (slot, arg) ->
                if isCursor slot then isNext slot arg
                else
                    match arg.Node with
                    | TIdent(a, []) -> a = slot
                    | _ -> false)
        | _ -> false

    // An accumulator slot that this path has not yet given a new value.
    let freshAcc (updated: Map<Name, Name>) (e: TypedExpr) =
        match e.Node with
        | TIdent(a, []) when isSlot a && not (isCursor a) && not (Map.containsKey a updated) -> Some a
        | _ -> None

    let rec walk (env: Map<Name, Lane>) (guard: VectorMask) (updated: Map<Name, Name>) (e: TypedExpr) : bool =
        match e.Node with
        | TLet(n, false, p, ({ Node = TLet(n2, false, p2, v2, inner) }), rest) ->
            walk env guard updated { e with Node = TLet(n2, false, p2, v2, { e with Node = TLet(n, false, p, inner, rest) }) }
        | TLet(n, false, _, v, rest) ->
            bound.Add n |> ignore
            match v.Node with
            | TApply({ Node = TIdent((Name.Is VectorMarks.ElementMark), _) }, [ seq; { Node = TIdent(cur, []) }; _ ], []) when
                isCursor cur && invariant env seq && (driverOf cur).IsNone
                ->
                // The element is the value, or an Option of it whose None
                // elements the valid bitmap says.
                let element = NumericLiteral.settled v.Type
                let value = associatedType ctx "Contiguous" "value" seq.Type
                let optional =
                    match value, optionValue element with
                    | Some vt, Some inner when sameType vt inner -> Some(Some vt)
                    | Some vt, _ when sameType vt element -> Some None
                    | _ -> None
                match evidence "Contiguous" seq, value, optional with
                | Some dictionary, Some value, Some optional when (laneWidth value).IsSome ->
                    drivers.Add
                        { Seq = seq
                          Cursor = cur
                          Dictionary = dictionary
                          Value = value }
                    let k = drivers.Count - 1
                    let l =
                        match optional with
                        | Some vt -> Optional(VLoadSpan(k, cur), MValid k, vt)
                        | None -> Plain(VLoadSpan(k, cur), value)
                    walk (Map.add n l env) guard updated rest
                | _ -> false
            | TIdent(cur, []) when isCursor cur -> walk (Map.add n (Index cur) env) guard updated rest
            | TApply(f, [ out; index; value ], []) when
                n = (Name.ofString "_") && builtin f "array-set!" && invariant env out && sink.IsNone && isAllMask guard
                ->
                match cursorOf env index, lane env value, arrayElement out.Type with
                | Some cur, Some(Plain(v, vt)), Some element when sameType vt element ->
                    arrays.Add(out, cur)
                    sink <-
                        Some
                            { Kind = SinkArray(out, cur)
                              Value = v
                              Present = MAll
                              Keep = MAll
                              Type = vt }
                    walk env guard updated rest
                | _ -> false
            // A step under a mask keeps the lanes of the mask: they are put
            // next to each other before they go to the collector.
            | TApply({ Node = TIdent((Name.Is VectorMarks.StepMark), _) }, [ c; acc; x; _ ], []) when
                sink.IsNone && invariant env c
                ->
                let store slot dictionary v present vt =
                    sink <-
                        Some
                            { Kind = SinkBlock(c, slot, dictionary)
                              Value = v
                              Present = present
                              Keep = guard
                              Type = vt }
                    walk env guard (Map.add slot n updated) rest
                // The values that the collector takes must be the lanes: an
                // Option lane is a value and a mask, and goes to a collector
                // of values only.
                let value = associatedType ctx "BlockCollector" "value" c.Type
                let fits vt = value |> Option.exists (sameType vt)
                match freshAcc updated acc, evidence "BlockCollector" c, lane env x with
                | Some slot, Some dictionary, Some(Plain(v, vt)) when fits vt -> store slot dictionary v MAll vt
                | Some slot, Some dictionary, Some(Optional(v, m, vt)) when fits vt -> store slot dictionary v m vt
                | _ -> false
            // `(+ acc x)`: a count when x is 1, and otherwise a sum of
            // integers. An integer sum wraps, so the order in which the lanes
            // are added does not change it.
            | TApply({ Node = TIdent((Name.Is "+"), _) } as f, [ a; b ], []) when
                builtin f "+" && ((freshAcc updated a).IsSome || (freshAcc updated b).IsSome)
                ->
                let slot, x =
                    match freshAcc updated a with
                    | Some slot -> slot, b
                    | None -> (freshAcc updated b).Value, a
                let accType = NumericLiteral.settled slotTypes[slot]
                let integer =
                    accType = TypeConstants.intType || accType = TypeConstants.longType
                let reduction =
                    match x.Node with
                    | TInt "1" when integer -> Some RCount
                    | _ when integer ->
                        match lane env x with
                        | Some(Plain(vx, vt)) when sameType vt accType -> Some(RSum(vx, vt))
                        | _ -> None
                    | _ -> None
                match reduction with
                | Some r ->
                    reductions.Add(slot, r, guard)
                    walk env guard (Map.add slot n updated) rest
                | None -> false
            | _ ->
                match lane env v with
                | Some l -> walk (Map.add n l env) guard updated rest
                | None -> false
        // `(:when-let (Some x) x*)` and the match a `:when` makes of it.
        | TMatch(scrutinee, clauses) when Map.isEmpty updated ->
            match someArm env scrutinee clauses (fun c -> isSkip c.Body) with
            | Some(env', masks, body) -> walk env' (List.fold andMask guard masks) updated body
            | None -> false
        // `(:when test)`.
        | TIf(test, a, b) when Map.isEmpty updated && isSkip b ->
            match mask env test with
            | Some m -> walk env (andMask guard m) updated a
            | None -> false
        | TIf(test, a, b) when Map.isEmpty updated && isSkip a ->
            match mask env test with
            | Some m -> walk env (andMask guard (MNot m)) updated b
            | None -> false
        | TRecur(0, 0, args) when args.Length = slots.Length ->
            List.zip slots args
            |> List.forall (fun (slot, arg) ->
                if isCursor slot then isNext slot arg
                else
                    match arg.Node, Map.tryFind slot updated with
                    | TIdent(a, []), Some fresh -> a = fresh
                    | _ -> false)
        | _ -> false

    match rest with
    | Some rest when walk Map.empty MAll Map.empty rest ->
        let limitOf (cur: Name, limit: TypedExpr) =
            match driverOf cur with
            | Some k -> Some(cur, LimitDriver k)
            | None ->
                match limit.Node with
                | TApply(f, [ arr ], []) when builtin f "array-length" && invariant Map.empty arr ->
                    Some(cur, LimitArray arr)
                | TInt _
                | TIdent(_, []) when invariant Map.empty limit -> Some(cur, LimitInt limit)
                // A field of a name: a range's end. The loop does not
                // assign the name, and a range does not change.
                | TGetField({ Node = TIdent(n, []) }, _) when not (isSlot n) -> Some(cur, LimitInt limit)
                | _ -> None
        let cursors = ends |> List.map limitOf
        let accs =
            [ for slot, _, _ in reductions do
                  yield slot
              match sink with
              | Some { Kind = SinkBlock(_, acc, _) } -> yield acc
              | _ -> () ]
        // The type of a lane. It decides the number of lanes, so each lane
        // must have its size.
        let rec typeOf v =
            match v with
            | VLoad(a, _) -> arrayElement a.Type
            | VLoadSpan(k, _) -> Some drivers[k].Value
            | VSplat s -> Some(NumericLiteral.settled s.Type)
            | VBinary(_, a, _) -> typeOf a
            | VConvert("ConvertToDouble", _) -> Some TypeConstants.doubleType
            | VConvert(_, _) -> Some TypeConstants.singleType
            | VIndex _ -> Some TypeConstants.intType
        let rec maskExprs m =
            match m with
            | MCompare(_, a, b) -> [ a; b ]
            | MAnd(a, b)
            | MOr(a, b) -> maskExprs a @ maskExprs b
            | MNot a -> maskExprs a
            | MAll
            | MNone
            | MValid _ -> []
        let rec maskDrivers m =
            match m with
            | MValid k -> [ k ]
            | MAnd(a, b)
            | MOr(a, b) -> maskDrivers a @ maskDrivers b
            | MNot a -> maskDrivers a
            | _ -> []
        let rec subExprs v =
            v
            :: (match v with
                | VBinary(_, a, b) -> subExprs a @ subExprs b
                | VConvert(_, a) -> subExprs a
                | _ -> [])
        // The values of a cursor that a mask keeps are written one lane at a
        // time, so they need not have the size of the other lanes.
        let scalarIndex =
            match sink with
            | Some { Value = VIndex _; Keep = keep } -> not (isAllMask keep)
            | _ -> false
        let masks =
            [ match sink with
              | Some store -> yield store.Present; yield store.Keep
              | None -> ()
              for _, _, m in reductions -> m ]
        let exprs =
            [ match sink with
              | Some store when not scalarIndex -> yield store.Value
              | _ -> ()
              for _, r, _ in reductions do
                  match r with
                  | RSum(v, _) -> yield v
                  | RCount -> ()
              for m in masks do
                  yield! maskExprs m ]
            |> List.collect subExprs
        let laneType =
            match sink with
            | Some store when not scalarIndex -> Some store.Type
            | _ ->
                let fromDrivers =
                    masks |> Seq.collect maskDrivers |> Seq.tryHead
                    |> Option.map (fun k -> drivers[k].Value)
                exprs |> List.tryPick typeOf |> Option.orElse fromDrivers
        let lanesMatch (t: HMType) =
            let width = laneWidth t
            width.IsSome
            && exprs |> List.forall (fun v ->
                match v with
                | VBinary _ -> true
                | _ -> typeOf v |> Option.bind laneWidth = width)
            && drivers |> Seq.forall (fun d -> laneWidth d.Value = width)
        // An array that is written must be read only at the cursor it is
        // written at, so that each element is read before it is written, as
        // in the scalar loop. Two names can be one array, so the vector part
        // tests that an array read at another cursor is not the one written,
        // or that the two cursors are at the same place when the loop
        // starts; they then step together. The reductions and masks are
        // computed after the store, so the arrays they read must not be the
        // one written.
        let nameOf (e: TypedExpr) =
            match e.Node with
            | TIdent(n, _) -> Some n
            | _ -> None
        let loads es =
            es
            |> List.collect subExprs
            |> List.choose (fun v ->
                match v with
                | VLoad(a, cur) -> Some(a, cur)
                | _ -> None)
        let written =
            match sink with
            | Some { Kind = SinkArray(out, cur) } -> Some(out, cur)
            | _ -> None
        let afterStore =
            [ for _, r, m in reductions do
                  match r with
                  | RSum(v, _) -> yield v
                  | RCount -> ()
                  yield! maskExprs m
              match sink with
              | Some store ->
                  yield! maskExprs store.Present
                  yield! maskExprs store.Keep
              | None -> () ]
        let aliasChecks, aliasOk =
            match written, sink with
            | Some(out, cur), Some store ->
                let sameName (a: TypedExpr) = nameOf a = nameOf out
                let early =
                    loads [ store.Value ]
                    |> List.filter (fun (_, c) -> c <> cur)
                    |> List.map (fun (a, c) -> a, out, Some(c, cur))
                let late = loads afterStore |> List.map (fun (a, _) -> a, out, None)
                early @ late |> List.distinctBy (fun (a, o, c) -> nameOf a, nameOf o, c),
                late |> List.forall (fun (a, _, _) -> not (sameName a))
            | _ -> [], true
        if
            aliasOk
            && List.forall Option.isSome cursors
            && cursorSet.Count = ends.Length
            && (sink.IsSome || reductions.Count > 0)
            && slots |> List.forall (fun s -> isCursor s || List.contains s accs)
            && List.distinct accs = accs
            && drivers |> Seq.forall (fun d -> isCursor d.Cursor)
        then
            match laneType with
            | Some t when lanesMatch t ->
                Some
                    { Cursors = cursors |> List.map Option.get
                      Drivers = List.ofSeq drivers
                      Arrays = List.ofSeq arrays
                      Sink = sink
                      Reductions = List.ofSeq reductions
                      AliasChecks = aliasChecks
                      Lane = t }
            | _ -> None
        else
            None
    | _ -> None

/// Does C# widen this type to `int` before applying an operator to it?
///
/// If we encounter a solved type variable, we just follow its pointer directly
/// instead of calling `prune`. `prune` requires a trait registry (which we
/// don't have during code generation), and simply following the pointer gives
/// us the correct answer anyway.
let rec private promotesToInt (t: HMType) =
    match t with
    | TCon(((Name.Is TypeConstants.ByteName) | (Name.Is TypeConstants.Int16Name) | (Name.Is TypeConstants.UInt16Name)), []) -> true
    | TMeta { Value = Some inner } -> promotesToInt inner
    | _ -> false

/// The zero to subtract from when negating `t`, if C#'s unary minus does not
/// give back a `t`.
///
/// C# has no `-` for `ulong` and widens `-(uint)x` to `long`. `0u - x` and
/// `0UL - x` stay in the type and wrap, as negation of an unsigned value does.
let rec private unsignedZero (t: HMType) =
    match t with
    | TCon((Name.Is TypeConstants.UInt32Name), []) -> Some "0u"
    | TCon((Name.Is TypeConstants.UInt64Name), []) -> Some "0UL"
    | TMeta { Value = Some inner } -> unsignedZero inner
    | _ -> None

/// The binding check's mark for a C# operator, by its metadata name
/// (`op_Addition`), written after the `(` of its parenthesized form.
///
/// - `operands` are the operand types and `result` the expression's type.
/// - A predefined operator is marked as `member` of the promoted type, which
///   Roslyn gives as the containing type of a built-in operator.
/// - A generic-math operator is marked as `member` of its interface,
///   constructed at the operand and result types.
let private operatorMark (metadataName: string) (operands: HMType list) (result: HMType) : string =
    if not DotNetInterop.DocId.checkBinding then
        ""
    else
        // A newtype is the type it wraps, and a literal is at its settled type.
        let runtimeType = eraseNewtypes >> NumericLiteral.settled
        let operands = List.map runtimeType operands
        let result = runtimeType result

        let identity =
            match DotNetInterop.resolveOperator metadataName operands with
            | Ok(DotNetInterop.Predefined t) -> $"member %s{metadataName} %s{t}"
            | Ok(DotNetInterop.UserDefined m) -> DotNetInterop.DocId.ofMethod m
            | Ok(DotNetInterop.GenericMath(name, arity)) ->
                // The operand types, then the result's. `~` is declared by
                // `IBitwiseOperators<TSelf, TOther, TResult>`, whose `TOther`
                // it has no operand for: it is `TSelf`.
                let args = (List.truncate (arity - 1) operands) @ [ result ]
                let args = if args.Length < arity then operands.Head :: args else args
                let text = args |> List.map (typeToString >> markedType) |> String.concat ", "
                $"member %s{metadataName} %s{name}<%s{text}>"
            | Error reason -> $"unresolved (%s{reason})"

        $"/*@bind %s{identity}*/"

/// The metadata name of each binary C# operator Codegen writes.
let private operatorMetadataNames =
    dict
        [ "+", "op_Addition"
          "-", "op_Subtraction"
          "*", "op_Multiply"
          "/", "op_Division"
          "%", "op_Modulus"
          "&", "op_BitwiseAnd"
          "|", "op_BitwiseOr"
          "^", "op_ExclusiveOr"
          "<<", "op_LeftShift"
          ">>", "op_RightShift"
          ">>>", "op_UnsignedRightShift"
          "<", "op_LessThan"
          ">", "op_GreaterThan"
          "<=", "op_LessThanOrEqual"
          ">=", "op_GreaterThanOrEqual"
          "==", "op_Equality"
          "!=", "op_Inequality" ]

/// Emits `body`, cast back to `t` where C# promoted the operands out of it.
///
/// `-(byte)5` and `(byte)5 & (byte)3` are both `int` in C#, but Bjolang has
/// typed the expression `byte`, and without the cast the generated code would
/// not compile. `unchecked` because narrowing a result back into a smaller type
/// has to wrap rather than throw.
let private castPromoted (ctx: CodegenContext) (t: HMType) (body: unit -> unit) =
    if promotesToInt t then
        append ctx $"unchecked((%s{typeToString t})("
        body ()
        append ctx "))"
    else
        body ()

// ---------------------------------------------------------------------------
// Expressions and statements
// ---------------------------------------------------------------------------

/// Emits a parameter list shared by module functions and trait-`impl` methods.
///
/// A keyword parameter is emitted one of two ways. A default C# can carry as a
/// constant becomes an ordinary optional parameter of the declared type, and a
/// call that omits it costs nothing at all; anything else arrives as an
/// `Option`, so that the callee can tell an omitted argument from one passed
/// explicitly at the default value and evaluate the default expression itself.
/// `csharpConstantDefault` decides which, and `generateArgumentPrologue` emits
/// the matching half of the body.
let private generateParameterList
    (ctx: CodegenContext)
    (ownerName: string)
    (args: (Name * HMType) list)
    (kwArgs: (Name * HMType * TypedExpr) list)
    (restArg: (Name * HMType) option)
    (entry: KeywordEntry)
    : unit =

    let mutable paramIdx = 0

    for (argName, argType) in args do
        if paramIdx > 0 then append ctx ", "
        append ctx (typeToString argType)
        append ctx " "
        append ctx (sanitizeName argName)
        paramIdx <- paramIdx + 1

    // The keyword-free entry has none of these: that is what it is for.
    if entry = KeywordParameters then
        for (kwName, kwType, kwDefault) in kwArgs do
            if paramIdx > 0 then append ctx ", "
            // The parameter is named the same either way: the name is the
            // calling convention, and a caller in another assembly picks its
            // spelling out of the `.dll` without knowing which lowering was
            // used. A bare value under that name binds to both — to the
            // `Option` through the runtime's implicit conversion — so no call
            // site has to know either.
            match csharpConstantDefault kwType kwDefault with
            | Some constant ->
                emittedConstantDefaults.Value <- $"%s{ownerName} #:%s{Name.text kwName} = %s{constant}" :: emittedConstantDefaults.Value
                append ctx $"%s{typeToString kwType} "
                append ctx (keywordParamName (Name.text kwName))
                append ctx $" = %s{constant}"
            | None ->
                append ctx $"BjolangRuntime.Option<{typeToString kwType}> "
                append ctx (keywordParamName (Name.text kwName))
                append ctx " = default"
            paramIdx <- paramIdx + 1

    match restArg with
    | Some (restName, restElemType) ->
        if paramIdx > 0 then append ctx ", "
        // Beside keyword parameters the array is passed by name, so it is
        // declared under the one the call site knows; `generateArgumentPrologue`
        // binds it back to the name the body wrote. On its own it keeps that
        // name outright, and is passed positionally as it always was.
        //
        // This asks what the *function* declares, not what this entry point
        // takes: the keyword-free entry has no keyword parameters but is
        // reached by the same call, written the same way, so it has to answer
        // to the same name for the array.
        let declaredName =
            if kwArgs.IsEmpty then sanitizeName restName else restParamName
        append ctx $"params %s{typeToString restElemType}[] %s{declaredName}"
    | None -> ()

/// Whether `a` and `b` are the same expression of the same type, written the
/// same way: names, literals, calls, casts and field reads of them. Their
/// ranges may differ. Any other form returns false.
let rec private sameExpr (a: TypedExpr) (b: TypedExpr) : bool =
    typeToString a.Type = typeToString b.Type
    && (match a.Node, b.Node with
        | TIdent(x, tx), TIdent(y, ty) -> x = y && List.map typeToString tx = List.map typeToString ty
        | TInt x, TInt y -> x = y
        | TBool x, TBool y -> x = y
        | TString x, TString y -> x = y
        | TApply(f, xs, []), TApply(g, ys, []) ->
            sameExpr f g && xs.Length = ys.Length && List.forall2 sameExpr xs ys
        | TGetField(x, fx), TGetField(y, fy) -> fx = fy && sameExpr x y
        | TCast(x, tx), TCast(y, ty) -> typeToString tx = typeToString ty && sameExpr x y
        | _ -> false)

/// An arm as the bindings that lead to its last expression, and that
/// expression:
///
/// - the arm with its last expression replaced by a given one;
/// - the last expression;
/// - the names that the bindings bind.
///
/// The bindings are `let` of a value, `let-mutable` and a tuple's `let`.
let rec private splitTail (e: TypedExpr) : (TypedExpr -> TypedExpr) * TypedExpr * Name list =
    let along (rebuild: TypedExpr -> TExprNode) (names: Name list) (body: TypedExpr) =
        let inner, last, bound = splitTail body
        (fun (x: TypedExpr) -> { e with Node = rebuild (inner x); Type = x.Type }), last, names @ bound

    match e.Node with
    | TLet(n, false, fn, v, body) when fn = noParams -> along (fun b -> TLet(n, false, fn, v, b)) [ n ] body
    | TLetMutable(n, v, body) -> along (fun b -> TLetMutable(n, v, b)) [ n ] body
    | TLetTuple(names, v, body) -> along (fun b -> TLetTuple(names, v, b)) names body
    | _ -> id, e, []

/// Whether `name` occurs in `expr`.
let private occursIn (name: Name) (expr: TypedExpr) : bool =
    TypeVisitor.foldExpr
        (fun found e ->
            found
            || (match e.Node with
                | TIdent(n, _) -> n = name
                | _ -> false))
        false
        expr

/// A name bound to a void value, such as `x` after `(def x (.Dispose s))`.
/// No local holds it (see `emitTerminal`), and a read of it is the unit.
let private isVoidName (expr: TypedExpr) : bool =
    isVoidType expr.Type
    && (match expr.Node with
        | TIdent _ -> true
        | _ -> false)

/// The empty void, which `generateBlock` emits as nothing.
let private emptyVoid (r: Lexer.Range) : TypedExpr =
    { Type = TypeConstants.voidType
      Range = r
      Node = TWhen({ Type = TypeConstants.boolType; Range = r; Node = TBool false }, { Type = TypeConstants.unitType; Range = r; Node = TTupleMake [] }, false) }

let rec generateExpr (ctx: CodegenContext) (expr: TypedExpr) : unit =
    // A void expression is a statement only where `emitTerminal` asked for
    // one. Its operands are in value positions again.
    let ownStatement = ctx.OwnStatement
    let ctx = if ownStatement then { ctx with OwnStatement = false } else ctx
    let voidValue = isVoidType expr.Type && not ownStatement

    match ctx.Prelude with
    // A constant: a property of the literal class, with no statement.
    | _ when (match expr with IncludeBytes _ -> true | _ -> false) ->
        match expr with
        | IncludeBytes(name, data) -> append ctx (hoistIncludeBytes ctx name data)
        | _ -> ()
    | _ when voidValue && isVoidName expr -> append ctx unitValue
    | Some prelude when isStatementShaped expr || voidValue -> append ctx (hoistToTemp ctx prelude expr)
    | None when isStatementShaped expr || voidValue || operandsHoist expr ->
        codegenError
            expr.Range
            "this expression needs statements to evaluate, but it appears where C# has no statement position"
    | _ ->

    match expr.Node with
    | TInt i -> append ctx (numericLiteral expr.Range expr.Type i)
    // Hoisted, one field per distinct text: C# lays out a `u8` literal as UTF-8
    // at compile time, and `FromUtf8` copies it into a string once, when the
    // holder class is initialized. The field is named after the first few
    // characters.
    | TString s ->
        let named = if s.Length > 24 then s.Substring(0, 24) else s
        let init = $"BjoString.Utf8String.FromUtf8(\"%s{escapeStringLiteral s}\"u8)"
        append ctx (hoistLiteral ctx "Str" named "BjoString.Utf8String" init)
    | TChar c ->
        let mark =
            if DotNetInterop.DocId.checkBinding then
                match DotNetInterop.tryResolveType "Bjolang.Runtime.BjoChar" |> Option.map (fun t -> t.GetConstructor [| typeof<uint32> |]) with
                | Some ctor when not (isNull ctor) -> fixedMark (DotNetInterop.DocId.ofMethod ctor) []
                | _ -> fixedMark "unresolved (no BjoChar(uint))" []
            else
                ""

        append ctx $"new Bjolang.Runtime.BjoChar(%s{mark}%d{c})"
    | TBool b -> append ctx (if b then "true" else "false")
    // Both interned once per assembly rather than once per evaluation. See
    // `LiteralTable`: the name is a constant, `Intern` is idempotent, and what
    // it costs at a use site is a hash of the bytes and a dictionary probe. The
    // name is a `u8` literal, so it is interned by its UTF-8 bytes.
    | TKeyword k ->
        let k = Name.text k
        append ctx (hoistLiteral ctx "Kw" k "BjolangRuntime.Keyword" $"BjolangRuntime.Keyword.Intern(\"{escapeStringLiteral k}\"u8)")
    | TSymbol s ->
        let s = Name.text s
        append ctx (hoistLiteral ctx "Sym" s "BjolangRuntime.Symbol" $"BjolangRuntime.Symbol.Intern(\"{escapeStringLiteral s}\"u8)")
    // A dictionary singleton: "Foldable_Vec::Instance" with the impl class's own
    // type arguments. `Lowering` produces these when it passes a dictionary to a
    // constrained function, and the class is generic whenever the implemented
    // type is (`Foldable_Vec<T_a>`), so the arguments cannot be dropped.
    | TIdent (key, tArgs) when (Name.text key).Contains("::") && not tArgs.IsEmpty && not (isModuleQualified (Name.text key)) ->
        let parts = (Name.text key).Split("::")
        let tyArgsStr = tArgs |> List.map typeArgToString |> String.concat ", "
        append ctx (sanitizeIdent parts[0])
        append ctx $"<%s{tyArgsStr}>"
        for part in parts[1..] do
            append ctx "."
            append ctx (sanitizeIdent part)
    | TIdent (name, tArgs) ->
        // Whether a constructor is used as a value or as the function that
        // makes one is read off this type. A case two unions have is settled
        // after inference, through a metavariable (`TypeEnv.openCase`), so
        // its type can be that variable, solved, rather than the arrow.
        let exprType = NumericLiteral.settled expr.Type
        // A constructor used as a value is written as a lambda, cast to its
        // delegate type. An untyped lambda gives C# nothing to infer a type
        // argument from, so without the cast `(via Loaded)` with
        // `via<T_a>(Func<T_a, Msg> f)` is rejected (CS0411).
        let asDelegate (lambda: string) =
            match exprType with
            | TFun _ -> $"(({typeToString exprType})({lambda}))"
            | _ -> lambda
        // Cons/Nil are now builtins backed by SchemeList, not union cases.
        match name with
        // A newtype's constructor as a value: the value it is given is
        // already what it makes.
        | _ when isNewtypeKey name -> append ctx (asDelegate "(arg0) => arg0")
        // The static itself, not the `Nil<T>()` wrapper. See `inlineBuiltins`.
        | (Name.Is "Nil") ->
            let elemTypeStr = elementTypeString expr.Type
            append ctx $"SchemeList.SchemeList<%s{elemTypeStr}>.Empty"
        // Like `Nil`, a nullary constructor rather than a bare name: written
        // plain it would be a method group.
        | (Name.Is "None") ->
            let elemTypeStr = elementTypeString expr.Type
            append ctx $"None<%s{elemTypeStr}>()"
        | (Name.Is "Cons") ->
            match exprType with
            | TFun (argTypes, _, _) ->
                // First-class function value: emit a lambda.
                let argsList = [for i in 0 .. argTypes.Length - 1 -> $"arg{i}"]
                let argsStr = String.concat ", " argsList
                append ctx (asDelegate $"({argsStr}) => Cons({argsStr})")
            | _ ->
                // Should not happen (Cons always has function type), but safe fallback
                append ctx "Cons"
        // A built-in `Result` constructor used as a value. The struct's
        // factories are static methods on a *closed* generic type, so there is
        // no method group to convert and the lambda has to name the type.
        | (Name.Is "Ok")
        | (Name.Is "Err") when not (Map.containsKey name ctx.UnionCases) ->
            match exprType with
            | TFun (_, retType, _) -> append ctx (asDelegate $"(arg0) => {typeToString retType}.%s{Name.text name}(arg0)")
            | _ -> append ctx $"{typeToString expr.Type}.%s{Name.text name}"
        // A case of a struct union, here or imported: a static member of the
        // struct.
        | _ when
            (structCaseTag
                ctx.Registry
                (match exprType with
                 | TFun(_, ret, _) -> ret
                 | t -> t)
                name)
                .IsSome
            ->
            match exprType with
            | TFun (argTypes, retType, _) ->
                let argsStr = String.concat ", " [ for i in 0 .. argTypes.Length - 1 -> $"arg{i}" ]
                append ctx (asDelegate $"({argsStr}) => {typeToString retType}.{declaredTypeName name}({argsStr})")
            | t -> append ctx $"{typeToString t}.{declaredTypeName name}"
        // The case that is `null` at run time, here or imported. Cast, so that
        // C# knows the type where it infers one, as in `var`.
        | _ when isNullCase ctx.Registry expr.Type name -> append ctx $"(({typeToString expr.Type})null)"
        | _ ->
        match Map.tryFind name ctx.UnionCases with
        | Some info ->
            let typeStr = getUnionTypeString expr.Type info.ParentTypeName
            if info.IsDataCase then
                match exprType with
                | TFun (argTypes, _, _) ->
                    // A genuine first-class function value. Roslyn caches
                    // no-capture lambdas, so this allocates once per program.
                    let argsList = [for i in 0 .. argTypes.Length - 1 -> $"arg{i}"]
                    let argsStr = String.concat ", " argsList
                    // Cast for the same reason as in `generateApply`: the case
                    // class is not the type Bjolang says this has, and a lambda
                    // is exactly where C# infers rather than being told.
                    append ctx (asDelegate $"({argsStr}) => ({typeStr})new {typeStr}.{declaredTypeName name}({argsStr})")
                | _ ->
                    // In parentheses, as in `generateApply`: `emitReceiver`
                    // writes a name bare.
                    append ctx $"(({typeStr})new {typeStr}.{declaredTypeName name}())"
            else
                // Enum cases with no arguments (like `None` or `True`) are treated as constant values,
                // not function calls. Therefore, we have to enforce their types right here, because
                // they bypass the normal function application logic (`generateApply`).
                append ctx $"(({typeStr}){typeStr}.{declaredTypeName name}.Instance)"
        | None ->
            let targetName = qualifiedName ctx name
            match exprType with
            | TFun (argTypes, _, _) ->
                // A delegate-typed cast of a value, or for a method a lambda
                // calling it. Dynamic PGO devirtualizes and inlines a delegate
                // call whose target it has seen, but only for a closed delegate:
                // a method-group conversion of a static method makes an open
                // one, which stays an indirect call. Roslyn caches both.
                //
                // A generic module function has its type arguments written out.
                // C# infers a method group's from the delegate's *parameter*
                // types alone, so a type parameter that appears only in the
                // return type cannot be inferred and the conversion is an error
                // — which is every parser-combinator signature, where `%a` sits
                // inside what the function answers and never in what it takes.
                //
                // Only for a module function: `tArgs` is positionally aligned
                // with the callee's scheme variables, which is the list a
                // `TDefun` emits its type parameters from. See
                // `ModuleFunctions` for what that rules out.
                let explicitTyArgs =
                    if tArgs.IsEmpty || not (Set.contains name ctx.ModuleFunctions) then
                        ""
                    else
                        "<" + (tArgs |> List.map typeArgToString |> String.concat ", ") + ">"

                if Set.contains name ctx.Methods then
                    let ps = [ for i in 0 .. argTypes.Length - 1 -> $"fa{i}" ] |> String.concat ", "

                    let mark =
                        let passed =
                            argTypes |> List.mapi (fun i t -> ({ Type = t; Range = expr.Range; Node = TIdent(Name.ofString $"fa{i}", []) }: TypedExpr))

                        callMark ctx expr passed []

                    append ctx $"(({typeToString expr.Type})(({ps}) => {targetName}%s{explicitTyArgs}(%s{mark}{ps})))"
                else
                    append ctx $"(({typeToString expr.Type})({targetName}%s{explicitTyArgs}))"
            | _ ->
                append ctx targetName

    // A conditional implementation's dictionary that is the same at every
    // evaluation, built once. Built where it is used, a loop that calls such a
    // collector or iterable made one at each step. See `isClosedEvidence`.
    | TApply ({ Node = TIdent (name, _) } as target, args, []) when (Name.text name).EndsWith "::Make" && isClosedEvidence expr ->
        append ctx (hoistDictionary ctx expr target args)

    | TApply (target, args, kwArgs) ->
        generateApply ctx expr target args kwArgs

    // --- Foreign .NET interop ---
    //
    // Every one of these names a member the type checker already resolved
    // against .NET metadata. Nothing here chooses an overload, and nothing is
    // left for the C# compiler to work out — including, for a generic method,
    // the type arguments: `foreignTypeArguments` writes them out.

    // `(.Method x ...)`, and an `import/extern` clause naming an instance
    // method — which is the same node, and the reason this path carries the
    // whole of the static one's metadata. An `#:async` import may name an
    // instance method, so the `await`, `Bjoml.Foreign.Of` and the
    // ambient token all have to be available here too; the comments on
    // `TForeignStaticCall` below explain why each is not optional.
    | TDotMethodCall (target, methodName, args, Some meta) when meta.Outs.IsSome ->
        generateOutCall ctx None expr (Some target) "" methodName args meta meta.Outs.Value |> ignore

    | TForeignStaticCall (clrType, methodName, args, Some meta) when meta.Outs.IsSome ->
        generateOutCall ctx None expr None clrType methodName args meta meta.Outs.Value |> ignore

    // A method answering a .NET string or a span, typed by inference as the
    // Bjolang string or array it is converted to here. The call itself is
    // emitted with the method's own type, which is what ends the recursion.
    | TDotMethodCall (_, _, _, Some meta)
    | TForeignStaticCall (_, _, _, Some meta) when (clrResultConversion meta.ReturnType).IsSome && expr.Type <> meta.ReturnType ->
        let before, after = (clrResultConversion meta.ReturnType).Value
        append ctx before
        generateExpr ctx { expr with Type = meta.ReturnType }
        append ctx after

    // An indexer: `x[k]`, and `x[k] = v` for its setter.
    | TDotMethodCall (target, _, args, Some ({ Syntax = IndexerGet | IndexerSet } as meta)) ->
        let emitters = prepareOperands ctx (target :: args)
        let keys, value =
            match meta.Syntax with
            | IndexerSet -> List.take (args.Length - 1) emitters.Tail, Some (List.last emitters.Tail)
            | _ -> emitters.Tail, None

        emitReceiver ctx target emitters.Head
        append ctx $"[%s{indexerMark meta}"

        for i, emit in List.indexed keys do
            if i > 0 then append ctx ", "
            emit ctx

        append ctx "]"

        match value with
        | Some emit ->
            append ctx " = "
            emit ctx
        | None -> ()

    // A guarded call (`#:exceptions`) is statement-shaped and never reaches
    // here; see `generateGuardedCall`.
    | TDotMethodCall (target, methodName, args, meta) ->
        let methodName = methodName + foreignTypeArguments meta

        let awaits = meta |> Option.map (fun m -> m.Await) |> Option.defaultValue false
        let ambient = meta |> Option.map (fun m -> m.AmbientToken) |> Option.defaultValue false

        let returnsVoid =
            match meta with
            | Some m -> isVoidType m.ReturnType
            | None -> false

        if awaits then append ctx (if returnsVoid then $"await Bjoml.Foreign.Of(%s{foreignOfMark meta}Bjoml.FiberContext.Current, " else $"(await Bjoml.Foreign.Of(%s{foreignOfMark meta}Bjoml.FiberContext.Current, ")

        let emitters = prepareOperands ctx (target :: args)
        emitReceiver ctx target emitters.Head
        append ctx $".%s{methodName}(%s{bindMark meta}"

        for i, emit in List.indexed emitters.Tail do
            if i > 0 then append ctx ", "
            emit ctx

        if ambient then
            if not args.IsEmpty then append ctx ", "
            append ctx ambientTokenArgument

        append ctx ")"

        if awaits then
            append ctx (if returnsVoid then ")" else "))")

    | TDotPropertyGet (target, propName, _, resolved) ->
        let emitters = prepareOperands ctx [ target ]
        emitReceiver ctx target emitters.Head
        append ctx $".%s{memberMark resolved}%s{propName}"

    | TForeignStaticGet (clrType, memberName, _, resolved) ->
        append ctx $"%s{clrTypeSpelling clrType}.%s{memberMark resolved}%s{memberName}"

    // Through the trait's helper, with the implementor as its type argument.
    // The concrete case and the generic case differ only in what that argument
    // is — `<int>` against `<T_a>` — and the JIT inlines the helper in both.
    | TClrMemberCall (traitName, methodName, implType, args) ->
        append ctx $"%s{clrHelperClassName traitName}.%s{sanitizeIdent methodName}<%s{typeToString implType}>("

        // The trait's helper, at the implementor, for the binding check.
        if DotNetInterop.DocId.checkBinding then
            let method = (sanitizeIdent methodName).TrimStart '@'
            append ctx $"/*@bind member %s{method} %s{clrHelperClassName traitName}|%s{markedType (typeToString implType)}*/"

        for i, emit in List.indexed (prepareOperands ctx args) do
            if i > 0 then append ctx ", "
            emit ctx

        append ctx ")"

    | TNewObject (clrName, args, ctorMeta) ->
        // A generic type is written closed, as `System.ReadOnlyMemory<byte>`.
        let constructed =
            match expr.Type with
            | TCon(name, _ :: _) when Name.text name = clrName -> typeToString expr.Type
            | _ -> clrTypeSpelling clrName

        append ctx $"new %s{constructed}(%s{ctorMark ctorMeta}"
        for i, emit in List.indexed (prepareOperands ctx args) do
            if i > 0 then append ctx ", "
            emit ctx
        append ctx ")"

    | TForeignStaticCall (clrType, methodName, args, meta) ->
        let baseMethodName = methodName
        let methodName = methodName + foreignTypeArguments meta

        // An `#:async` import. Two things are added and neither is optional —
        // see §7.2.
        //
        // `Bjoml.Foreign.Of`, which awaits the task with
        // `ConfigureAwait(false)` and resumes the fiber with its own context
        // installed. It is given the context first, read before the call, and
        // reinstalls it when the call returns: a runtime method can run a
        // bjoroutine, and one that suspended returns with its own context
        // installed.
        // - A bare `TaskAwaiter` captures the ambient `SynchronizationContext`
        //   and posts the continuation back to it. In a WinForms or legacy
        //   ASP.NET host that serialises the whole fiber pool onto one thread
        //   and can deadlock outright.
        // - The fiber context is a thread static, and a .NET awaiter resumes
        //   on a pool thread without it.
        // Awaiting a bjoroutine needs neither: the awaiters of the runtime
        // restore the context at every resume.
        //
        // And the ambient cancellation token, appended by the emitter because
        // the overload was resolved with it. A token the caller has to
        // remember is a token nobody passes.
        let awaits = meta |> Option.map (fun m -> m.Await) |> Option.defaultValue false
        let ambient = meta |> Option.map (fun m -> m.AmbientToken) |> Option.defaultValue false

        // A non-generic `Task` awaits to *nothing* — not to unit, to no value at
        // all — and C# has no parenthesized void expression, so `(await t);` is
        // not a statement. Everything else is parenthesized for the usual
        // reason: `await` binds looser than member access, so a bare one would
        // regroup whatever the value is then used in.
        //
        // Not a problem the bjoroutine call site has. A `defbjo` yielding
        // nothing yields the *unit*, which is a value — limitation 25, earning
        // its keep here.
        let awaitsVoid =
            awaits
            && (match meta with
                | Some m -> isVoidType m.ReturnType
                | None -> false)

        // An operator, which C# does not call by name. Its pieces go around
        // the operands as `operatorCall` places them.
        let operatorPieces =
            let holes = args |> List.mapi (fun i _ -> $"__operand_%d{i}__")

            match spanAccess clrType baseMethodName holes, meta with
            | Some text, _ when not awaits && not ambient -> Some(text, holes)
            | _, Some m when not awaits && not ambient ->
                operatorCall methodName (bindMark meta) m.ReturnType holes
                |> Option.map (fun text -> text, holes)
            | _ -> None

        match operatorPieces with
        | Some(text, holes) ->
            let emitters = prepareOperands ctx args
            let mutable rest = text

            for hole, emit in List.zip holes emitters do
                let at = rest.IndexOf(hole, StringComparison.Ordinal)
                append ctx (rest.Substring(0, at))
                emit ctx
                rest <- rest.Substring(at + hole.Length)

            append ctx rest
        | None ->

        if awaits then append ctx (if awaitsVoid then $"await Bjoml.Foreign.Of(%s{foreignOfMark meta}Bjoml.FiberContext.Current, " else $"(await Bjoml.Foreign.Of(%s{foreignOfMark meta}Bjoml.FiberContext.Current, ")

        append ctx $"%s{staticCallTarget clrType meta}.%s{methodName}(%s{staticCallMark clrType methodName args meta}"
        for i, emit in List.indexed (prepareOperands ctx args) do
            if i > 0 then append ctx ", "
            emit ctx

        if ambient then
            if not args.IsEmpty then append ctx ", "
            append ctx ambientTokenArgument

        append ctx ")"

        if awaits then
            append ctx (if awaitsVoid then ")" else "))")

    | TInterfaceCall (iType, mName, methodType, dict, args) ->
        // Parenthesised for the same reason a bjoroutine call is: `await` binds
        // looser than member access, so a bare one regroups whatever the value
        // is then used in.
        let suspends = callSuspends methodType
        if suspends then append ctx "(await "

        let receiverHoisted = (hoistedOperands ctx (dict :: args)).Head
        let emitters = prepareOperands ctx (dict :: args)
        emitters.Head ctx
        append ctx "."
        append ctx (sanitizeName mName)
        append ctx "("

        append ctx (dictionaryCallMark dict receiverHoisted mName iType)
        for i, emit in List.indexed emitters.Tail do
            if i > 0 then append ctx ", "
            emit ctx
        append ctx ")"

        if suspends then append ctx ")"

    | TLambda (args, body) ->
        // A `(bjoroutine ...)` lambda is an async lambda. C# infers the
        // task-like from the delegate it is converted to, which `typeToString`
        // already spells `Func<..., ValueTask<T>>`, so the keyword is the
        // whole difference.
        (if callSuspends expr.Type then append ctx "async ")

        append ctx "("
        append ctx (args |> List.map sanitizeName |> String.concat ", ")
        append ctx ") => {\n"
        // A lambda is its own function scope: it has no access to the enclosing
        // loop's slots, a `continue` inside it would bind to nothing, and it
        // cannot be an iterator, so it cannot yield either.
        //
        // Its delegate type decides whether it owes a value: `Action` for the
        // interop void, `Func<..., Bjoml.Unit>` for a Bjolang `(-> ... void)`.
        let returnsVoid =
            match expr.Type with
            | TFun(_, ret, _) -> isVoidType ret
            | _ -> isVoidType body.Type

        let inner = { ctx with Prelude = None; Loop = None; Joins = Map.empty; InTry = false; InSeq = false; ReturnsVoid = returnsVoid }
        withIndent inner (fun c -> generateBlock c Return body)
        indent ctx; append ctx "}"

    // `(please-hoist-i-promise-i-am-not-naughty expr)`: a read of the field
    // holding the value. See `hoistForm`.
    | THoist body -> append ctx (hoistForm ctx expr body)

    // `and` and `or` as C#'s `&&` and `||`. As `c ? (bool)(t) : (bool)(false)`,
    // the JIT can make the bool a value and test it again (setae, movzx,
    // test). In a C# copy of fasta's inner loop that shape took 9% longer; in
    // the compiled Bjolang program the time did not change, as the loop waits
    // on a division and on mispredicted branches either way.
    | TIf (cond, t, { Node = TBool false }) ->
        append ctx "(("
        generateExpr ctx cond
        append ctx ") && ("
        generateExpr ctx t
        append ctx "))"
    | TIf (cond, { Node = TBool true }, f) ->
        append ctx "(("
        generateExpr ctx cond
        append ctx ") || ("
        generateExpr ctx f
        append ctx "))"
    | TIf (cond, t, f) ->
        // Reached only when nothing inside needs a statement position. Both arms
        // are cast to the conditional's own type: C#'s "best common type" rule
        // rejects arms typed at different subclasses of a union (CS0173).
        let resultType = typeToString expr.Type
        append ctx "("
        generateExpr ctx cond
        append ctx $" ? (%s{resultType})("
        generateExpr ctx t
        append ctx $") : (%s{resultType})("
        generateExpr ctx f
        append ctx "))"

    // `()` is not an expression in C#, and a one-element `(x)` is just `x`
    // rather than a tuple — so the unit value is written as the struct's own
    // default. `default(ValueTuple)` rather than a bare `default`, which needs a
    // target type and does not have one in every position this can appear.
    | TTupleMake [] -> append ctx "default(ValueTuple)"

    | TTupleMake args ->
        let opening, closing = CSharpTuple.constructionDelimiters (args |> List.map (fun a -> elementTypeToString a.Type))
        append ctx opening
        for i, emit in List.indexed (prepareOperands ctx args) do
            if i > 0 then append ctx ", "
            emit ctx
        append ctx closing

    | TRecordMake fields ->
        append ctx $"new %s{typeToString expr.Type}(%s{constructorMark (typeToString expr.Type)}"
        for i, emit in List.indexed (prepareOperands ctx (fields |> List.map snd)) do
            if i > 0 then append ctx ", "
            emit ctx
        append ctx ")"

    | TRecordUpdate (name, fields) ->
        // `with` binds loosely, so parenthesize: `(r with { .. }).field` must not
        // parse as `r with { .. field }`.
        let emitters = prepareOperands ctx (fields |> List.map snd)
        append ctx "("
        append ctx (qualifiedName ctx name)
        append ctx " with { "
        for i, ((k, _), emit) in List.indexed (List.zip fields emitters) do
            if i > 0 then append ctx ", "
            append ctx (sanitizeName k)
            append ctx " = "
            emit ctx
        append ctx " })"

    | TIsInst (target, t) ->
        append ctx "("
        generateExpr ctx target
        append ctx " is "
        append ctx (typeToString t)
        append ctx ")"

    | TIsInstCase (target, t, caseName) ->
        append ctx "("
        generateExpr ctx target
        append ctx $" is {typeToString t}.{sanitizeName caseName}"
        append ctx ")"

    | TGetField (target, field) ->
        generateExpr ctx target
        append ctx "."

        // A record's `#:mutable` field is a C# field, any other a property.
        match eraseNewtypes target.Type |> NumericLiteral.settled with
        | TCon(recordName, _) when DotNetInterop.DocId.checkBinding && Map.containsKey recordName ctx.Registry.Records ->
            let kind = if List.contains field (Traits.mutableFieldsOf ctx.Registry recordName) then "field" else "property"
            append ctx (dataMark $"%s{kind} %s{sanitizeName field} %s{markedType (typeToString target.Type)}")
        | _ -> ()

        append ctx (sanitizeName field)

    // A constant cast is checked by C# as constant arithmetic is: see
    // `isCsConstant`. `(cast System.Byte 300)` wraps, as the docs say.
    //
    // A cast from a type parameter goes through `object`, because C# refuses
    // `(C)x` for a `T x` unless C is an interface (CS0030).
    | TCast (target, t) ->
        let constant = isCsConstant target
        let fromTypeParam =
            match NumericLiteral.settled target.Type, NumericLiteral.settled t with
            | TVar a, TVar b when a = b -> false
            | TVar _, _ -> true
            | _ -> false
        if constant then append ctx "unchecked("
        append ctx "(("
        append ctx (typeToString t)
        append ctx (if fromTypeParam then ")(object)(" else ")(")
        generateExpr ctx target
        append ctx "))"
        if constant then append ctx ")"

    | TCaseCast (target, t, caseName) ->
        append ctx "(("
        append ctx $"{typeToString t}.{sanitizeName caseName}"
        append ctx ")("
        generateExpr ctx target
        append ctx "))"

    | TListMake items ->
        // Nested `new Cons<T>` around `SchemeList<T>.Empty`, as `inlineBuiltins`
        // writes `Cons` and `Nil`: the static wrapper methods are generic
        // methods, which shared generic code looks up at run time. The cast
        // gives the whole literal the list type, not `Cons<T>`.
        let elemTypeStr = elementTypeString expr.Type
        let emitters = prepareOperands ctx items
        let rec emitCons remaining =
            match remaining with
            | [] -> append ctx $"SchemeList.SchemeList<%s{elemTypeStr}>.Empty"
            | emit :: rest ->
                append ctx $"new SchemeList.Cons<%s{elemTypeStr}>("
                emit ctx
                append ctx ", "
                emitCons rest
                append ctx ")"

        match emitters with
        | [] -> emitCons emitters
        | _ ->
            append ctx $"((SchemeList.SchemeList<%s{elemTypeStr}>)"
            emitCons emitters
            append ctx ")"

    // `#[1 2 3]`, and the rest array a call packs its trailing arguments into.
    //
    // An empty one is `Array.Empty`, which allocates nothing: it has no
    // elements to change, so one shared array does. A call with no rest
    // arguments then costs what a call without a rest parameter does.
    | TArrayMake items ->
        let elementTypeStr =
            match expr.Type with
            | TCon ((Name.Is "Array"), [ elemT ]) -> typeToString elemT
            | _ -> "object"
        if List.isEmpty items then
            append ctx $"System.Array.Empty<%s{elementTypeStr}>()"
        else
            append ctx $"new %s{elementTypeStr}[] {{ "
            for i, emit in List.indexed (prepareOperands ctx items) do
                if i > 0 then append ctx ", "
                emit ctx
            append ctx " }"

    // `[1 2 3]`, as the array it already is.
    //
    // `FromArray` chunks straight into leaves, so a literal costs one array and
    // one walk of it rather than an `Add` per element with the tail overflow
    // check each one carries. Up to 32 elements — every literal anyone writes —
    // it is the array *and nothing else*: the list's tail is this array.
    //
    // Which is why `reuseArrayIfShorterThan32` is safe to ask for here and
    // nowhere else. The argument is allocated by this expression and reaches no
    // other name, so the list is the only thing that can ever see it, and a
    // `Vec` is immutable from there on.
    | TVecMake items ->
        let elementTypeStr = elementTypeString expr.Type

        let emitInto (c: CodegenContext) (emitters: (CodegenContext -> unit) list) =
            append c $"Bjolang.Runtime.Rrb.RrbBuilder<%s{elementTypeStr}>.FromArray(new %s{elementTypeStr}[] {{ "
            for i, emit in List.indexed emitters do
                if i > 0 then append c ", "
                emit c
            append c " }, true)"

        // A vec of literals is built once per assembly rather than once per
        // evaluation. `FromArray` allocates the array *and* the list every time
        // it is reached, and a `Vec` is immutable, so one instance answers every
        // evaluation — the same argument as for a keyword, over a bigger object.
        //
        // The initializer is generated into a buffer of its own so that it can
        // become a field's value. Nothing in it can hoist a statement — that is
        // what `isSharableLiteral` established — so the buffer never has to be
        // merged back into the enclosing statement. An element that is itself a
        // hoistable literal registers its own field on the way through, and
        // lands *ahead* of this one in the table, which is also the order C#
        // runs field initializers in.
        if isSharableLiteral expr then
            let scratch = StringBuilder()
            let inner = { ctx with Builder = scratch; Prelude = None }
            emitInto inner (items |> List.map (fun item -> fun (c: CodegenContext) -> generateExpr c item))
            append ctx (hoistLiteral ctx "Vec" "" (typeToString expr.Type) (scratch.ToString()))
        else
            emitInto ctx (prepareOperands ctx items)

    // `isStatementShaped` says all three of these are statements, so a
    // `Prelude` was available and hoisted them before reaching here. Left
    // unreachable rather than given a lowering, because the lowering would be a
    // second one to keep in step with `generateBlock`'s.
    | TWithReturn _
    | TReturn _
    | TDefMatch _ ->
        codegenError
            expr.Range
            "this form is a jump, and C# has no expression that jumps; it should have been hoisted into a statement"

    | TMatch (matchTarget, clauses) ->
        // Reached only when every live arm and guard is expression-shaped.
        let live = liveClauses clauses
        generateExpr ctx matchTarget
        appendLine ctx " switch {"
        // A last clause that can only meet its own case and binds nothing is
        // `_`, with no type test and no throw after it, as the `default:` of
        // `generateMatch` is. See `impliedLastCase`.
        //
        // A last case of the runtime's `Option` or `Result` that binds its
        // payload is a property pattern on that field alone, `{ Value: var v }`,
        // which a struct always matches.
        let implied =
            if live |> List.exists isIrrefutable || coversBool live then
                None
            else
                match impliedLastCase ctx.Registry live with
                | Some last ->
                    match last.Pattern.Node with
                    | TPConstruct(_, args) when args |> List.forall (fun a -> a.Node = TPWildcard) -> Some(last, "_")
                    | TPConstruct(name, [ { Node = TPIdent n } ]) when (optionField ctx.UnionCases name).IsSome ->
                        Some(last, $"{{ %s{(optionField ctx.UnionCases name).Value}: var %s{sanitizeName n} }}")
                    | _ -> None
                | None -> None

        withIndent ctx (fun c ->
            // Arms have no statement position of their own.
            let armCtx = { c with Prelude = None }
            for clause in live do
                indent armCtx
                let views = ResizeArray()
                match implied with
                | Some(last, pattern) when obj.ReferenceEquals(last, clause) -> append armCtx pattern
                | _ ->
                    generatePattern armCtx views clause.Pattern
                    generateClauseGuard armCtx views clause.Guard
                append armCtx " => "
                generateExpr armCtx clause.Body
                appendLine armCtx ","
            if implied.IsNone && not (live |> List.exists isIrrefutable) && not (coversBool live) then
                indent armCtx
                appendLine armCtx $"_ => throw BjolangRuntime.MatchFailure(\"%s{Lexer.formatPos expr.Range}\")"
        )
        indent ctx; append ctx "}"

    | TTypeEq _ ->
        codegenError expr.Range "type equality tests are not supported by the C# backend"

    // Every trait call has been turned into either a spliced body or a direct
    // call by the time code is generated: `TraitInline` takes the resolved ones
    // and `Lowering` takes the rest. One reaching here means neither did.
    | TTraitCall (tref, _, _) ->
        codegenError
            expr.Range
            $"internal error: call to '{tref.Trait}.{tref.Method}' was never resolved to an implementation"

    // And likewise dynamic packing: `Lowering` converts every packing expression
    // into a call to the box's `Make`, which is a standard application.
    | TDynPack (traitName, _, _) ->
        codegenError
            expr.Range
            $"internal error: a (dyn {traitName} ...) reached emission without being lowered to its box"

    | TThrow _
    | TLet _
    | TLetRec _
    | TLetTuple _
    | TLetMutable _
    | TSet _
    | TRecordSet _
    | TWhen _
    | TTryFinally _
    | TTryCatch _
    | TLoop _
    | TRecur _
    | TSeq _
    | TBjo _
    | TTaskEvent _
    | TDotPropertySet _
    | TForeignStaticSet _
    | TEventHandler _
    | TYield _
    | TYieldFrom _ ->
        // Statement-shaped: `needsHoist` has already routed these away.
        codegenError expr.Range "internal error: statement-shaped node reached expression emission"

/// Emits the receiver of a `.Member` access, parenthesized when C# needs it.
///
/// `new Foo().Bar` does not parse, and neither does a conditional or a cast in
/// receiver position. Only the shapes that are already primary expressions are
/// left bare; anything else gets parentheses, which are never wrong.
and private emitReceiver (ctx: CodegenContext) (target: TypedExpr) (emit: CodegenContext -> unit) : unit =
    match target.Node with
    | TIdent _
    | TString _
    | TApply _
    | TDotMethodCall _
    | TDotPropertyGet _
    | TForeignStaticCall _
    | TForeignStaticGet _
    | TGetField _ -> emit ctx
    | _ ->
        append ctx "("
        emit ctx
        append ctx ")"

/// Emits a `try`/`catch` statement that delivers a `Result` to `target`.
///
/// The `Result` is assigned to a slot declared ahead of the `try`, so that it is
/// still in scope after the `catch`. The `catch` carries an exception filter
/// naming exactly the listed types, so anything else keeps unwinding.
///
/// `emitTryBody` is given `okOf`, which turns a C# value into the statement that
/// stores it as the `Ok`.
and private emitGuard
    (ctx: CodegenContext)
    (target: BlockTarget)
    (resultHM: HMType)
    (exceptions: string list)
    (emitTryBody: CodegenContext -> (string -> string) -> unit)
    : unit =

    let resultType = typeToString resultHM
    let exVar = freshName "__ex"
    let filter = exceptions |> List.map (fun e -> $"%s{exVar} is %s{e}") |> String.concat " || "

    let slot =
        match target with
        | Assign name -> name
        | DeclareAndAssign (varType, varName) ->
            indent ctx; appendLine ctx $"%s{varType} %s{varName};"
            varName
        | _ ->
            let name = freshName "__tried"
            indent ctx; appendLine ctx $"%s{resultType} %s{name};"
            name

    let okOf (value: string) = $"%s{slot} = %s{resultType}.Ok(%s{value});"

    indent ctx; appendLine ctx "try {"
    // C# rejects a `yield return` inside a `try` that has a `catch` (CS1626),
    // so the body is not treated as part of an iterator and a `yield` in it is
    // reported by `requireSeqScope` instead.
    withIndent { ctx with InSeq = false } (fun c -> emitTryBody c okOf)
    indent ctx; appendLine ctx $"}} catch (Exception %s{exVar}) when (%s{filter}) {{"
    withIndent ctx (fun c -> indent c; appendLine c $"%s{slot} = %s{resultType}.Err(%s{exVar});")
    indent ctx; appendLine ctx "}"

    match target with
    | Assign _
    | DeclareAndAssign _ -> exitInlineLoop ctx
    | _ -> emitTerminal ctx target resultHM (fun c -> append c slot)

/// A guarded foreign call: its operands are bound to locals, then the call is
/// made inside `emitGuard`'s `try`. The operands are evaluated *before* the
/// `try` because an exception raised while computing an argument is not one the
/// call raised, and catching it would blame the wrong thing.
and private generateGuarded
    (ctx: CodegenContext)
    (target: BlockTarget)
    (expr: TypedExpr)
    (innerIsVoid: bool)
    (exceptions: string list)
    (args: TypedExpr list)
    (emitCall: CodegenContext -> string list -> unit)
    : unit =

    let temps = args |> List.map (fun a -> freshName "__farg", a)

    for tmp, arg in temps do
        generateBindingValue ctx (DeclareAndAssign(typeToString arg.Type, tmp)) arg

    emitGuard ctx target expr.Type exceptions (fun c okOf ->
        indent c

        if innerIsVoid then
            // `Ok` of a void call carries the unit value, because
            // `Result<E, void>` is not a type C# has.
            emitCall c (List.map fst temps)
            appendLine c ";"
            indent c
            appendLine c (okOf "default(ValueTuple)")
        else
            let tmp = freshName "__ok"
            append c $"var %s{tmp} = "
            emitCall c (List.map fst temps)
            appendLine c ";"
            indent c
            appendLine c (okOf tmp))

/// A foreign call or constructor imported with `#:exceptions`, in statement
/// position. `isGuardedCall` routes these here rather than to `generateExpr`.
and private generateGuardedCall (ctx: CodegenContext) (target: BlockTarget) (expr: TypedExpr) : unit =
    // `Bjoml.Foreign.Of` and the ambient token, as on the unguarded paths in
    // `generateExpr`.
    // A .NET string or span answer converted, as on the unguarded path.
    let callText (meta: DotNetMethodMetadata) (call: string) =
        let call = if meta.Await then $"(await Bjoml.Foreign.Of(%s{foreignOfMark (Some meta)}Bjoml.FiberContext.Current, %s{call}))" else call

        match clrResultConversion meta.ReturnType with
        | Some(before, after) -> before + call + after
        | None -> call

    let withToken (meta: DotNetMethodMetadata) (names: string list) =
        if meta.AmbientToken then names @ [ ambientTokenArgument ] else names

    match expr.Node with
    | TDotMethodCall (receiver, methodName, args, Some meta) when meta.Outs.IsSome ->
        generateOutCall ctx (Some target) expr (Some receiver) "" methodName args meta meta.Outs.Value |> ignore

    | TForeignStaticCall (clrType, methodName, args, Some meta) when meta.Outs.IsSome ->
        generateOutCall ctx (Some target) expr None clrType methodName args meta meta.Outs.Value |> ignore

    // The receiver is bound with the arguments, and first: it is evaluated
    // before them.
    | TDotMethodCall (receiver, methodName, args, Some meta) ->
        let methodName = methodName + foreignTypeArguments (Some meta)

        generateGuarded ctx target expr (isVoidType meta.ReturnType) meta.Exceptions (receiver :: args) (fun c names ->
            let recv, rest = List.head names, List.tail names
            match meta.Syntax with
            | IndexerGet -> append c (callText meta $"""%s{recv}[%s{indexerMark meta}%s{String.concat ", " rest}]""")
            | IndexerSet ->
                let keys = List.take (rest.Length - 1) rest
                append c $"""%s{recv}[%s{indexerMark meta}%s{String.concat ", " keys}] = %s{List.last rest}"""
            | ByName ->
                let argList = String.concat ", " (withToken meta rest)
                append c (callText meta $"%s{recv}.%s{methodName}(%s{bindMark (Some meta)}%s{argList})"))

    | TForeignStaticCall (clrType, methodName, args, Some meta) ->
        let methodName = methodName + foreignTypeArguments (Some meta)

        generateGuarded ctx target expr (isVoidType meta.ReturnType) meta.Exceptions args (fun c names ->
            match operatorCall methodName (bindMark (Some meta)) meta.ReturnType names with
            | Some call when not meta.Await && not meta.AmbientToken -> append c call
            | _ ->
                let argList = String.concat ", " (withToken meta names)
                append c (callText meta $"%s{staticCallTarget clrType (Some meta)}.%s{methodName}(%s{bindMark (Some meta)}%s{argList})"))

    // A constructor always produces a value and is never awaited.
    | TNewObject (clrName, args, Some meta) ->
        generateGuarded ctx target expr false meta.Exceptions args (fun c names ->
            let argList = String.concat ", " names
            append c $"new %s{clrTypeSpelling clrName}(%s{ctorMark (Some meta)}%s{argList})")

    | _ -> codegenError expr.Range "internal error: not a guarded call"

/// A call with out parameters, emitted as the value its form builds.
///
/// Each out is declared at its C# position with its type written, so that an
/// overload differing only in an out type is still the one resolved. The names
/// are fresh because an out variable stays in scope for the rest of the
/// enclosing block, where a second such call may declare its own. The Option
/// form reads the outs only in its true branch.
///
/// The void tuple form writes only the call, as a statement, and the caller
/// reads the returned value after it.
///
/// A guarded call (`#:exceptions`) is a statement delivering its `Result` to
/// `guardTarget`, which is `Some` exactly when the call is guarded.
and private generateOutCall
    (ctx: CodegenContext)
    (guardTarget: BlockTarget option)
    (expr: TypedExpr)
    (receiver: TypedExpr option)
    (clrType: string)
    (methodName: string)
    (args: TypedExpr list)
    (meta: DotNetMethodMetadata)
    (outs: ExternOuts)
    : string =

    let methodName = methodName + foreignTypeArguments (Some meta)
    let names = outs.Types |> List.map (fun _ -> freshName "__out")

    let outValue =
        match names with
        | [ n ] -> n
        | ns -> "(" + String.concat ", " ns + ")"

    let outType =
        match outs.Types with
        | [ t ] -> typeToString t
        | ts -> typeToString (TTuple ts)

    let outAt = List.zip outs.Positions (List.zip outs.Types names) |> Map.ofList
    let total = args.Length + names.Length

    let writeArgs (c: CodegenContext) (argEmitters: (CodegenContext -> unit) list) =
        let mutable remaining = argEmitters

        for i in 0 .. total - 1 do
            if i > 0 then append c ", "

            match Map.tryFind i outAt with
            | Some(t, n) -> append c $"out %s{typeToString t} %s{n}"
            | None ->
                (List.head remaining) c
                remaining <- List.tail remaining

    let writeValue (c: CodegenContext) (writeCall: CodegenContext -> unit) =
        match outs.Form with
        | OutOption ->
            append c "("
            writeCall c
            append c $" ? BjolangRuntime.Some<%s{outType}>(%s{outValue}) : BjolangRuntime.None<%s{outType}>())"
        | OutTuple when outs.KeepsReturn ->
            append c "("
            writeCall c
            append c (", " + String.concat ", " names + ")")
        | OutTuple -> writeCall c

    let operands = Option.toList receiver @ args

    if meta.Exceptions.IsEmpty then
        let emitters = prepareOperands ctx operands

        let writeCall (c: CodegenContext) =
            match receiver with
            | Some target ->
                emitReceiver c target emitters.Head
                append c $".%s{methodName}(%s{bindMark (Some meta)}"
                writeArgs c emitters.Tail
            | None ->
                append c $"%s{clrTypeSpelling clrType}.%s{methodName}(%s{bindMark (Some meta)}"
                writeArgs c emitters

            append c ")"

        writeValue ctx writeCall
    else
        let target =
            match guardTarget with
            | Some t -> t
            | None -> codegenError expr.Range "internal error: guarded out call reached expression emission"

        // As `generateGuarded`: the arguments are evaluated before the `try`.
        let temps = operands |> List.map (fun a -> freshName "__farg", a)

        for tmp, arg in temps do
            generateBindingValue ctx (DeclareAndAssign(typeToString arg.Type, tmp)) arg

        let tempEmitters =
            temps |> List.map (fun (tmp, _) -> fun (c: CodegenContext) -> append c tmp)

        let writeCall (c: CodegenContext) =
            match receiver with
            | Some _ ->
                append c $"%s{fst temps.Head}.%s{methodName}(%s{bindMark (Some meta)}"
                writeArgs c tempEmitters.Tail
            | None ->
                append c $"%s{clrTypeSpelling clrType}.%s{methodName}(%s{bindMark (Some meta)}"
                writeArgs c tempEmitters

            append c ")"

        emitGuard ctx target expr.Type meta.Exceptions (fun c okOf ->
            indent c

            if outs.Form = OutTuple && not outs.KeepsReturn then
                writeCall c
                appendLine c ";"
                indent c
                appendLine c (okOf outValue)
            else
                let tmp = freshName "__ok"
                append c $"var %s{tmp} = "
                writeValue c writeCall
                appendLine c ";"
                indent c
                appendLine c (okOf tmp))

    outValue

/// The C# class of the module `modName`.
/// The type arguments a C# name or type writes out, `M<A, B<C, D>>` to
/// `[A; B<C, D>]`: the pieces between its first `<` and its last `>`, split at
/// the commas outside any nested `<...>` or `(...)`. Empty for a name with
/// none.
and private writtenTypeArgs (text: string) : string list =
    match text.IndexOf '<' with
    | -1 -> []
    | i ->
        let inner = text.Substring(i + 1, text.LastIndexOf '>' - i - 1)
        let pieces = ResizeArray<string>()
        let mutable depth = 0
        let mutable start = 0

        for j in 0 .. inner.Length - 1 do
            match inner[j] with
            | '<' | '(' -> depth <- depth + 1
            | '>' | ')' -> depth <- depth - 1
            | ',' when depth = 0 ->
                pieces.Add(inner.Substring(start, j - start).Trim())
                start <- j + 1
            | _ -> ()

        pieces.Add(inner.Substring(start).Trim())
        List.ofSeq pieces

/// The binding check's mark for a `Colour.Lift` of a function whose C#
/// delegate type is `delegateText`: the overload for its shape, at its type
/// arguments.
and private liftMark (delegateText: string) : string =
    if not DotNetInterop.DocId.checkBinding then
        ""
    else
        let typeArgs = writtenTypeArgs delegateText
        let bare = match delegateText.IndexOf '<' with -1 -> delegateText | i -> delegateText.Substring(0, i)
        let shape = if bare.EndsWith "Action" then "System.Action" else "System.Func"

        let identity =
            match DotNetInterop.resolveLift shape typeArgs.Length with
            | Ok m -> DotNetInterop.DocId.ofMethod m
            | Error reason -> $"unresolved (%s{reason})"

        let marked = identity :: List.map markedType typeArgs |> String.concat "|"
        $"/*@bind %s{marked}*/"

/// The binding check's mark for a static call. A call the checker built with
/// no resolved method is resolved here by its type, name and arguments, and
/// marked with the type arguments its name writes out.
and private staticCallMark (clrType: string) (methodName: string) (args: TypedExpr list) (meta: DotNetMethodMetadata option) : string =
    match meta with
    | Some _ -> bindMark meta
    | None when DotNetInterop.DocId.checkBinding ->
        let typeArgs = writtenTypeArgs methodName |> List.map markedType

        let identity =
            match DotNetInterop.resolveNamedStatic clrType methodName (args |> List.map (fun a -> a.Type)) with
            | Ok m -> DotNetInterop.DocId.ofMethod m
            | Error reason -> $"unresolved (%s{reason})"

        let marked = identity :: typeArgs |> String.concat "|"
        $"/*@bind %s{marked}*/"
    | None -> ""

/// The binding check's mark for the `Bjoml.Foreign.Of` that awaits an
/// `#:async` call: the overload the task type of the resolved method
/// chooses, and the awaited type for a generic one.
and private foreignOfMark (meta: DotNetMethodMetadata option) : string =
    if not DotNetInterop.DocId.checkBinding then
        ""
    else
        let identity, typeArgs =
            match meta with
            | Some({ Member = Some(:? System.Reflection.MethodInfo as m) } as meta) ->
                match DotNetInterop.resolveForeignOf m.ReturnType with
                | Ok ofMethod when ofMethod.IsGenericMethodDefinition ->
                    DotNetInterop.DocId.ofMethod ofMethod, [ markedType (typeToString meta.ReturnType) ]
                | Ok ofMethod -> DotNetInterop.DocId.ofMethod ofMethod, []
                | Error reason -> $"unresolved (%s{reason})", []
            | _ -> "unresolved (no resolved method)", []

        let marked = identity :: typeArgs |> String.concat "|"
        $"/*@bind %s{marked}*/"

/// The binding check's mark for a call of the trait method `methodName`
/// through `dict`, a dictionary of type `iType`:
/// - a dictionary an impl's factory makes, or its singleton `Instance`, has
///   the impl class's type, unless it was moved to a temporary (`hoisted`);
/// - any other is the trait's interface. Only its definition is compared: a
///   dictionary parameter's constructed type is the one it was declared with,
///   and the call's type need not spell its associated types the same way.
and private dictionaryCallMark (dict: TypedExpr) (hoisted: bool) (methodName: Name) (iType: HMType) : string =
    if not DotNetInterop.DocId.checkBinding then
        ""
    else
        let method = (sanitizeName methodName).TrimStart '@'

        match dict.Node with
        | TApply({ Node = TIdent(impl, tArgs) }, _, _)
        | TIdent(impl, tArgs) when (Name.text impl).Contains "::" && not (isModuleQualified (Name.text impl)) && not hoisted ->
            $"/*@bind member %s{method} %s{markedType (implClassOf (Name.text impl) tArgs)}*/"
        | _ -> $"/*@bind memberof %s{method} %s{markedType (typeToString iType)}*/"

/// The binding check's mark for a constructor of the Bjolang type `typeText`
/// (a record, or a union case's class). Empty unless `BJOLANG_CHECK_BINDING=1`.
and private constructorMark (typeText: string) : string =
    if DotNetInterop.DocId.checkBinding then $"/*@bind member .ctor %s{markedType typeText}*/" else ""

/// The C# class a trait impl's `::` name calls into: the part before `::`,
/// without a trailing `.Instance`, with the type arguments on its first
/// portion, as `generateApply` writes `Impl<T>.Instance.method`.
and private implClassOf (name: string) (tArgs: HMType list) : string =
    let portions = name.Substring(0, name.LastIndexOf "::").Split('.') |> List.ofArray

    let portions =
        match List.rev portions with
        | "Instance" :: rest when not rest.IsEmpty -> List.rev rest
        | _ -> portions

    let typeArgs =
        if tArgs.IsEmpty then ""
        else "<" + (tArgs |> List.map elementTypeToString |> String.concat ", ") + ">"

    sanitizeIdent portions.Head + typeArgs
    + (portions.Tail |> List.map (fun p -> "." + sanitizeIdent p) |> String.concat "")

and private moduleClassOf (modName: string) =
    if Naming.isModuleKey modName then
        moduleClassReference $"%s{Naming.namespaceOfKey modName}.%s{moduleClassName modName}"
    else
        moduleClassName modName

/// Fully qualifies a module-level binding.
and private qualifiedName (ctx: CodegenContext) (key: Name) =
    let name = Name.text key

    match Map.tryFind key ctx.GlobalBindings with
    // If the binding is a standard built-in (from `BjolangRuntime`), we emit its name directly without any class qualification.
    | Some("", member') -> sanitizeIdent (Naming.emittedTypeName (Name.text member'))
    | Some(modName, member') -> $"%s{moduleClassOf modName}.%s{Prelude.moduleMemberName (Naming.emittedTypeName (Name.text member'))}"
    | None ->
        // Handle inline macro expansions: if the name is formatted as `Class::name`, we split it and qualify the method call with the class name.
        match name.LastIndexOf "::" with
        | i when i > 0 && isModuleQualified name ->
            let cls = moduleClassReference (name.Substring(0, i))
            $"%s{cls}.%s{Prelude.moduleMemberName (name.Substring(i + 2))}"
        | _ ->
            // The suspending copy of an import, made in the imported module:
            // no import names it, so it lives where the function it copies does.
            let copied = name.Substring(0, max 0 (name.Length - (Naming.suspendingCopy "").Length))

            match Map.tryFind (Name.ofString copied) ctx.GlobalBindings with
            | Some(modName, member') when Naming.isSuspendingCopy name && modName <> "" ->
                $"%s{moduleClassOf modName}.%s{Prelude.moduleMemberName (Naming.emittedTypeName (Naming.suspendingCopy (Name.text member')))}"
            | _ -> sanitizeIdent (Naming.emittedTypeName name)

/// A closed dictionary as a field of the literal holder, and the name the use
/// site reads it by.
///
/// The factory call is written as `generateApply` writes it anywhere else, into
/// a scratch builder, and that text is the field's initializer and the key
/// that two uses share it by. A factory among the arguments is hoisted by the
/// same arm, first, so its field is declared earlier in the holder, and C#
/// runs the initializers of a class in the order they are written. The field
/// has the implementation's class type, not the trait's interface, so that a
/// call on it is a call on a sealed class, as the call on `Make(...)` was.
and private hoistDictionary (ctx: CodegenContext) (expr: TypedExpr) (target: TypedExpr) (args: TypedExpr list) : string =
    let name, tArgs =
        match target.Node with
        | TIdent (n, t) -> Name.text n, t
        | _ -> failwith "internal error: a dictionary factory is not named"

    let scratch = StringBuilder()
    let inner = { ctx with Builder = scratch; Prelude = None }

    // A field initializer has no line of its own to map, as in `hoistToTemp`.
    let pendingHere = ctx.Line.Pending
    ctx.Line.Pending <- None
    generateApply inner expr target args []
    ctx.Line.Pending <- pendingHere

    let classPart = name.Substring(0, name.IndexOf "::")
    let tyArgsStr = tArgs |> List.map elementTypeToString |> String.concat ", "
    let csType = $"%s{sanitizeIdent classPart}<%s{tyArgsStr}>"
    hoistLiteral ctx "Dict" classPart csType (scratch.ToString())

/// Evaluates a statement-shaped node into a temporary in the enclosing statement
/// position and yields the temporary's name.
///
/// - A void node is a statement, and yields the unit: C# has no value of it.
and private hoistToTemp (ctx: CodegenContext) (prelude: ResizeArray<string>) (expr: TypedExpr) : string =
    if isVoidName expr then unitValue else

    let tmp = freshName "__hoist"
    let scratch = StringBuilder()
    let inner = { ctx with Builder = scratch; Prelude = None }

    // Hoisted statements are generated before their enclosing statement, but 
    // evaluated in the opposite order. To prevent them from corrupting the 
    // source mapping, we temporarily clear the pending directive while generating 
    // hoisted code, then restore it afterward.
    let pendingHere = ctx.Line.Pending
    ctx.Line.Pending <- None

    if isVoidType expr.Type then
        // Whatever follows in the enclosing expression still has to run, so this
        // is an intermediate statement rather than a block's last word.
        generateBlock inner Effect expr
    else
        generateBindingValue inner (DeclareAndAssign(typeToString expr.Type, tmp)) expr

    // Anything the node hoisted in turn is already inside `scratch`, ahead of the
    // node's own statements, so appending as one unit preserves the order.
    prelude.Add(scratch.ToString())
    ctx.Line.Pending <- pendingHere
    if isVoidType expr.Type then unitValue else tmp

/// A hoisted form, as the C# expression that reads its value.
///
/// The body becomes a static method of the literal holder class, and its value
/// is kept in a `StrongBox` field, filled the first time the form is read. A
/// box rather than the value itself, so that "not computed yet" is `null`
/// whatever the value's type.
///
/// Not a field initializer like the other hoisted literals. Field initializers
/// all run together, on the first read of any field of the class, so every
/// hoisted form in the program would run when the first keyword was read; and a
/// class whose initializer threw is broken for good. Here a body that throws
/// leaves the field empty, and the next evaluation tries again, which is what
/// the form would have done unhoisted.
///
/// Two threads reaching the form for the first time together may both run the
/// body. The first to store its value wins and the other value is dropped; the
/// promise the form's name makes, that the body has no effects worth repeating,
/// is what makes that harmless.
///
/// Two forms whose bodies generate the same code share one field. Their
/// `#line` directives are left out of the comparison, so that the same form
/// written twice, or reached through two copies of a function, is one value.
and private hoistForm (ctx: CodegenContext) (expr: TypedExpr) (body: TypedExpr) : string =
    let resultType = typeToString expr.Type
    let scratch = StringBuilder()

    // A method of its own: nothing around the form is in scope in it, and
    // `HoistCheck` has made sure the body needs nothing that is.
    let inner =
        { ctx with
            Builder = scratch
            Prelude = None
            Loop = None
            InSeq = false
            ReturnsVoid = false
            Returns = Map.empty
            Joins = Map.empty
            InTry = false
            TypeParams = Set.empty
            SelfCall = None
            IndentLevel = 3 }

    // As in `hoistToTemp`: this is generated out of order, so the directive
    // owed to the line being written must not land inside it.
    let pendingHere = ctx.Line.Pending
    let mappedHere = ctx.Line.Mapped
    ctx.Line.Pending <- None
    ctx.Line.Mapped <- false
    generateBlock inner Return body
    ctx.Line.Pending <- pendingHere
    ctx.Line.Mapped <- mappedHere

    let bodyText = scratch.ToString()

    let key =
        let lines =
            bodyText.Split('\n')
            |> Array.filter (fun l -> not (l.TrimStart().StartsWith "#line"))
        "hoist:" + resultType + "\n" + String.concat "\n" lines

    let table = ctx.Literals

    let name =
        match table.Fields.TryGetValue key with
        | true, existing -> existing
        | _ ->
            let wanted = literalFieldBase "Hoist" ""
            let mutable field = wanted
            let mutable n = 2

            while not (table.Taken.Add field) do
                field <- $"%s{wanted}_%d{n}"
                n <- n + 1

            table.Fields[key] <- field

            let box = $"System.Runtime.CompilerServices.StrongBox<%s{resultType}>"
            let pad = "        "

            table.Decls.Add(
                String.concat
                    "\n"
                    [ $"private static %s{box}? %s{field}_box;"
                      $"%s{pad}internal static %s{resultType} %s{field} => (%s{field}_box ?? %s{field}_fill()).Value;"
                      $"%s{pad}private static %s{box} %s{field}_fill() {{"
                      $"%s{pad}    var box = new %s{box}(%s{field}_compute());"
                      $"%s{pad}    return System.Threading.Interlocked.CompareExchange(ref %s{field}_box, box, null) ?? box;"
                      $"%s{pad}}}"
                      $"%s{pad}private static %s{resultType} %s{field}_compute() {{"
                      bodyText.TrimEnd('\n', '\r')
                      $"%s{pad}}}"
                      "#line hidden" ]
            )

            field

    $"%s{literalHolderClass}.%s{name}"

/// Emits the operands of a single construct, preserving left-to-right evaluation.
///
/// Hoisting a node out of the middle of an operand list moves its evaluation
/// earlier, so every operand up to and including the last hoisted one is pulled
/// into a temporary too, except one that has the same value at any time: a
/// literal, or a name that nothing assigns (see `Assigned`). A loop's slot is
/// assigned only by a jump, which is never inside an operand.
///
/// The list must be given in *source* order; the returned emitters may be used
/// in any order, which is what `TApply`'s keyword branch needs.
and private prepareOperands (ctx: CodegenContext) (operands: TypedExpr list) : (CodegenContext -> unit) list =
    match ctx.Prelude with
    | Some prelude ->
        List.zip operands (hoistedOperands ctx operands)
        |> List.map (fun (operand, hoisted) ->
            if hoisted then
                let tmp = hoistToTemp ctx prelude operand
                fun (c: CodegenContext) -> append c tmp
            else
                fun (c: CodegenContext) -> generateExpr c operand)
    | None -> operands |> List.map (fun operand -> fun (c: CodegenContext) -> generateExpr c operand)

/// Which of its operands `prepareOperands` moves into a temporary, which is
/// declared with the operand's type as `typeToString` spells it.
and private hoistedOperands (ctx: CodegenContext) (operands: TypedExpr list) : bool list =
    match ctx.Prelude with
    | Some _ when operands |> List.exists containsHoist ->
        let lastHoisted =
            operands
            |> List.mapi (fun i e -> i, containsHoist e)
            |> List.filter snd
            |> List.map fst
            |> List.max

        let constant (e: TypedExpr) =
            match e.Node with
            | TInt _
            | TBool _
            | TChar _
            | TString _ -> true
            | TIdent(n, _) -> not (Set.contains n ctx.Assigned)
            | _ -> false

        operands |> List.mapi (fun i operand -> i <= lastHoisted && not (i < lastHoisted && constant operand))
    | _ -> operands |> List.map (fun _ -> false)

/// The positional operands of a call to `target`, each ordinary function that
/// fills a suspending parameter wrapped in `Colour.Lift`.
///
/// `unifyEffect` allowed it: a procedure that never suspends is usable
/// wherever one that may is expected. But the two are still different C#
/// types, `Func<A,B>` against `Func<A,ValueTask<B>>`, so the delegate has to be
/// wrapped. `Colour.Lift` is an overload family, so the arity and the void
/// case are chosen by C#'s own overload resolution rather than by anything
/// here counting parameters.
///
/// Only positional arguments, because they are what `target`'s arrow lists
/// in order. A keyword argument, a record field and a return value are
/// wrapped in inference instead, by `InferExpr.bridgeToSuspending`.
and private liftedOperands
    (target: TypedExpr)
    (args: TypedExpr list)
    (emitters: (CodegenContext -> unit) list)
    : (CodegenContext -> unit) list =
    let paramTypes =
        match target.Type with
        | TFun(ps, _, _) -> ps
        | _ -> []

    emitters
    |> List.mapi (fun i emit ->
        match List.tryItem i paramTypes, List.tryItem i args with
        | Some wanted, Some arg when TypeVisitor.liftsToSuspending wanted arg.Type ->
            // A lambda is cast to its own delegate type on the way in,
            // because it has none for the overload to be resolved from:
            // `Lift(x => x + 1)` cannot choose between `Func<T,R>` and
            // `Action<T>`. That is the same answer `generateApply` gives a
            // lambda in callee position, for the same reason.
            //
            // Everything else already carries a type — a method group is
            // emitted cast, a local is declared — so adding a second cast
            // would only be noise in the emitted file.
            let cast =
                match arg.Node with
                | TLambda _ -> Some(typeToString arg.Type)
                | _ -> None

            fun c ->
                append c "Bjolang.Runtime.Colour.Lift("
                append c (liftMark (typeToString arg.Type))

                match cast with
                | Some t ->
                    append c $"(%s{t})("
                    emit c
                    append c ")"
                | None -> emit c

                append c ")"
        // A bjoroutine lambda is cast to its delegate type. Without a target
        // type, as for a parameter of a generic method (`Some<T>(T)`), C#
        // gives an `async` lambda the type `Func<Task<T>>`, not
        // `Func<ValueTask<T>>`.
        | _, Some({ Node = TLambda _; Type = TFun(_, _, eff) } as arg) when groundEffect eff = EAsync ->
            fun c ->
                append c $"((%s{typeToString arg.Type})("
                emit c
                append c "))"
        | _ -> emit)

/// The inline form of the call `expr` to `name`, and the C# spelling of its
/// `$E`, when `name` is the runtime builtin. A module binding with the name of
/// a builtin is in `GlobalBindings` under its module, and a local binding with
/// the name of a builtin has been renamed by `AlphaRename`.
///
/// The wrapper call lets C# infer the element type, and the inline form has
/// to write it. When neither the result type nor a list operand gives a
/// concrete element type, the call stays a wrapper call.
and private inlineBuiltinFor
    (ctx: CodegenContext)
    (name: Name)
    (expr: TypedExpr)
    (args: TypedExpr list)
    : (InlinePart list * string) option =
    let runtimeName = builtinNamed ctx name

    let rec elementOf (t: HMType) =
        match eraseNewtypes t with
        | TCon (_, [ elemT ]) -> Some(elementTypeToString elemT)
        | TMeta { Value = Some inner } -> elementOf inner
        | _ -> None

    runtimeName
    |> Option.bind (fun n -> Map.tryFind n inlineBuiltins)
    |> Option.filter (fun parts ->
        parts |> List.filter (function Operand _ -> true | _ -> false) |> List.length = args.Length)
    |> Option.bind (fun parts ->
        if List.contains ResultElement parts then
            elementOf expr.Type
            |> Option.orElse (args |> List.tryPick (fun a -> elementOf a.Type))
            // `new double[][n]` is not C#: an array of arrays puts the length
            // first, `new double[n][]`. Such a call stays the wrapper's.
            |> Option.filter (fun e -> not (runtimeName = Some "make-array" && e.EndsWith "]"))
            |> Option.map (fun e -> parts, e)
        else
            Some(parts, ""))

/// The module function a call of `target` binds to, by module key and name.
/// `None` for any other call, and unless `BJOLANG_CHECK_BINDING=1`.
///
/// - An alias is no `Methods` entry, and is a method if what it names
///   is: a function compiled here, or a method of its module's assembly.
///   Otherwise it names a field, and the call is a delegate's.
/// - The suspending copy of an import is a module function too, found
///   through the function it copies, as `qualifiedName` finds it.
and private moduleFunctionOf (ctx: CodegenContext) (target: TypedExpr) (args: TypedExpr list) (kwArgs: (Name * TypedExpr) list) : (string * Name) option =
    match target.Node with
    | TIdent (name, _) when DotNetInterop.DocId.checkBinding ->
        let copied =
            let text = Name.text name
            Name.ofString(text.Substring(0, max 0 (text.Length - (Naming.suspendingCopy "").Length)))

        let isMethod (modName, member') =
            ctx.LocalFunctions.ContainsKey((modName, member'))
            || (DotNetInterop.resolveModuleFunction
                    modName
                    (Prelude.moduleClrMemberName (Naming.emittedTypeName (Name.text member')))
                    args.Length
                    (not kwArgs.IsEmpty))
                .IsOk

        // `Class::name`, from an inlined body: the module whose
        // qualified class it is, compiled here or imported.
        let qualified =
            match Naming.splitModuleQualified (Name.text name) with
            | Some(qualifier, member') ->
                Seq.append (ctx.LocalFunctions.Keys |> Seq.map fst) DotNetInterop.moduleAssemblies.Keys
                |> Seq.tryFind (fun modName -> Naming.qualifiedModuleClass modName = qualifier)
                |> Option.map (fun modName -> modName, Name.ofString member')
            | None -> None

        match Map.tryFind name ctx.GlobalBindings, Map.tryFind copied ctx.GlobalBindings with
        | _ when qualified.IsSome && isMethod qualified.Value -> qualified
        | Some(modName, member'), _ when modName <> "" && (ctx.Methods.Contains name || isMethod (modName, member')) ->
            Some(modName, member')
        | None, Some(modName, member') when Naming.isSuspendingCopy (Name.text name) && modName <> "" ->
            Some(modName, Name.ofString(Naming.suspendingCopy (Name.text member')))
        | _ -> None
    | _ -> None

/// The binding check's mark for each keyword argument of a call of a module
/// function, written after a `(` around the argument:
/// - `implicit member op_Implicit BjolangRuntime.Option<T>` where the
///   parameter is an `Option`, which the value reaches through the runtime's
///   implicit conversion;
/// - `implicit none` where the parameter is the value's type, or a class it
///   derives from.
/// - Empty for any other callee, and unless `BJOLANG_CHECK_BINDING=1`.
and private keywordMarks (ctx: CodegenContext) (target: TypedExpr) (args: TypedExpr list) (kwArgs: (Name * TypedExpr) list) : string list =
    let options =
        match moduleFunctionOf ctx target args kwArgs with
        | Some(modName, member') ->
            match Map.tryFind (modName, member') ctx.LocalFunctions with
            | Some(_, _, options) -> Some options
            | None ->
                let clrName = Prelude.moduleClrMemberName (Naming.emittedTypeName (Name.text member'))

                match DotNetInterop.resolveModuleFunction modName clrName args.Length true with
                | Ok m ->
                    m.GetParameters()
                    |> Array.filter (fun p ->
                        p.ParameterType.IsGenericType
                        && p.ParameterType.GetGenericTypeDefinition().FullName = "BjolangRuntime+Option`1")
                    |> Array.map (fun p -> p.Name)
                    |> Set.ofArray
                    |> Some
                | Error _ -> None
        | None -> None

    match options with
    | Some options ->
        kwArgs
        |> List.map (fun (kwName, kwExpr) ->
            if options.Contains(keywordParamName (Name.text kwName)) then
                $"/*@bind implicit member op_Implicit BjolangRuntime.Option<%s{markedType (typeToString kwExpr.Type)}>*/"
            else
                "/*@bind implicit none*/")
    | None -> kwArgs |> List.map (fun _ -> "")

/// The binding check's mark for a call of `target`, written after its `(`.
/// Empty unless `BJOLANG_CHECK_BINDING=1`. `args` are the positional
/// arguments, the rest array included.
and private callMark (ctx: CodegenContext) (target: TypedExpr) (args: TypedExpr list) (kwArgs: (Name * TypedExpr) list) : string =
    // The runtime method a builtin call binds to, marked for the binding
    // check. A builtin is a prelude name that is still a method here: a
    // keyword parameter in scope is not renamed, and rebinds it.
    //
    // An alias of a builtin is bound to it by name, and is no `Methods`
    // entry. A renamed keyword local is bound to its `__kwl_` name, which
    // is no builtin.
    let builtinMark =
        match target.Node with
        | TIdent (name, _) when DotNetInterop.DocId.checkBinding ->
            let builtin =
                match Map.tryFind name ctx.GlobalBindings with
                | Some("", member') when Prelude.builtinNames.Contains member' -> Some member'
                | None when ctx.Methods.Contains name && Prelude.builtinNames.Contains name -> Some name
                | None ->
                    match Name.text name with
                    | Naming.RuntimeMethod method -> Some(Name.ofString method)
                    | _ -> None
                | _ -> None

            match builtin with
            | Some member' ->
                let named =
                    (kwArgs |> List.map (fun (k, _) -> keywordParamName (Name.text k)))
                    @ (if not kwArgs.IsEmpty && calleeHasRest ctx.FunMetas target args then [ restParamName ] else [])

                let positional =
                    if named.Length > kwArgs.Length then List.take (args.Length - 1) args else args

                let m =
                    DotNetInterop.resolveBuiltin
                        (sanitizeIdent (Naming.emittedTypeName (Name.text member')))
                        (positional |> List.map (fun a -> a.Type))
                        named

                $"/*@bind %s{DotNetInterop.DocId.ofMethod m}*/"
            | None -> ""
        | _ -> ""

    // The module function a call binds to:
    // - an import, by the ID of the method reflection finds in its module;
    // - a function compiled here, by its class, method name and parameter
    //   count, which tells its two entries apart;
    // - either followed by the type arguments C# is to read or infer.
    let moduleFunction = moduleFunctionOf ctx target args kwArgs

    let functionMark =
        match target.Node, moduleFunction with
        | TIdent (name, tArgs), Some(modName, member') ->
                let clrName = Prelude.moduleClrMemberName (Naming.emittedTypeName (Name.text member'))

                let typeArgs =
                    if not tArgs.IsEmpty then
                        tArgs |> List.map typeArgToString
                    else
                        match ctx.SelfCall with
                        | Some(selfName, selfParams) when selfName = name -> selfParams
                        | _ -> []

                let identity =
                    match Map.tryFind (modName, member') ctx.LocalFunctions with
                    | Some(general, keywordFree, _) ->
                        let count =
                            match keywordFree with
                            | Some count when kwArgs.IsEmpty && args.Length = count -> count
                            | _ -> general

                        $"local %s{moduleClassOf modName} %s{clrName} %d{count}"
                    | None ->
                        match DotNetInterop.resolveModuleFunction modName clrName args.Length (not kwArgs.IsEmpty) with
                        | Ok m -> DotNetInterop.DocId.ofMethod m
                        | Error reason -> $"unresolved ({reason})"

                let marked = identity :: List.map markedType typeArgs |> String.concat "|"
                $"/*@bind %s{marked}*/"
        | _ -> ""

    // A call that is not of a method, marked for the binding check:
    // - a C# local function, by its name, then its type arguments, found
    //   by matching its declared type against the call's;
    // - anything else is a delegate, and the call binds its `Invoke`.
    let delegateMark =
        if not DotNetInterop.DocId.checkBinding then
            ""
        else
            match target.Node with
            | TIdent _ when builtinMark <> "" || moduleFunction.IsSome -> ""
            // A trait's landing pad or factory, `Impl.Instance::method` or
            // `Impl::Make`: a method of the impl class, with the call's
            // type arguments on the class, as the branch below writes it.
            | TIdent (name, tArgs) when (Name.text name).Contains "::" && not (isModuleQualified (Name.text name)) ->
                let text = Name.text name
                let method = text.Substring(text.LastIndexOf "::" + 2)
                $"/*@bind member %s{(sanitizeIdent method).TrimStart '@'} %s{markedType (implClassOf text tArgs)}*/"
            | TIdent (name, _) when ctx.LocalMethods.ContainsKey name ->
                let typeParams, declared = ctx.LocalMethods[name]
                let bound = bindTypeVars Map.empty declared target.Type

                let typeArgs =
                    typeParams
                    |> List.map (fun v ->
                        match Map.tryFind v bound with
                        | Some t -> markedType (typeArgToString t)
                        | None -> "?")

                let identity = $"localfun %s{(sanitizeName name).TrimStart '@'}"
                let marked = identity :: typeArgs |> String.concat "|"
                $"/*@bind %s{marked}*/"
            | _ -> $"/*@bind invoke %s{markedType (typeToString target.Type)}*/"

    builtinMark + functionMark + delegateMark

and private generateApply
    (ctx: CodegenContext)
    (expr: TypedExpr)
    (target: TypedExpr)
    (args: TypedExpr list)
    (kwArgs: (Name * TypedExpr) list)
    : unit =

    match target.Node with
    | TIdent (name, _) when (structCaseTag ctx.Registry expr.Type name).IsSome ->
        append ctx $"{typeToString expr.Type}.{declaredTypeName name}"

        if not args.IsEmpty then
            append ctx "("

            // The case's factory on the union, for the binding check.
            if DotNetInterop.DocId.checkBinding then
                append ctx $"/*@bind member %s{(declaredTypeName name).TrimStart '@'} %s{markedType (typeToString expr.Type)}*/"
            for i, emit in List.indexed (prepareOperands ctx args |> liftedOperands target args) do
                if i > 0 then append ctx ", "
                emit ctx
            append ctx ")"
    | TIdent (name, _) when args.IsEmpty && isNullCase ctx.Registry expr.Type name ->
        append ctx $"(({typeToString expr.Type})null)"
    | TIdent (name, _) when Map.containsKey name ctx.UnionCases ->
        let info = Map.find name ctx.UnionCases
        let typeStr = getUnionTypeString expr.Type info.ParentTypeName

        // Cast to the union, because `new Msg.Job(1)` has the *case* class as
        // its static type and Bjolang says the value is a `Msg`.
        //
        // Free at run time — it is a reference upcast — and almost always
        // redundant, because an assignment or an argument position supplies the
        // target type anyway. It stops being redundant exactly where C# has to
        // *infer* a type from this expression and there is nothing else to
        // infer from: the body of a lambda passed to a generic function.
        // `(list-map (fun (j) (Job j)) xs)` inferred `Func<int, Msg.Job>` and
        // then could not convert the resulting `SchemeList<Msg.Job>`, because
        // C#'s generics are invariant. `(wrap ev (fun (j) (Job j)))` is the
        // same shape, and it is the idiomatic way to write a `choose` branch.
        //
        // In parentheses, because `emitReceiver` writes an application bare:
        // `(T)new T.Case(x).Range` casts the `Range`, not the case.
        let caseClass = $"{typeStr}.{declaredTypeName name}"
        append ctx $"(({typeStr})new {caseClass}(%s{constructorMark caseClass}"
        for i, emit in List.indexed (prepareOperands ctx args |> liftedOperands target args) do
            if i > 0 then append ctx ", "
            emit ctx
        append ctx "))"

    // Unary operators. `(- x)` and `(/ x)` desugar to `negate` and `recip` in
    // the parser, so by the time codegen runs an arithmetic operator is always
    // binary.
    | TIdent (((Name.Is "negate") | (Name.Is "recip") | (Name.Is "bitwise-not")) as name, _) when args.Length = 1 && kwArgs.IsEmpty ->
        let operand = (prepareOperands ctx args).Head
        let constant = isCsConstant args.Head

        match name, unsignedZero expr.Type with
        | (Name.Is "negate"), Some zero ->
            let mark = operatorMark "op_Subtraction" [ expr.Type; expr.Type ] expr.Type
            append ctx $"unchecked(%s{mark}%s{zero} - ("
            operand ctx
            append ctx "))"
        | _ ->
            if constant then append ctx "unchecked("

            castPromoted ctx expr.Type (fun () ->
                let operandType = args.Head.Type

                match name with
                | (Name.Is "negate") -> append ctx ("(" + operatorMark "op_UnaryNegation" [ operandType ] expr.Type + "-(")
                | (Name.Is "recip") -> append ctx ("(" + operatorMark "op_Division" [ operandType; operandType ] expr.Type + "1 / (")
                | _ -> append ctx ("(" + operatorMark "op_OnesComplement" [ operandType ] expr.Type + "~(")

                operand ctx
                append ctx "))")

            if constant then append ctx ")"

    // `(if c #f #t)` at `bool`: see `Simplify.strictNot`.
    | TIdent (name, _) when name = Simplify.strictNot && args.Length = 1 && kwArgs.IsEmpty ->
        let operand = (prepareOperands ctx args).Head
        append ctx ("(" + operatorMark "op_LogicalNot" [ args.Head.Type ] expr.Type + "!(")
        operand ctx
        append ctx "))"

    | TIdent (name, _) when Map.containsKey name infixOperators && args.Length = 2 && kwArgs.IsEmpty ->
        if (Name.text name = "/" || Name.text name = "%") && isZeroLiteral args[1] && isCsConstant args[0]
           && NumericLiteral.settled expr.Type <> TypeConstants.doubleType then
            codegenError args[1].Range $"a constant integer divided by zero, which always throws."

        let emitters = prepareOperands ctx args
        let constant = List.forall isCsConstant args

        if constant then append ctx "unchecked("

        castPromoted ctx expr.Type (fun () ->
            let op = infixOperators[name]
            append ctx $"(%s{operatorMark operatorMetadataNames[op] [ args[0].Type; args[1].Type ] expr.Type}"
            emitters[0] ctx
            append ctx $" %s{op} "
            emitters[1] ctx
            append ctx ")")

        if constant then append ctx ")"

    | TIdent (name, _) when List.contains (Name.text name) [ "<"; ">"; "<="; ">=" ] && args.Length = 2 && kwArgs.IsEmpty ->
        let emitters = prepareOperands ctx args
        append ctx $"(%s{operatorMark operatorMetadataNames[Name.text name] [ args[0].Type; args[1].Type ] expr.Type}"
        emitters[0] ctx
        append ctx $" %s{Name.text name} "
        emitters[1] ctx
        append ctx ")"

    // A built-in `Result` constructor, applied. The struct has static factories
    // rather than nested case classes, so the closed generic type is named and
    // the case is a method on it.
    | TIdent (((Name.Is "Ok") | (Name.Is "Err")) as name, _) when
        not (Map.containsKey name ctx.UnionCases) && args.Length = 1 && kwArgs.IsEmpty
        ->
        append ctx $"%s{typeToString expr.Type}.%s{Name.text name}("
        (prepareOperands ctx args |> liftedOperands target args).Head ctx
        append ctx ")"

    | TIdent (name, _) when kwArgs.IsEmpty && (inlineBuiltinFor ctx name expr args).IsSome ->
        let parts, element = (inlineBuiltinFor ctx name expr args).Value
        let emitters = prepareOperands ctx args

        for part in parts do
            match part with
            | Literal s -> append ctx s
            | ResultElement -> append ctx element
            | Operand i ->
                append ctx "("
                emitters[i] ctx
                append ctx ")"

    // `(choose a b)` and `(choose a b c)`: the runtime's two- and three-branch
    // overloads, with no array. The rest parameter arrives as one array
    // (`Inference` gathers it), and the array form costs the array and a
    // `ChooseEvent` where these cost one object. The type argument is written
    // because C# infers it badly from events whose static types are classes
    // that implement more than one `IEvent`.
    | TIdent (name, _) when
        kwArgs.IsEmpty
        && builtinNamed ctx name = Some "choose"
        && (smallChoice args).IsSome
        && (eventElement expr.Type).IsSome
        ->
        let items = (smallChoice args).Value
        let emitters = prepareOperands ctx items
        let element = typeArgToString (eventElement expr.Type).Value
        append ctx $"%s{qualifiedName ctx name}<%s{element}>("

        if DotNetInterop.DocId.checkBinding then
            let overload = DotNetInterop.resolveBuiltin "choose" (items |> List.map (fun i -> i.Type)) []
            append ctx $"/*@bind %s{DotNetInterop.DocId.ofMethod overload}|%s{markedType element}*/"

        for i, emit in List.indexed emitters do
            if i > 0 then append ctx ", "
            emit ctx

        append ctx ")"

    // `(sync (choose (wrap e0 f0) (wrap e1 f1)))`, with two to four branches,
    // and the same under `sync/blocking`: one `WrapChooseOnce` event in place
    // of the `choose` and its `WrapEvent`s. The event comes from a free slot
    // of the thread and goes back when it is published, and the pooled sync
    // state keeps its sink, so a warm sync allocates nothing. `select`
    // expands to this form. The events and functions are evaluated in the
    // order written, as before.
    | TIdent (name, _) when
        kwArgs.IsEmpty
        && (builtinNamed ctx name = Some "sync" || builtinNamed ctx name = Some "sync/blocking")
        && (wrapChoice ctx args).IsSome
        ->
        let branches, elements, result = (wrapChoice ctx args).Value
        let typeArgs = elements @ [ result ] |> List.map typeArgToString |> String.concat ", "
        let operands = branches |> List.collect (fun (ev, f) -> [ ev; f ])

        let lowered =
            { args.Head with
                Node = TForeignStaticCall("Bjoml.Cml", $"WrapChooseOnce<%s{typeArgs}>", operands, None) }

        generateApply ctx expr target [ lowered ] []

    // `(sync (chan-send ch v))` is `(chan-put ch v)`: the same handover,
    // raced against the same token, without the send event that `sync` would
    // only take apart again. Written this way, a program gets that without
    // having to know `chan-put`. A send event that reaches `sync` any other
    // way (a variable, a `wrap`, a `choose`) is an event as before.
    | TIdent (name, _) when
        kwArgs.IsEmpty
        && builtinNamed ctx name = Some "sync"
        && builtinNamed ctx (Name.ofString "chan-put") = Some "chan-put"
        && (directSend ctx args).IsSome
        ->
        let sendTarget, ch, value = (directSend ctx args).Value

        let putTarget =
            { sendTarget with
                Node =
                    (match sendTarget.Node with
                     | TIdent(_, tArgs) -> TIdent((Name.ofString "chan-put"), tArgs)
                     | other -> other)
                Type = TFun([ ch.Type; value.Type ], expr.Type, EAsync) }

        generateApply ctx expr putTarget [ ch; value ] []

    // `clr-eq` is C# `==` and nothing else. `=` never reaches codegen as an
    // identifier — it is a trait method — so this arm is what makes the `Eq`
    // implementation for a primitive type compile to the operator rather than
    // to a comparer call.
    | TIdent ((Name.Is "clr-eq"), _) when args.Length = 2 && kwArgs.IsEmpty ->
        let emitters = prepareOperands ctx args
        append ctx ("(" + operatorMark "op_Equality" [ args[0].Type; args[1].Type ] expr.Type)
        emitters[0] ctx
        append ctx " == "
        emitters[1] ctx
        append ctx ")"

    // `=` at a union with no `Eq` impl of its own is the blanket impl, which is
    // `clr-equals`: `EqualityComparer<T>.Default.Equals`, an interface call.
    // When one side is a case without fields, the comparison is a test for
    // that case. It is written as the pattern a `match` writes for the case:
    // a tag, a type or `null`. The case has no effect, so only the other side
    // is evaluated.
    | TIdent ((Name.Is "clr-equals"), _) when
        args.Length = 2
        && kwArgs.IsEmpty
        && args |> List.exists (fun a -> (nullaryCaseOf ctx a).IsSome)
        ->
        let caseExpr, other =
            match args with
            | [ a; b ] when (nullaryCaseOf ctx a).IsSome -> a, b
            | [ a; b ] -> b, a
            | _ -> failwith "Internal error: clr-equals takes two arguments"

        let pattern: TypedPattern =
            { Type = caseExpr.Type
              Range = caseExpr.Range
              Node = TPConstruct((nullaryCaseOf ctx caseExpr).Value, []) }

        let emitters = prepareOperands ctx [ other ]
        append ctx "("
        emitters[0] ctx
        append ctx " is "
        generatePattern ctx (ResizeArray()) pattern
        append ctx ")"

    | _ ->
        // The callee is evaluated first, so it joins the operand list in source
        // order ahead of the arguments.
        let calleeIsIdent =
            match target.Node with
            | TIdent _ -> true
            | _ -> false

        let sourceOperands =
            (if calleeIsIdent then [] else [ target ]) @ args @ (kwArgs |> List.map snd)

        let emitters = prepareOperands ctx sourceOperands

        let calleeEmitters, argEmitters =
            if calleeIsIdent then [], emitters else [ emitters.Head ], emitters.Tail

        let positionalEmitters =
            argEmitters |> List.truncate args.Length |> liftedOperands target args

        // A trait method's landing pad, `Trait_Impl<...>.Instance.method`, is
        // written with the impl class's type arguments only: the method's own
        // are not known here. C# infers them from the arguments, and a lambda
        // without parameter types gives it too little when its body returns a
        // lambda (CS0411). So a lambda argument is cast to its delegate type,
        // as `liftedOperands` casts one.
        let positionalEmitters =
            match target.Node with
            | TIdent(name, tArgs) when (Name.text name).Contains("::") && not tArgs.IsEmpty && not (isModuleQualified (Name.text name)) ->
                let paramTypes =
                    match target.Type with
                    | TFun(ps, _, _) -> ps
                    | _ -> []

                // A lambda that `liftedOperands` wraps is cast there already.
                let lifted (i: int) (arg: TypedExpr) =
                    match List.tryItem i paramTypes with
                    | Some wanted -> TypeVisitor.liftsToSuspending wanted arg.Type
                    | None -> false

                List.zip args positionalEmitters
                |> List.mapi (fun i (arg, emit) ->
                    match arg.Node with
                    | TLambda _ when not (lifted i arg) ->
                        fun (c: CodegenContext) ->
                            append c $"((%s{typeToString arg.Type})("
                            emit c
                            append c "))"
                    | _ -> emit)
            | _ -> positionalEmitters

        // A lambda is cast to its own delegate type, as `lifted` casts one. A
        // keyword parameter whose default C# cannot hold as a constant is an
        // `Option`, which a typed value reaches through the runtime's implicit
        // conversion; a bare lambda has no type to convert from, and
        // `f(__kw_p: (d) => …)` is CS1660.
        let keywordEmitters =
            List.zip (kwArgs |> List.map snd) (argEmitters |> List.skip args.Length)
            |> List.map (fun (kwExpr, emit) ->
                match kwExpr.Node with
                | TLambda _ ->
                    fun (c: CodegenContext) ->
                        append c $"((%s{typeToString kwExpr.Type})("
                        emit c
                        append c "))"
                | _ -> emit)
            |> List.zip (keywordMarks ctx target args kwArgs)
            |> List.map (fun (mark, emit) ->
                if mark = "" then
                    emit
                else
                    fun (c: CodegenContext) ->
                        append c $"(%s{mark}"
                        emit c
                        append c ")")

        // A call to a bjoroutine is the yield point, and this is where it
        // becomes one. The method returns `ValueTask<T>`, the language says the
        // call has type `T`, and the `await` is the whole of the difference —
        // which is what "suspension is invisible at the call site" means in
        // §1: nothing else about the call is spelled differently.
        //
        // Parenthesised because `await` binds looser than member access, so a
        // bare one would regroup anything the call's value is then used in.
        //
        // A plain `await` of the callee's `ValueTask`. Runtime Async resumes
        // the caller as a continuation of the callee, so it needs no awaiter
        // of its own — unlike a BCL `Task`, where §7.2 makes `Foreign.Of` an
        // emitter obligation.
        let isYieldPoint = callSuspends target.Type

        if isYieldPoint then append ctx "(await "

        let bindMark = callMark ctx target args kwArgs

        match target.Node with
        | TIdent (name, tArgs) ->
            if (Name.text name).Contains("::") && not tArgs.IsEmpty && not (isModuleQualified (Name.text name)) then
                // Trait instance method: "TraitName_Type.Instance::methodName"
                // Split at "::" to insert type args on the class portion.
                let parts = (Name.text name).Split("::")
                let classPart = parts.[0]  // e.g. "Foldable_List.Instance"
                let methodPart = parts.[1] // e.g. "fold"
                let tyArgsStr = tArgs |> List.map elementTypeToString |> String.concat ", "
                // Insert <T> before ".Instance"
                let classPortions = classPart.Split('.')
                if classPortions.Length >= 2 then
                    // className.Instance -> className<T>.Instance
                    append ctx (sanitizeIdent classPortions.[0])
                    append ctx $"<%s{tyArgsStr}>"
                    for i in 1 .. classPortions.Length - 1 do
                        append ctx "."
                        append ctx (sanitizeIdent classPortions.[i])
                else
                    append ctx (sanitizeIdent classPart)
                    append ctx $"<%s{tyArgsStr}>"
                append ctx "."
                append ctx (sanitizeIdent methodPart)
            else
                append ctx (qualifiedName ctx name)
                // A call with arguments normally lets C# infer its type
                // arguments from them. The exception is when a type argument
                // is only mentioned in the return type, which C# cannot infer.
                // Such calls (tracked in `ReturnOnlyGenerics`) must explicitly
                // emit their type arguments. So must a call where it is only
                // mentioned by keyword parameters (`KeywordOnlyGenerics`),
                // since C# does not infer through the `Option` those arrive in.
                //
                // A lambda argument is the other case: an anonymous function
                // whose parameters have no written types contributes nothing to
                // inference, so a call whose arguments are *all* lambdas is as
                // blind as one with no arguments at all. That is what
                // `(make-parameter (fun (s) ...))` is. The same holds for one
                // lambda among other arguments, when its parameters' types are
                // found in none of theirs — `(make-table "t" cols (fun (c) ...))`
                // — while `(list-map (fun (n) ...) xs)` is inferred from `xs`.
                //
                // That comparison is of instantiated types, so it misses a type
                // parameter that only the lambda's parameters mention when its
                // type equals another argument's: `int` for both `T_v` and
                // `T_s` of `fold<T_k, T_v, T_s>(Func<T_k, T_v, T_s, T_s> f,
                // T_s init, Node<T_k> n)`. `LambdaOnlyGenerics` names the
                // callees where that is so, from their schemes.
                let isLambda (a: TypedExpr) = match a.Node with TLambda _ -> true | _ -> false

                let rec bare (t: HMType) =
                    match t with
                    | TMeta { Value = Some v } -> bare v
                    | TCon(n, ts) -> TCon(n, List.map bare ts)
                    | TTuple ts -> TTuple(List.map bare ts)
                    | TFun(ps, r, e) -> TFun(List.map bare ps, bare r, e)
                    | other -> other

                let rec occursIn (t: HMType) (within: HMType) =
                    let t = bare t
                    let within = bare within
                    t = within
                    || (match within with
                        | TCon(_, ts) | TTuple ts -> ts |> List.exists (occursIn t)
                        | TFun(ps, r, _) -> ps |> List.exists (occursIn t) || occursIn t r
                        | _ -> false)

                let others = args |> List.filter (isLambda >> not) |> List.map (fun a -> a.Type)

                let onlyLambdas =
                    args
                    |> List.exists (fun a ->
                        isLambda a
                        && (match a.Type with
                            | TFun(ps, _, _) -> ps |> List.exists (fun p -> not (others |> List.exists (occursIn p)))
                            | _ -> false))
                    || (args |> List.exists isLambda && ctx.Registry.LambdaOnlyGenerics.Names name)

                let uninferable =
                    ctx.Registry.ReturnOnlyGenerics.Names name
                    || ctx.Registry.KeywordOnlyGenerics.Names name

                // Keyword arguments do not stop C# reading type arguments —
                // `f<int>(a, __kw_b: c)` is an ordinary call — and a diverging
                // function may perfectly well take one, which `(panic! "..."
                // #:exit-code 404)` does. Nor do they help C# infer any: a
                // generic keyword parameter is an `Option`, reached through an
                // implicit conversion inference does not look through, so the
                // two guesses above reason about the positional arguments alone.
                // A direct recursive call records no type arguments (see
                // `SelfCall`), so it writes the method's own.
                let written =
                    if not tArgs.IsEmpty then
                        tArgs |> List.map typeArgToString
                    else
                        match ctx.SelfCall with
                        | Some(selfName, selfParams) when selfName = name -> selfParams
                        | _ -> []

                if not written.IsEmpty && (uninferable || args.IsEmpty || onlyLambdas) then
                    let tyArgsStr = String.concat ", " written
                    append ctx $"<%s{tyArgsStr}>"
        | TLambda _ ->
            // A lambda literal has no type of its own. C# infers one from an
            // argument or assignment context, but a callee position gives it
            // nothing to infer from and `(x) => { … }(a)` is rejected (CS0149),
            // so the delegate type has to be written out.
            append ctx $"(({typeToString target.Type})("
            calleeEmitters.Head ctx
            append ctx "))"
        // A callee that is not a primary expression, such as the `switch` of a
        // `match` that returns a function, is cast to its delegate type:
        // `x switch { ... }(a)` does not parse, and its arms may be lambdas,
        // which give the switch no type. A name is left bare, since `(f)(a)`
        // parses as a cast; the target may be hoisted into one, so the
        // emitted text decides.
        | _ ->
            let scratch = StringBuilder()
            calleeEmitters.Head { ctx with Builder = scratch }
            let text = scratch.ToString()

            if System.Text.RegularExpressions.Regex.IsMatch(text, @"^[@A-Za-z_][\w.]*$") then
                append ctx text
            else
                append ctx $"(({typeToString target.Type})(%s{text}))"

        append ctx "("
        append ctx bindMark
        if kwArgs.IsEmpty && not (calleeDeclaresKeywords target args) then
            // Nothing can be left out, so nothing has to be named.
            for i, emit in List.indexed positionalEmitters do
                if i > 0 then append ctx ", "
                emit ctx
        else
            // The callee's type is TFun([mandatory..., keyword..., rest?], ret)
            // and `args` is mandatory ++ the rest array — `Inference` gathers
            // rest arguments into one array rather than leaving them spread —
            // so the last positional emitter is the array, and the rest are the
            // mandatory arguments.
            let mandatoryEmitters, restEmitters =
                if calleeHasRest ctx.FunMetas target args && not positionalEmitters.IsEmpty then
                    positionalEmitters |> List.splitAt (positionalEmitters.Length - 1)
                else
                    positionalEmitters, []

            let mutable argIdx = 0

            for emit in mandatoryEmitters do
                if argIdx > 0 then append ctx ", "
                emit ctx
                argIdx <- argIdx + 1

            for (kwName, _), emit in List.zip kwArgs keywordEmitters do
                if argIdx > 0 then append ctx ", "
                // The parameter is declared under `keywordParamName`, so that is
                // what a named argument has to say. Writing the bare name
                // produced C# that named a parameter which does not exist —
                // latent only because nothing in the suite had ever passed a
                // keyword argument rather than relying on its default.
                //
                // One spelling serves both lowerings. A bare value binds to the
                // declared type directly, and to an `Option` of it through the
                // runtime's implicit conversion, so a call site never has to
                // know which the callee chose — which is what lets the choice
                // depend on the default *expression*, a thing no importer can
                // see in a `.dll`.
                append ctx $"%s{keywordParamName (Name.text kwName)}: "
                emit ctx
                argIdx <- argIdx + 1

            for emit in restEmitters do
                if argIdx > 0 then append ctx ", "
                // Named for the same reason the keywords are: an omitted
                // keyword leaves a hole ahead of the array, and a positional
                // argument cannot be placed across one. The callee declares it
                // under this name whenever it has keyword parameters at all —
                // which is exactly when this branch is reached with a rest
                // argument to pass.
                append ctx $"%s{restParamName}: "
                emit ctx
                argIdx <- argIdx + 1
        append ctx ")"
        if isYieldPoint then append ctx ")"

/// Emits the value of a *binding*: a `let`, a `set!`, a hoisted temporary.
///
/// Every `BlockTarget` but `Effect` describes a terminal position, and inside an
/// inlined loop a terminal target ends the loop. A binding is not terminal —
/// whatever follows it still has to run — but it has to name somewhere to put
/// the value, so it uses a terminal-looking target anyway. Hiding the loop is
/// what stops `exitInlineLoop` from emitting a `break` between the binding and
/// its use, which is either a use of an unassigned local or, worse, a loop that
/// silently runs one iteration.
///
/// This was independently the same bug at four sites, so it has a name now.
/// Nothing inside a binding's value can legitimately jump to the enclosing loop:
/// a `TRecur` only ever appears in tail position, and a nested loop brings its
/// own context.
and private generateBindingValue (ctx: CodegenContext) (target: BlockTarget) (value: TypedExpr) : unit =
    generateBlock { ctx with Loop = None; Joins = Map.empty } target value

/// Checks whether `expr` contains a `TRecur` that targets a loop outside `expr`.
and private hasFreeRecur (nestedLoops: int) (expr: TypedExpr) : bool =
    match expr.Node with
    | TRecur(depth, _, args) ->
        depth >= nestedLoops || args |> List.exists (hasFreeRecur nestedLoops)
    | TLoop(members, bodyOpt) ->
        (members |> List.exists (fun m -> hasFreeRecur (nestedLoops + 1) m.Body))
        || (bodyOpt |> Option.exists (hasFreeRecur nestedLoops))
    | TLambda _
    | TSeq _
    | TBjo _ -> false
    | _ -> TypeVisitor.existsChild (hasFreeRecur nestedLoops) expr

/// Checks whether `name` is referenced anywhere inside `expr`, including
/// mutations and local function keyword defaults.
and private mentionsName (name: Name) (expr: TypedExpr) : bool =
    let inKw (fn: LocalFun) =
        fn.KeywordArgs |> List.exists (fun (_, _, d) -> mentionsName name d)

    match expr.Node with
    | TIdent(n, _)
    | TSet(n, _)
    | TRecordSet(n, _)
    | TRecordUpdate(n, _) when n = name -> true
    | TLet(_, _, fn, v, b) -> inKw fn || mentionsName name v || mentionsName name b
    | TLetRec(bindings, b) ->
        (bindings |> List.exists (fun (_, _, fn, v) -> inKw fn || mentionsName name v))
        || mentionsName name b
    | _ -> TypeVisitor.existsChild (mentionsName name) expr

/// Checks whether `expr` is side-effect-free and can be omitted when its
/// binding is unused.
and private isPureUnusedArg (expr: TypedExpr) : bool =
    match expr.Node with
    | TIdent _
    | TInt _
    | TBool _
    | TString _
    | TChar _
    | TKeyword _
    | TSymbol _
    | TLambda _ -> true
    | _ -> false

/// Returns the `LoopName` if `expr` is a straight-line sequence of bindings
/// ending directly in a flat single-member `TLoop` (with no calls to `joinName`
/// ahead of it), so exits from that loop can use `break;` to reach the join.
and private flatTailLoopName (joinName: Name) (expr: TypedExpr) : Name option =
    match expr.Node with
    | TLet(_, false, fn, v, b) when fn = noParams && not (mentionsName joinName v) ->
        flatTailLoopName joinName b
    | TLetMutable(_, v, b)
    | TLetTuple(_, v, b) when not (mentionsName joinName v) ->
        flatTailLoopName joinName b
    | TLoop(members, Some loopBody) ->
        match LoopLowering.flatLoopEntry members loopBody with
        | Some(m, initArgs) when not (initArgs |> List.exists (mentionsName joinName)) ->
            Some m.LoopName
        | _ -> None
    | _ -> None

/// Analyzes whether every reference to `name` in `expr` is a tail-position call
/// with `arity` positional arguments and no keyword arguments.
/// Returns `Some (argLists, crossedTryFinally)` when valid, or `None` if `name`
/// escapes, is called non-tail-recursively, or crosses a method boundary.
and private analyzeJoinCalls (name: Name) (arity: int) (expr: TypedExpr) : (TypedExpr list list * bool) option =
    let combine a b =
        match a, b with
        | Some(a1, t1), Some(a2, t2) -> Some(a1 @ a2, t1 || t2)
        | _ -> None

    let combineAll xs = List.fold combine (Some([], false)) xs

    let rec walk (inTryFinally: bool) (e: TypedExpr) : (TypedExpr list list * bool) option =
        match e.Node with
        | TApply({ Node = TIdent(n, _) }, args, []) when n = name ->
            if args.Length = arity && not (args |> List.exists (mentionsName name)) then
                Some([ args ], inTryFinally)
            else
                None

        | TIf(cond, t, f) ->
            if mentionsName name cond then None
            else combine (walk inTryFinally t) (walk inTryFinally f)

        | TLet(_, _, fn, v, b) ->
            let inKw = fn.KeywordArgs |> List.exists (fun (_, _, d) -> mentionsName name d)
            if inKw || mentionsName name v then None
            else walk inTryFinally b

        | TLetMutable(_, v, b)
        | TLetTuple(_, v, b) ->
            if mentionsName name v then None
            else walk inTryFinally b

        | TLetRec(bindings, b) ->
            let inBindings =
                bindings
                |> List.exists (fun (_, _, fn, v) ->
                    mentionsName name v || (fn.KeywordArgs |> List.exists (fun (_, _, d) -> mentionsName name d)))
            if inBindings then None
            else walk inTryFinally b

        | TMatch(scrutinee, clauses) ->
            let live = liveClauses clauses
            let dead = clauses |> List.filter (fun c -> not (List.exists (fun l -> LanguagePrimitives.PhysicalEquality l c) live))

            if mentionsName name scrutinee
               || (clauses |> List.exists (fun c -> c.Guard |> Option.exists (mentionsName name)))
               || (dead |> List.exists (fun c -> mentionsName name c.Body)) then
                None
            else
                live |> List.map (fun c -> walk inTryFinally c.Body) |> combineAll

        | TDefMatch(_, scrutinee, sequel, arms) ->
            if mentionsName name scrutinee then None
            else (walk inTryFinally sequel) :: (arms |> List.map (fun a -> walk inTryFinally a.Body)) |> combineAll

        | TTryFinally(inner, cleanup) ->
            if mentionsName name cleanup then None
            else walk true inner

        | TLoop(members, Some loopBody) ->
            match LoopLowering.flatLoopEntry members loopBody, LoopLowering.mergedLoopEntry members loopBody with
            | Some(m, initArgs), _ ->
                if initArgs |> List.exists (mentionsName name) then None
                else walk inTryFinally m.Body
            | None, Some(_, initArgs) ->
                if initArgs |> List.exists (mentionsName name) then None
                else members |> List.map (fun m -> walk inTryFinally m.Body) |> combineAll
            | None, None ->
                if mentionsName name e then None else Some([], false)

        | _ ->
            if mentionsName name e then None else Some([], false)

    walk false expr

/// Checks whether every tail path of `expr` leaves without falling through
/// (via a jump to `joinName`, an outer `JumpToLabel`, `TRecur`, `TThrow`, or `TReturn`).
and private alwaysExitsViaJoin (joins: Map<Name, JoinPoint>) (joinName: Name) (expr: TypedExpr) : bool =
    let rec check (e: TypedExpr) =
        match e.Node with
        | TApply({ Node = TIdent(n, _) }, _, []) when n = joinName -> true
        | TApply({ Node = TIdent(n, _) }, _, []) ->
            match Map.tryFind n joins with
            | Some(JumpToLabel _) -> true
            | _ -> false
        | TRecur _
        | TThrow _
        | TReturn _ -> true
        | TIf(_, t, f) -> check t && check f
        | TLet(_, _, _, _, b)
        | TLetMutable(_, _, b)
        | TLetTuple(_, _, b)
        | TLetRec(_, b) -> check b
        | TMatch(_, clauses) -> liveClauses clauses |> List.forall (fun c -> check c.Body)
        | TDefMatch(_, _, sequel, arms) -> check sequel && (arms |> List.forall (fun a -> check a.Body))
        | TLoop(members, Some loopBody) ->
            match LoopLowering.flatLoopEntry members loopBody, LoopLowering.mergedLoopEntry members loopBody with
            | Some(m, _), _ -> check m.Body
            | None, Some _ -> members |> List.forall (fun m -> check m.Body)
            | None, None -> false
        | _ -> false

    check expr

/// Emits a tail call to a join point: either inlines the body directly or
/// stores varying arguments into the join parameter locals and jumps via
/// `break;` or `goto`.
and private generateJoinCall
    (ctx: CodegenContext)
    (target: BlockTarget)
    (name: Name)
    (args: TypedExpr list)
    (join: JoinPoint)
    : unit =
    match join with
    | InlineOnce(ps, lambdaBody) ->
        // Each parameter is a local bound to its argument. One that is the
        // caller's variable is left to Roslyn, whose optimizer keeps such a
        // copy on the stack. An argument the body does not read is evaluated
        // only for its effects.
        for (pName, pType), arg in List.zip ps args do
            if mentionsName pName lambdaBody then
                generateBindingValue ctx (DeclareAndAssign(typeToString pType, sanitizeName pName)) arg
            elif not (isPureUnusedArg arg) then
                generateBindingValue ctx Effect arg

        generateBlock { ctx with Joins = Map.remove name ctx.Joins } target lambdaBody

    | JumpToLabel(paramSlots, label, breakLoopName, gotoUsed, breakUsed) ->
        for slotOpt, arg in List.zip paramSlots args do
            match slotOpt with
            | Some(pName, _) -> generateBindingValue ctx (Assign(sanitizeName pName)) arg
            | None -> ()

        let canBreak =
            match breakLoopName, ctx.Loop with
            | Some targetName, Some { Merged = false; NestedSwitches = 0; Members = [ m ] } when m.LoopName = targetName ->
                true
            | _ -> false

        indent ctx

        if canBreak then
            breakUsed.Value <- true
            appendLine ctx "break;"
        else
            gotoUsed.Value <- true
            appendLine ctx $"goto %s{label};"

/// Emits one statement, giving `generateExpr` somewhere to hoist statement-shaped
/// operands to. The statement is built into a scratch buffer first so that the
/// hoisted statements can be written ahead of it — including ahead of its indent.
and private emitStatement (ctx: CodegenContext) (build: CodegenContext -> unit) : unit =
    let prelude = ResizeArray<string>()
    let scratch = StringBuilder()

    build { ctx with Builder = scratch; Prelude = Some prelude }

    for stmt in prelude do
        ctx.Builder.Append(stmt) |> ignore

    ctx.Builder.Append(scratch) |> ignore

and generateBlock (ctx: CodegenContext) (target: BlockTarget) (expr: TypedExpr) : unit =
    lineDirective ctx expr.Range

    match expr.Node with
    | TRecur (depth, index, args) -> generateRecur ctx target expr depth index args

    | TApply ({ Node = TIdent (n, _) }, args, []) when Map.containsKey n ctx.Joins ->
        generateJoinCall ctx target n args ctx.Joins[n]

    | TLoop (members, bodyOpt) ->
        match bodyOpt with
        | Some body ->
            // Check if this is a single-entry flat loop (like a named-let):
            // A single member whose loop name is immediately called with initial arguments in `body`,
            // and the loop name is not referenced as a first-class value or called non-tail-recursively.
            let flatLoopInfo = LoopLowering.flatLoopEntry members body

            // The same recognition for a group of *several* members: a level
            // of a `(loop ...)` that holds a `(:subloop ...)` form that leaves
            // outward or yields, whose members are the level's and the form's
            // (see `LoopDesugar.staysInGroup`), or a mutually recursive
            // named let. `LetRecify` has already split a loop's finish member
            // into an SCC of its own, so the group reaching here is entered by
            // a call to one of its members. A level without a form is a group
            // of one, and takes the flat path above.
            //
            // Inlining it rather than emitting a local function is what lets a
            // `yield` inside a nested loop land in the enclosing iterator
            // method — a local function may not `yield return` — and it saves a
            // function and its closure over the captured locals besides.
            let mergedInlineInfo = LoopLowering.mergedLoopEntry members body

            match flatLoopInfo with
            | Some (member_, initArgs) ->
                // Flat loop path: emit slot variables, evaluate initial args, and run while(true) inline!
                //
                // Each slot is declared with its start value, in order. A start
                // value is an expression outside the loop's members, so it
                // cannot read a slot, and it needs no temporary.
                for (slotName, slotType), arg in List.zip member_.Slots initArgs do
                    emitStatement ctx (fun c ->
                        indent c
                        append c $"{typeToString slotType} {sanitizeName slotName} = "
                        generateExpr c arg
                        appendLine c ";")

                // A vector part before the scalar loop, if the loop has one:
                // see `findVectorLoops`.
                match ctx.VectorLoops.TryGetValue member_.LoopName with
                | true, v -> emitVectorLoop ctx v
                | _ -> ()

                emitStringBounds ctx member_

                let loopTarget =
                    match target with
                    | DeclareAndAssign (varType, varName) ->
                        indent ctx; appendLine ctx $"{varType} {varName};"
                        Assign varName
                    // The loop's own value is dropped, but its body still has to
                    // leave the `while (true)` when it stops jumping — which is
                    // exactly what `Discard` means inside an inlined loop.
                    | Effect -> Discard
                    | _ -> target

                let exitLabel = freshName "__exit"
                let exitLabelUsed = ref false
                let topLabel = topLabelFor members

                let inner =
                    { ctx with
                        Loop =
                            Some
                                { Members = members
                                  Merged = false
                                  StateVar = ""
                                  NestedSwitches = 0
                                  IsInlineLoop = true
                                  ExitLabel = exitLabel
                                  ExitLabelUsed = exitLabelUsed
                                  TopLabel = topLabel
                                  Outer = ctx.Loop } }

                // Whether the label is needed is only known once the body has
                // been generated, and it has to appear *after* the loop — so
                // the loop is built aside and appended once the answer is in.
                let scratch = StringBuilder()
                let buffered = { inner with Builder = scratch }

                emitTopLabel buffered topLabel
                indent buffered; appendLine buffered "while (true) {"
                withIndent buffered (fun c2 ->
                    emitIterationCopies c2 member_
                    generateBlock c2 loopTarget member_.Body)
                indent buffered; appendLine buffered "}"

                ctx.Builder.Append(scratch) |> ignore

                if exitLabelUsed.Value then
                    // A label needs a statement; an empty one will do.
                    indent ctx; appendLine ctx $"%s{exitLabel}: ;"

                leaveAfterNestedLoop ctx target

            | None ->

            match mergedInlineInfo with
            | Some(entryIdx, initArgs) ->
                // The merged group, emitted here instead of inside a local
                // function of its own. Same `while (true) switch (state)` shape
                // `generateMergedLoop` uses; the difference is only that the
                // slots are locals, the state is a local, and the members'
                // bodies feed the enclosing target rather than a `return`.
                let entry = members[entryIdx]
                let retStr = typeToString entry.RetType

                // Every member feeds the same target, so they still have to
                // agree on a type — the same constraint the function form had,
                // for a different reason.
                for m in members do
                    if typeToString m.RetType <> retStr then
                        codegenError
                            m.Body.Range
                            $"'%s{Name.text entry.LoopName}' and '%s{Name.text m.LoopName}' tail-call each other but return %s{retStr} and %s{typeToString m.RetType}; a merged loop has one return type, so split the group so that they do not tail-call each other"

                // `default!` is not cosmetic. Only the entry member's slots are
                // assigned before the loop; the rest are written by whatever
                // jump enters their member, and C# will not prove that through a
                // `switch` dispatch — `case 1:` is reachable from the initial
                // dispatch with its slots unwritten. As parameters this was free.
                for m in members do
                    for (slotName, slotType) in m.Slots do
                        indent ctx
                        appendLine ctx $"%s{typeToString slotType} %s{sanitizeName slotName} = default!;"

                // A start value is an expression outside the loop's members, so
                // it cannot read a slot: each is assigned directly, in order.
                for (slotName, _), arg in List.zip entry.Slots initArgs do
                    emitStatement ctx (fun c ->
                        indent c
                        append c $"%s{sanitizeName slotName} = "
                        generateExpr c arg
                        appendLine c ";")

                let stateVar = freshName "__state"
                indent ctx
                appendLine ctx $"int %s{stateVar} = %d{entryIdx};"

                let loopTarget =
                    match target with
                    | DeclareAndAssign(varType, varName) ->
                        indent ctx
                        appendLine ctx $"%s{varType} %s{varName};"
                        Assign varName
                    | Effect -> Discard
                    | _ -> target

                let exitLabel = freshName "__exit"
                let exitLabelUsed = ref false
                let topLabel = topLabelFor members

                let inner =
                    { ctx with
                        Loop =
                            Some
                                { Members = members
                                  Merged = true
                                  StateVar = stateVar
                                  // Zero really is the count: the bodies sit
                                  // directly inside the group's dispatch switch,
                                  // so `goto case` is legal from them. Exits go
                                  // through the label instead, which
                                  // `exitInlineLoop` decides from `Merged`.
                                  NestedSwitches = 0
                                  IsInlineLoop = true
                                  ExitLabel = exitLabel
                                  ExitLabelUsed = exitLabelUsed
                                  TopLabel = topLabel
                                  Outer = ctx.Loop } }

                // Buffered, because whether the label is needed is only known
                // once the bodies have been generated.
                let scratch = StringBuilder()
                let buffered = { inner with Builder = scratch }

                emitTopLabel buffered topLabel
                indent buffered
                appendLine buffered $"while (true) switch (%s{stateVar}) {{"

                withIndent buffered (fun c ->
                    for i, member_ in List.indexed members do
                        indent c
                        appendLine c $"case %d{i}: {{"

                        withIndent c (fun cb ->
                            emitIterationCopies cb member_
                            generateBlock cb loopTarget member_.Body)

                        indent c
                        appendLine c "}"

                    indent c
                    appendLine c ("default: throw new Exception(" + exceptionMark () + "\"Unreachable loop state\");"))

                indent buffered
                appendLine buffered "}"

                ctx.Builder.Append(scratch) |> ignore

                if exitLabelUsed.Value then
                    indent ctx
                    appendLine ctx $"%s{exitLabel}: ;"

                leaveAfterNestedLoop ctx target

            | None ->
                // General letrec / mutually-recursive / escaping loop: emit as
                // local functions. A member that is called is one of its name,
                // here or as an entry of a merged group, and has no type
                // parameters.
                let ctx =
                    { ctx with
                        LocalMethods =
                            members |> List.fold (fun acc m -> Map.add m.LoopName ([], TTuple []) acc) ctx.LocalMethods }

                generateLoopGroup ctx members body
                generateBlock ctx target body
        | None ->
            codegenError
                expr.Range
                "internal error: a function-body loop was emitted outside of a function body"

    | TLet (name, isFun, fn, value, body) ->
        // `LetRecify` only emits `ELet` for a singleton component with no
        // self-edge, and `LocalFunPromotion` marks a `TLet` as a function,
        // whose value cannot see its own name. So a function-shaped binding
        // here is always a *non-recursive* local function and needs no loop.
        let asLocalFunction =
            if isFun then
                match value.Node, value.Type with
                | TLambda (_, lambdaBody), TFun (argTypes, retType, _) ->
                    Some(argTypes, retType, lambdaBody)
                | _ -> None
            else
                None

        match asLocalFunction with
        | Some (argTypes, retType, lambdaBody) ->
            let isLoopExit =
                let rec root (n: string) =
                    let stripped = Gensym.baseName n
                    if stripped = n then n else root stripped

                root (Name.text name) = "loopexit"

            let isGenericLocal =
                collectTypeVars value.Type
                |> List.exists (fun v -> not (Set.contains (typeParamKey v) ctx.TypeParams))

            let joinPlan =
                if isLoopExit
                   && fn.KeywordArgs.IsEmpty
                   && fn.RestArg.IsNone
                   && not isGenericLocal
                   && fn.Params.Length = argTypes.Length then
                    analyzeJoinCalls name fn.Params.Length body
                else
                    None

            match joinPlan with
            | Some([], _) ->
                generateBlock ctx target body

            | Some([ _ ], _) when not (hasFreeRecur 0 lambdaBody) ->
                let ps = List.zip fn.Params argTypes
                let bodyCtx = { ctx with Joins = Map.add name (InlineOnce(ps, lambdaBody)) ctx.Joins }
                generateBlock bodyCtx target body

            | Some(argLists, false) ->
                let ps = List.zip fn.Params argTypes

                // A parameter that the body does not read, and that every
                // call gives a pure argument, gets no local.
                let paramSlots =
                    ps
                    |> List.mapi (fun i (pName, pType) ->
                        let argsAtI = argLists |> List.map (fun xs -> xs[i])

                        if not (mentionsName pName lambdaBody) && (argsAtI |> List.forall isPureUnusedArg) then
                            None
                        else
                            Some(pName, pType))

                for slotOpt in paramSlots do
                    match slotOpt with
                    | Some(pName, pType) ->
                        indent ctx
                        appendLine ctx $"%s{typeToString pType} %s{sanitizeName pName} = default!;"
                    | None -> ()

                let sharedTarget =
                    match target with
                    | DeclareAndAssign(varType, varName) ->
                        indent ctx
                        appendLine ctx $"%s{varType} %s{varName} = default!;"
                        Assign varName
                    | other -> other

                let exitsOuter =
                    match ctx.Loop, sharedTarget with
                    | Some { IsInlineLoop = true }, (Assign _ | Discard) -> true
                    | _ -> false

                let alwaysExits = alwaysExitsViaJoin ctx.Joins name body

                let needsSkip =
                    not alwaysExits
                    && sharedTarget <> Return
                    && not exitsOuter

                let breakLoopName =
                    if alwaysExits && not exitsOuter then
                        flatTailLoopName name body
                    else
                        None

                let joinLabel = freshName "__join"
                let gotoUsed = ref false
                let breakUsed = ref false

                let bodyCtx =
                    { ctx with
                        Joins =
                            Map.add
                                name
                                (JumpToLabel(paramSlots, joinLabel, breakLoopName, gotoUsed, breakUsed))
                                ctx.Joins }

                generateBlock bodyCtx sharedTarget body

                if gotoUsed.Value || breakUsed.Value then
                    let endLabel = if needsSkip then Some(freshName "__join_end") else None

                    match endLabel with
                    | Some lbl ->
                        indent ctx
                        appendLine ctx $"goto %s{lbl};"
                    | None -> ()

                    if gotoUsed.Value then
                        indent ctx
                        appendLine ctx $"%s{joinLabel}: ;"

                    generateBlock ctx sharedTarget lambdaBody

                    match endLabel with
                    | Some lbl ->
                        indent ctx
                        appendLine ctx $"%s{lbl}: ;"
                    | None -> ()

            | _ ->
                generateLocalFunction ctx name fn argTypes retType lambdaBody value.Type
                generateBlock (withLocalMethod ctx name value.Type) target body
        | None ->
            if isVoidType value.Type || Name.text name = "_" then
                // `(begin a b)` is `TLet ("_", …, a, b)`: `a` runs, then `b`. The
                // block is not over, so this is an `Effect`, not a `Discard`.
                generateBlock ctx Effect value
                generateBlock ctx target body
            else
                let foldedIntoRecur =
                    if fn <> noParams || ctx.InTry || ctx.Assigned.Contains name then
                        None
                    else
                        let rebuild, last, bound = splitTail body

                        match last.Node with
                        | TRecur(depth, index, args) when not (List.contains name bound) ->
                            match tryOutwardLoop ctx.Loop depth with
                            | Some loop when index < loop.Members.Length ->
                                let member_ = loop.Members[index]
                                let prefixWithoutRecur = rebuild (emptyVoid body.Range)

                                if member_.Slots.Length <> args.Length || mentionsName name prefixWithoutRecur then
                                    None
                                else
                                    let matchingIndices =
                                        args
                                        |> List.indexed
                                        |> List.choose (fun (idx, arg) ->
                                            if mentionsName name arg then Some idx else None)

                                    match matchingIndices with
                                    | [ idx ] ->
                                        let slotOrig, slotType = member_.Slots[idx]

                                        match args[idx].Node with
                                        | TIdent(n, []) when
                                            n = name
                                            && typeToString value.Type = typeToString slotType
                                            && not (mentionsName slotOrig body) ->
                                            let newArgs =
                                                args
                                                |> List.mapi (fun j a ->
                                                    if j = idx then { a with Node = TIdent(slotOrig, []) } else a)

                                            Some(slotOrig, rebuild { last with Node = TRecur(depth, index, newArgs) })
                                        | _ -> None
                                    | _ -> None
                            | _ -> None
                        | _ -> None

                match foldedIntoRecur with
                | Some(slotOrig, newBody) ->
                    let isSelfCopy =
                        match value.Node with
                        | TIdent(v, []) -> sanitizeName v = sanitizeName slotOrig
                        | _ -> false

                    if not isSelfCopy then
                        generateBindingValue ctx (Assign(sanitizeName slotOrig)) value

                    generateBlock ctx target newBody
                | None ->
                    // The body below *is* terminal, and is generated with the loop
                    // still in scope so that a tail call in it still becomes a jump.
                    generateBindingValue ctx (DeclareAndAssign(typeToString value.Type, sanitizeName name)) value
                    generateBlock ctx target body

    | TLetRec (bindings, body) ->
        // A group `LoopLowering` declined to turn into a loop.
        //
        // A function-shaped member becomes a C# local function. They are
        // mutually visible within the block whatever order they are emitted in,
        // which is what a recursive group needs, and it is the only encoding
        // that can carry a keyword or rest parameter — which is one of the
        // reasons the promotion was declined.
        //
        // Anything else is a plain local, declared ahead of the group so that a
        // member can name a sibling, and assigned in source order. Declared
        // ahead of the local functions too: C# refuses a name used above its
        // declaration (CS0841), local function or not.
        let isLocalFunction (_, isFun, _, (value: TypedExpr)) =
            isFun
            && (match value.Node with
                | TLambda _ -> true
                | _ -> false)

        let values = bindings |> List.filter (isLocalFunction >> not)

        let ctx =
            bindings
            |> List.filter isLocalFunction
            |> List.fold (fun c (name, _, _, value) -> withLocalMethod c name value.Type) ctx

        for (name, _, _, value) in values do
            indent ctx
            appendLine ctx $"{typeToString value.Type} {sanitizeName name} = default!;"

        for (name, _, fn, value) in bindings |> List.filter isLocalFunction do
            match value.Node, value.Type with
            | TLambda(_, lambdaBody), TFun(argTypes, retType, _) ->
                generateLocalFunction ctx name fn argTypes retType lambdaBody value.Type
            | _ -> ()

        for (name, _, _, value) in values do
            generateBlock { ctx with Loop = None } (Assign(sanitizeName name)) value
        generateBlock ctx target body

    | TLetMutable (name, value, body) ->
        generateBindingValue ctx (DeclareAndAssign(typeToString value.Type, sanitizeName name)) value
        generateBlock ctx target body

    // Qualified, not bare: `set!` through an alias has to write the original's
    // cell rather than name a field the alias's own class does not have.
    // `AlphaRename` has already made sure no local shares a top-level name, so
    // the lookup cannot capture one.
    | TSet (name, value) ->
        generateBindingValue ctx (Assign(qualifiedName ctx name)) value
        // `set!` itself yields void, so the enclosing target still has to be
        // discharged.
        dischargeVoid ctx target

    // `(record-set! r (f v) ...)`. Qualified for the reason `set!` is: a write
    // through an alias has to reach the original's binding.
    | TRecordSet (name, fields) ->
        let lhs = qualifiedName ctx name

        match fields with
        // One field cannot be reordered against anything, so it is written
        // where it is evaluated.
        | [ (field, value) ] ->
            generateBindingValue ctx (Assign $"%s{lhs}.%s{sanitizeName field}") value

        // Every value is evaluated, left to right, before any of them is
        // written. A value that reads the record therefore sees the state
        // before the form whichever field it reads, rather than a state half
        // way through it.
        | _ ->
            let temporaries =
                fields
                |> List.map (fun (field, value) ->
                    let tmp = freshName "__field"
                    generateBindingValue ctx (DeclareAndAssign(typeToString value.Type, tmp)) value
                    field, tmp)

            for (field, tmp) in temporaries do
                indent ctx
                appendLine ctx $"%s{lhs}.%s{sanitizeName field} = %s{tmp};"

        dischargeVoid ctx target

    // A `#:set` import, applied. The left-hand side is a member access rather
    // than a name, and everything else is `set!`.
    | TDotPropertySet (receiver, propName, value, resolved) ->
        // The receiver is evaluated before the value, as it is written. A
        // temporary only where the receiver needs statements of its own:
        // assigning to `w.Position` reads better than assigning to a member of
        // a name invented for `w`.
        let lhs =
            if containsHoist receiver then
                let tmp = freshName "__target"
                generateBindingValue ctx (DeclareAndAssign(typeToString receiver.Type, tmp)) receiver
                tmp
            else
                let scratch = StringBuilder()
                let inner = { ctx with Builder = scratch; Prelude = None }
                emitReceiver inner receiver (fun c -> generateExpr c receiver)
                scratch.ToString()

        generateBindingValue ctx (Assign $"%s{lhs}.%s{memberMark resolved}%s{propName}") value
        dischargeVoid ctx target

    | TForeignStaticSet (clrType, memberName, value, resolved) ->
        generateBindingValue ctx (Assign $"%s{clrTypeSpelling clrType}.%s{memberMark resolved}%s{memberName}") value
        dischargeVoid ctx target

    // A `#:event` or `#:event-remove` import, applied. The receiver and the
    // handler are evaluated in that order, each into a local, and then:
    //
    //     EventHandler<RoutedEventArgs> __delegate = (__a0, __a1) => __handler(__a0, __a1);
    //     __source.Click += __delegate;
    //
    // and the value is the delegate, which `-=` takes to remove it. The lambda
    // takes its parameter types from the delegate type, and a call of a
    // Bjolang function that returns the unit is a statement, so it fits a
    // delegate that returns void.
    | TEventHandler (receiver, clrType, eventName, delegateType, arity, handler, add) ->
        let owner =
            match receiver with
            | Some recv ->
                let tmp = freshName "__source"
                generateBindingValue ctx (DeclareAndAssign(typeToString recv.Type, tmp)) recv
                tmp
            | None -> clrTypeSpelling clrType

        let handlerName = freshName "__handler"
        generateBindingValue ctx (DeclareAndAssign(typeToString handler.Type, handlerName)) handler

        if add then
            let made = freshName "__delegate"
            let parameters = List.init arity (fun _ -> freshName "__a") |> String.concat ", "
            indent ctx
            appendLine ctx $"%s{typeToString delegateType} %s{made} = (%s{parameters}) => %s{handlerName}(%s{parameters});"
            indent ctx
            appendLine ctx $"%s{owner}.%s{eventName} += %s{made};"
            emitTerminal ctx target delegateType (fun c -> append c made)
        else
            indent ctx
            appendLine ctx $"%s{owner}.%s{eventName} -= %s{handlerName};"
            dischargeVoid ctx target

    // A void method with outs: the call is a statement, and the outs it wrote
    // are the value.
    | TDotMethodCall (_, _, _, Some meta)
    | TForeignStaticCall (_, _, _, Some meta) when isVoidOutCall meta ->
        let value = ref ""

        emitStatement ctx (fun c ->
            indent c

            value.Value <-
                match expr.Node with
                | TDotMethodCall (receiver, methodName, args, _) ->
                    generateOutCall c None expr (Some receiver) "" methodName args meta meta.Outs.Value
                | TForeignStaticCall (clrType, methodName, args, _) ->
                    generateOutCall c None expr None clrType methodName args meta meta.Outs.Value
                | _ -> ""

            appendLine c ";")

        emitTerminal ctx target expr.Type (fun c -> append c value.Value)

    // `(bjo (f x y))` — spawn.
    //
    // The split is the whole content of the form: every operand is bound to a
    // local *here*, in the enclosing block, and the call is rebuilt over those
    // locals inside the spawned lambda. So `(bjo (handle (next-job!)))` runs
    // `next-job!` on this fiber and only `handle` on the new one. If the
    // operands ran in the child, every spawn would race and evaluation order
    // would depend on the scheduler.
    //
    // The callee is left alone when it is a plain name: a static method is not
    // an expression and has nothing to evaluate. Anything else — a local
    // holding a lambda, a field — is bound like an argument.
    //
    // Rebuilding the call rather than emitting it by hand is what keeps every
    // call shape working: keyword arguments, a rest parameter, an operator, a
    // trait method, and the `await` a bjoroutine callee needs all come from the
    // ordinary emitter.
    | TBjo(call, kind) ->
        let bindOperand (operand: TypedExpr) : TypedExpr =
            let tmp = freshBinding "__bjo"
            generateBindingValue ctx (DeclareAndAssign(typeToString operand.Type, Name.text tmp)) operand
            { operand with Node = TIdent(tmp, []) }

        // `ValueTask<void>` is not a type. A call that yields nothing yields
        // the unit, which is what the promise then carries.
        let payload =
            if isVoidType call.Type then "Bjoml.Unit" else typeToString call.Type

        // One entry point per kind, rather than one entry point and a flag, so
        // that the generated C# says which of the four the source wrote. All
        // four take the same lambda; what differs is whether the current scope
        // waits for the fiber, only cancels it, or never hears about it.
        let entryPoint =
            match kind with
            | Ast.SpawnScoped -> "BjolangRuntime.ScopeSpawn"
            | Ast.SpawnUnit -> "BjolangRuntime.ScopeSpawnUnit"
            | Ast.SpawnDaemon -> "BjolangRuntime.ScopeSpawnDaemon"
            | Ast.SpawnDetached -> "BjolangRuntime.ScopeSpawnDetached"

        // Explicit type argument: BjoML's own docs warn that C# cannot infer the
        // result of an async lambda, and this is exactly that call. The three
        // `Unit`-returning forms still need it, because the payload is the
        // *call's* type and not the form's.
        match call.Node with
        | TApply(callee, args, kwArgs) ->
            let boundCallee =
                match callee.Node with
                | TIdent _ -> callee
                | _ -> bindOperand callee

            let boundArgs = args |> List.map bindOperand
            let boundKwArgs = kwArgs |> List.map (fun (n, e) -> n, bindOperand e)
            let spawned = { call with Node = TApply(boundCallee, boundArgs, boundKwArgs) }

            // A module bjoroutine returns a `ValueTask`, so the lambda can
            // return the call's value task as it is, and the fiber settles
            // from it. An `async` lambda around the call is one more async
            // frame, which a parked fiber keeps.
            //
            // - Only a module bjoroutine: a builtin or a `def` that holds a
            //   function can run other code first, so those keep the `async`
            //   lambda.
            // - The emitted call must be only `(await f(a, b))` over the bound
            //   locals.
            let direct =
                match boundCallee.Node with
                | TIdent(name, _) when
                    Set.contains name ctx.Methods
                    && Set.contains name ctx.ModuleFunctions
                    && builtinNamed ctx name = None
                    && (match Map.tryFind name ctx.GlobalBindings with
                        | Some(modName, _) -> modName <> ""
                        | None -> false)
                    ->
                    let scratch = StringBuilder()
                    generateExpr { ctx with Builder = scratch; Prelude = None } spawned
                    let text = scratch.ToString()
                    let prefix = "(await "

                    // The first parenthesis must close at the last character,
                    // so that the await is the whole of the expression.
                    let closesAtEnd () =
                        let mutable depth = 0
                        let mutable firstClose = -1
                        for i in 0 .. text.Length - 1 do
                            if firstClose < 0 then
                                match text[i] with
                                | '(' -> depth <- depth + 1
                                | ')' ->
                                    depth <- depth - 1
                                    if depth = 0 then firstClose <- i
                                | _ -> ()
                        firstClose = text.Length - 1

                    if text.StartsWith prefix
                       && text.EndsWith ")"
                       && not (text.Substring(prefix.Length).Contains "await")
                       && closesAtEnd ()
                    then
                        Some(text.Substring(prefix.Length, text.Length - prefix.Length - 1))
                    else
                        None
                | _ -> None

            emitTerminal ctx target expr.Type (fun c ->
                match direct with
                | Some call -> append c $"%s{entryPoint}<%s{payload}>(() => %s{call})"
                | None ->
                    append c $"%s{entryPoint}<%s{payload}>(async () => "
                    generateExpr c spawned
                    append c ")")

        // Any other form — `(bjo (let () (work) (more) 1))` — has no operands
        // to split from a call, so the whole of it runs in the fiber, as the
        // body of a block lambda. It is a method of its own, as a lambda's
        // body is: its statements have a place to go, and a loop or a `seq`
        // around the spawn is not its.
        | _ ->
            emitTerminal ctx target expr.Type (fun c ->
                append c $"%s{entryPoint}<%s{payload}>(async () => {{\n"
                let inner = { c with Prelude = None; Loop = None; Joins = Map.empty; InTry = false; InSeq = false; ReturnsVoid = false }
                withIndent inner (fun b -> generateBlock b Return call)
                indent c
                append c "})")

    // `(task->event (fetch url))` — the event of making the call, not the call.
    //
    // The arguments are bound here, for the reason `bjo`'s are and one more:
    // the lambda runs at every sync, and `guard` may sync the same event twice,
    // so an argument emitted inside it would be evaluated again each time.
    // Bound out here it is evaluated once, where it is written.
    //
    // The token parameter is the branch's, not the ambient one — that is the
    // whole difference from an ordinary `#:async` call. `TaskEvent` links the
    // two, so the work stops when either the branch loses or the scope is
    // cancelled.
    | TTaskEvent (receiver, clrType, methodName, args, payload, awaitIsVoid) ->
        let bind (e: TypedExpr) =
            let tmp = freshName "__task"
            generateBindingValue ctx (DeclareAndAssign(typeToString e.Type, tmp)) e
            tmp

        // The receiver is bound first and for the same reason as the arguments:
        // it is evaluated where the form stands, and the lambda below runs once
        // per sync.
        let boundReceiver = receiver |> Option.map bind
        let boundArgs = args |> List.map bind

        let tok = freshName "__tok"
        let payloadStr = typeToString payload

        emitTerminal ctx target expr.Type (fun c ->
            let argList = String.concat ", " (boundArgs @ [ tok ])

            let callee =
                match boundReceiver with
                | Some recv -> recv
                | None -> clrType

            let call = $"%s{callee}.%s{methodName}(%s{argList})"

            append c $"BjolangRuntime.TaskEvent<%s{payloadStr}>("

            if awaitIsVoid then
                // A non-generic `Task` has no result to hand back, so the
                // lambda has to await it and produce the unit itself. Every
                // other case hands the task straight over without an extra
                // state machine.
                append c $"async %s{tok} => {{ await %s{call}.ConfigureAwait(false); return default(%s{payloadStr}); }}"
            else
                append c $"%s{tok} => %s{call}"

            append c ")")

    | TSeq body ->
        // A C# iterator has to be a method, and a lambda cannot be one, so the
        // body becomes a local function and this node's value is a call to it.
        // Nothing is enumerated until that sequence is consumed.
        let iterator = freshName "__seq"

        indent ctx
        appendLine ctx $"%s{typeToString expr.Type} %s{iterator}() {{"
        // An iterator method returns `IEnumerable<T>`, and its terminal form is
        // `yield break` rather than a return — so `ReturnsVoid` is false and
        // `InSeq` is what the emitter actually consults.
        withIndent { ctx with Prelude = None; Loop = None; Joins = Map.empty; InTry = false; InSeq = true; ReturnsVoid = false } (fun c ->
            generateBlock c Effect body
            // Also what makes this an iterator at all when the body happens to
            // contain no `yield` — without one C# would read it as an ordinary
            // method that never returns a value.
            indent c
            appendLine c "yield break;")
        indent ctx
        appendLine ctx "}"

        emitTerminal ctx target expr.Type (fun c -> append c $"%s{iterator}()")

    | TYield value ->
        requireSeqScope ctx expr "yield"

        emitStatement ctx (fun c ->
            indent c
            append c "yield return "
            generateExpr c value
            appendLine c ";")

        dischargeVoid ctx target

    | TYieldFrom source ->
        requireSeqScope ctx expr "yield-from"

        // `foreach` rather than a bare re-yield: the elements have to be pulled
        // out one at a time and handed on individually, so that the consumer
        // sees one flat sequence and each source is disposed when it is done.
        let element = freshName "__yielded"

        emitStatement ctx (fun c ->
            indent c
            append c $"foreach (var %s{element} in "
            generateExpr c source
            appendLine c ") {")

        withIndent ctx (fun c ->
            indent c
            appendLine c $"yield return %s{element};")

        indent ctx
        appendLine ctx "}"

        dischargeVoid ctx target

    | TLetTuple (names, value, body) ->
        let tmp = freshName "__tuple"
        generateBindingValue ctx (DeclareAndAssign(typeToString value.Type, tmp)) value
        for i, name in List.indexed names do
            // A `_` binds nothing. Emitted, it would be a C# local named `_`:
            // two of them collide, and one turns every later `_ = ...` discard
            // in the method into an assignment to it.
            if Name.text name <> "_" then
                indent ctx
                appendLine ctx $"var %s{sanitizeName name} = %s{tmp}.%s{CSharpTuple.itemName i};"
        generateBlock ctx target body

    | TTryFinally (body, cleanup) ->
        // The declaration has to live outside the `try` or the assignment would
        // not be visible to anything following it.
        let bodyTarget =
            match target with
            | DeclareAndAssign (varType, varName) ->
                indent ctx; appendLine ctx $"%s{varType} %s{varName};"
                Assign varName
            | other -> other

        indent ctx; appendLine ctx "try {"
        withIndent { ctx with InTry = true } (fun c -> generateBlock c bodyTarget body)
        indent ctx; appendLine ctx "} finally {"
        // Cleanup runs for its effect and control leaves the `finally` on its
        // own; it must not try to break or return out of one.
        withIndent { ctx with Joins = Map.empty } (fun c -> generateBlock c Effect cleanup)
        indent ctx; appendLine ctx "}"

    // `(try body #:catch (...))`: `emitGuard` around an arbitrary expression,
    // so one guard can cover a whole region rather than a single call.
    | TTryCatch (body, exceptions) ->
        let tryCtx = { ctx with InTry = true }

        emitGuard tryCtx target expr.Type exceptions (fun c okOf ->
            if isVoidType body.Type then
                generateBindingValue c Effect body
                indent c; appendLine c (okOf "default(ValueTuple)")
            else
                let ok = freshName "__ok"
                generateBindingValue c (DeclareAndAssign(typeToString body.Type, ok)) body
                indent c; appendLine c (okOf ok))

    | _ when isGuardedCall expr -> generateGuardedCall ctx target expr

    // Both arms end in the same jump, as a filter loop's do once a collector
    // step gives back its accumulator: the arms without the jump, and the
    // jump once after them. No name that an arm binds occurs in the jump,
    // so it reads the same values after the `if` as in each arm.
    | TIf (cond, t, f) when
        (let _, lastT, boundT = splitTail t
         let _, lastF, boundF = splitTail f

         match lastT.Node, lastF.Node with
         | TRecur(dt, it, argsT), TRecur(df, iF, argsF) ->
             dt = df
             && it = iF
             && argsT.Length = argsF.Length
             && List.forall2 sameExpr argsT argsF
             && not (boundT @ boundF |> List.exists (fun n -> argsT |> List.exists (occursIn n)))
         | _ -> false)
        ->
        let rebuildT, jump, _ = splitTail t
        let rebuildF, _, _ = splitTail f
        let armT = rebuildT (emptyVoid t.Range)
        let armF = rebuildF (emptyVoid f.Range)

        let arms =
            match t.Node, f.Node with
            | _, TRecur _ -> TWhen(cond, armT, false)
            | TRecur _, _ -> TWhen(cond, armF, true)
            | _ -> TIf(cond, armT, armF)

        generateBlock ctx Effect { expr with Type = TypeConstants.voidType; Node = arms }
        generateBlock ctx target jump

    | TIf (cond, t, f) ->
        let armTarget =
            match target with
            | DeclareAndAssign (varType, varName) ->
                indent ctx; appendLine ctx $"{varType} {varName};"
                Assign varName
            | other -> other

        emitStatement ctx (fun c ->
            indent c
            append c "if ("
            generateExpr c cond
            appendLine c ") {")
        withIndent ctx (fun c -> generateBlock c armTarget t)
        indent ctx; appendLine ctx "} else {"
        withIndent ctx (fun c -> generateBlock c armTarget f)
        indent ctx; appendLine ctx "}"

    // The empty void (see `emptyVoid`): nothing to run.
    | TWhen ({ Node = TBool false }, _, false) -> dischargeVoid ctx target

    | TWhen (cond, body, negated) ->
        emitStatement ctx (fun c ->
            indent c
            append c (if negated then "if (!(" else "if (")
            generateExpr c cond
            appendLine c (if negated then ")) {" else ") {"))

        // The body runs for its effect: whatever it evaluates to is discarded,
        // and control then continues after the `if`.
        withIndent ctx (fun c -> generateBlock c Effect body)
        indent ctx; appendLine ctx "}"

        // `when` yields void, like `set!`, so the enclosing target still has to
        // be discharged.
        dischargeVoid ctx target

    | TThrow msgExpr ->
        // A `throw` never reaches the declaration's use, but C# still wants the
        // variable to exist for the statements that follow.
        match target with
        | DeclareAndAssign (varType, varName) ->
            indent ctx; appendLine ctx $"%s{varType} %s{varName} = default!;"
        | _ -> ()

        emitStatement ctx (fun c ->
            indent c
            append c ("throw new Exception(" + exceptionMark ())
            generateExpr c msgExpr
            appendLine c ");")

    | TMatch (matchTarget, clauses) -> generateMatch ctx target expr matchTarget clauses

    | TWithReturn (label, body) ->
        match target with
        // The fast path. Nothing is emitted for the block itself: its body is
        // generated straight into the method's `return` position, and every
        // escape inside it becomes a `return` of its own.
        | Return ->
            generateBlock { ctx with Returns = Map.add label ReturnsFromMethod ctx.Returns } Return body

        | _ ->
            let isVoid = isVoidType expr.Type
            let endLabel = freshName "__ret_end"
            let slot = if isVoid then None else Some(freshName "__ret")

            // Declared here, in the block the `with-return` stands in, rather
            // than inside a block of its own — so that every `goto` below is
            // lexically within the label's block. A label that ends up in a
            // *sibling* block is CS0159, which is what would happen if this
            // opened braces of its own.
            //
            // `default!` because a path that falls through without assigning is
            // CS0165 about code no user wrote. One redundant store, usually
            // elided; cheaper than proving assignment here.
            match slot with
            | Some name ->
                indent ctx
                appendLine ctx $"%s{typeToString expr.Type} %s{name} = default!;"
            | None -> ()

            let used = ref false

            let bodyCtx =
                { ctx with
                    Returns = Map.add label (ExitsToLabel(slot, endLabel, used)) ctx.Returns }

            generateBlock
                bodyCtx
                (match slot with
                 | Some name -> Assign name
                 | None -> Effect)
                body

            if used.Value then
                indent ctx
                appendLine ctx $"%s{endLabel}: ;"

            match slot with
            | Some name -> emitTerminal ctx target expr.Type (fun c -> append c name)
            | None -> dischargeVoid ctx target

    | TReturn (label, value) -> generateEscape ctx ctx.Returns[label] value

    | TDefMatch (binder, scrutineeExpr, sequel, arms) ->
        // The sequel and every arm are the form's arms, so all of them are
        // generated into the *same* target: whichever runs produces the value.
        //
        // A `DeclareAndAssign` cannot be handed to several arms as it stands —
        // the local would be declared once per arm, and on whichever path ran
        // second the declaration would not be in scope — so it is split here,
        // the way `TThrow` and `TWithReturn` already split theirs: declared once
        // ahead of the whole construct, and assigned by each arm.
        //
        // `default!` is required, not cosmetic. An arm that ends in a `ret` or a
        // `throw` never reaches an assignment, and C# calls the later read of
        // that local CS0165 — about code no user wrote.
        let armTarget =
            match target with
            | DeclareAndAssign (varType, varName) ->
                indent ctx
                appendLine ctx $"%s{varType} %s{varName} = default!;"
                Assign varName
            | other -> other

        // The scrutinee is named first: it is read by the binder's `is` test,
        // by every arm's, and again by any view's step in a `when`. Evaluating
        // it once is also what makes the arms *arms* — they answer about the
        // same value the binder was given.
        let scrutinee = freshName "__bound"

        let declared = localDeclarationType scrutineeExpr.Type

        emitStatement ctx (fun c ->
            indent c
            append c $"%s{declared} %s{scrutinee} = "
            generateExpr c scrutineeExpr
            appendLine c ";")

        // An `if` / `else if` chain rather than a `switch`, because what the
        // binder binds has to scope over **the sequel** — and a switch section
        // scopes its bindings to the section, which the sequel is not inside of.
        // The chain needs no label of its own: each arm is emitted once, in
        // place, and control rejoins after the chain.
        // A written failure value is the arm no pattern refines, and C# has no
        // `is` spelling for one: it becomes the `else` itself.
        let isCatchAll (pattern: TypedPattern) =
            match pattern.Node with
            | TPWildcard -> true
            | _ -> false

        let emitArm (c: CodegenContext) (pattern: TypedPattern) (body: TypedExpr) (isFirst: bool) =
            indent c

            if not isFirst && isCatchAll pattern then
                appendLine c "else {"
            else
                let views = ResizeArray<ViewFragment>()
                append c (if isFirst then $"if (%s{scrutinee} is " else $"else if (%s{scrutinee} is ")
                generatePattern c views pattern
                generateIsGuard c views
                appendLine c ") {"

            withIndent c (fun inner -> generateBlock inner armTarget body)
            indent c
            appendLine c "}"

        emitArm ctx binder sequel true

        for arm in arms do
            emitArm ctx arm.Pattern arm.Body false

        // `Exhaustiveness` has already refused a form whose arms leave a value
        // uncovered, so this throw is unreachable — and it is emitted anyway,
        // for the reason a switch statement's `default:` carries one: C# cannot
        // see that the chain always takes a branch, and without a final `else`
        // it calls a `def` in return position CS0161 and a target assigned in
        // every arm unassigned.
        if not (arms |> List.exists (fun arm -> isCatchAll arm.Pattern)) then
            indent ctx
            appendLine ctx "else {"

            withIndent ctx (fun c ->
                indent c
                appendLine c $"throw BjolangRuntime.MatchFailure(\"%s{Lexer.formatPos expr.Range}\");")

            indent ctx
            appendLine ctx "}"

    // `(array-set! a i v)` whose value is dropped: C#'s `a[i] = v;`. The
    // operands are evaluated in the same order as the wrapper's arguments, and
    // a bad index or a null array raises the same exception at the store.
    | TApply({ Node = TIdent(f, _) }, [ arr; index; value ], []) when
        (target = Effect || target = Discard) && builtinNamed ctx f = Some "array-set!"
        ->
        emitStatement ctx (fun c ->
            let emitters = prepareOperands c [ arr; index; value ]
            indent c
            append c "("
            emitters[0] c
            append c ")[("
            emitters[1] c
            append c ")] = "
            emitters[2] c
            appendLine c ";")

        if target = Discard then exitInlineLoop ctx

    // Any node with no statement shape of its own: emit it as a C# expression
    // and let `emitTerminal` discharge the target. The `emitStatement` wrapper
    // supplies the hoisting buffer that `generateExpr` may need.
    | _ -> emitStatement ctx (fun c -> emitTerminal c target expr.Type (fun c2 -> generateExpr c2 expr))

/// Rejects a `yield` that did not end up inside the iterator method its `seq`
/// was emitted as.
///
/// Inference scopes `yield` lexically, but C# scopes it per *method*, and the
/// two disagree wherever a form inside a `seq` needs a method of its own: a
/// lambda, or a loop whose name escapes and so cannot be inlined. Emitting a
/// `yield return` there would produce C# that does not compile, with the error
/// pointing at generated code the author never wrote.
and private requireSeqScope (ctx: CodegenContext) (expr: TypedExpr) (formName: string) : unit =
    if not ctx.InSeq then
        codegenError
            expr.Range
            $"'%s{formName}' is inside a function of its own — a lambda, or a loop that is used as a value — rather than directly in the body of its (seq ...); move it into the sequence's own body"

/// Leaves an inlined loop, if that is what reaching this point means.
///
/// `break` binds to the nearest enclosing breakable statement. A `match` is
/// emitted as a `switch`, so from inside one a `break` leaves the switch and
/// drops back into the loop it was supposed to end — which is not a compile
/// error but an infinite loop. A `goto` to a label after the loop means the
/// same thing from any depth, so that is what a nested exit uses.
and private exitInlineLoop (ctx: CodegenContext) : unit =
    match ctx.Loop with
    | Some ({ IsInlineLoop = true } as loop) ->
        indent ctx

        // A merged group's body sits directly inside the group's own dispatch
        // `switch`, which is itself a breakable statement — so `break` there
        // leaves the switch and drops back into the `while` it was meant to end.
        // `NestedSwitches` cannot express this: `generateRecur` reads the same
        // field to decide whether `goto case` is legal, and for a merged loop it
        // *is*, so the count really is zero.
        if loop.NestedSwitches = 0 && not loop.Merged then
            appendLine ctx "break;"
        else
            loop.ExitLabelUsed.Value <- true
            appendLine ctx $"goto %s{loop.ExitLabel};"
    | _ -> ()

/// Leaves the enclosing inlined loop once a nested inlined loop has ended.
///
/// A nested loop given one of the enclosing loop's terminal targets ends by
/// filling it, and its own exit only leaves its own `while`. The enclosing
/// loop's value is then decided too, so control must not fall through to the
/// enclosing `while`, which would run the same iteration again. `ctx` is the
/// enclosing loop's context, so the exit is the one it would emit itself.
and private leaveAfterNestedLoop (ctx: CodegenContext) (target: BlockTarget) : unit =
    match target with
    | Assign _
    | DeclareAndAssign _
    | Discard -> exitInlineLoop ctx
    | Effect
    | Return -> ()

/// Discharges `target` after a form that has already emitted all of its own
/// statements and produced no value.
/// Leaves a `with-return` block, carrying `value` out of it.
///
/// What `(ret e)` emits, and what a guard's else body emits — they are the same
/// jump, which is why a guard inherits the boundary rule that governs `ret`.
and private generateEscape
    (ctx: CodegenContext)
    (scope: ReturnScope)
    (value: TypedExpr option)
    : unit =

    match scope with
    | ReturnsFromMethod ->
        match value with
        | Some v -> emitStatement ctx (fun c -> emitTerminal c Return v.Type (fun c2 -> generateExpr c2 v))
        | None -> emitReturnOfNothing ctx

    | ExitsToLabel(slot, label, used) ->
        match slot, value with
        | Some name, Some v ->
            emitStatement ctx (fun c ->
                indent c
                append c $"%s{name} = "
                generateExpr c v
                appendLine c ";")
        // A void block still runs the form for its effect; there is simply
        // nowhere to put what it did not produce.
        | None, Some v -> emitStatement ctx (fun c -> emitTerminal c Effect v.Type (fun c2 -> generateExpr c2 v))
        | _, None -> ()

        used.Value <- true
        indent ctx
        appendLine ctx $"goto %s{label};"

and private dischargeVoid (ctx: CodegenContext) (target: BlockTarget) : unit =
    match target with
    // Not terminal: the statements that follow still have to run.
    | Effect -> ()
    | Return -> emitReturnOfNothing ctx
    // The form produced no value, but a binding target still has to be filled:
    // these forms are `Unit`-typed, so what fills it is the unit.
    | Assign name ->
        indent ctx
        appendLine ctx $"%s{name} = %s{unitValue};"
        exitInlineLoop ctx
    | DeclareAndAssign (varType, varName) ->
        indent ctx
        appendLine ctx $"%s{varType} %s{varName} = %s{unitValue};"
        exitInlineLoop ctx
    | Discard -> exitInlineLoop ctx

/// Returns from a method whose body has just produced no value.
///
/// Three answers, and which one applies is a property of the enclosing C#
/// method rather than of the form that got here — which is why `InSeq` and
/// `ReturnsVoid` are carried down the context. The third is the interesting
/// one: the form yielded nothing, but the method still owes its caller a
/// `Unit`, and a unit is precisely a value that can be produced from nothing.
and private emitReturnOfNothing (ctx: CodegenContext) : unit =
    indent ctx

    appendLine ctx (
        if ctx.InSeq then "yield break;"
        elif ctx.ReturnsVoid then "return;"
        else $"return %s{unitValue};")

/// Discharges `target` with an already-formed C# expression fragment.
///
/// - A void-typed value is emitted as a statement of its own, and then the
///   target is discharged as `dischargeVoid` does: a binding target gets the
///   unit, and `Return` returns it. A local of type `void` is not declared:
///   nothing can hold the value, and a read of the name is the unit (see
///   `generateExpr`).
and private emitTerminal (ctx: CodegenContext) (target: BlockTarget) (valueType: HMType) (emit: CodegenContext -> unit) : unit =
    indent ctx

    if isVoidType valueType then
        emit { ctx with OwnStatement = true }
        appendLine ctx ";"

        match target with
        | DeclareAndAssign ("void", _) -> exitInlineLoop ctx
        | _ -> dischargeVoid ctx target
    else
        match target with
        | Effect ->
            // C# has no expression statement for an arbitrary value, so a
            // value that is not kept is assigned to `_`. Not terminal: whatever
            // follows in the enclosing block still has to run.
            append ctx "_ = "; emit ctx; appendLine ctx ";"
        | Return ->
            append ctx "return "; emit ctx; appendLine ctx ";"
        | Assign name ->
            append ctx $"%s{name} = "; emit ctx; appendLine ctx ";"
            exitInlineLoop ctx
        | DeclareAndAssign (varType, varName) ->
            append ctx $"%s{varType} %s{varName} = "; emit ctx; appendLine ctx ";"
            exitInlineLoop ctx
        | Discard ->
            append ctx "_ = "; emit ctx; appendLine ctx ";"
            exitInlineLoop ctx

/// Emits a clause's `when`: every view's test, then the guard the source wrote.
///
/// The views come first, and in pattern order, so that a name one of them
/// introduces is definitely assigned by the time the user's guard reads it. C#
/// scopes a pattern variable declared in a case guard over the whole section,
/// and one declared in a switch-expression arm over the arm, which is what lets
/// this work without a local of its own.
///
/// The loop is over a growing list: emitting a fragment's inner pattern appends
/// the fragments of any view nested inside it, and each of those is joined
/// after the one that binds the name it reads.
and private generateClauseGuard
    (ctx: CodegenContext)
    (views: ResizeArray<ViewFragment>)
    (guard: TypedExpr option)
    : unit =
    generateGuardJoined " when " ctx views guard

/// The same tests after an `is` expression rather than a `case` label, where
/// C# has no `when` and they are joined with `&&` from the first.
and private generateIsGuard (ctx: CodegenContext) (views: ResizeArray<ViewFragment>) : unit =
    generateGuardJoined " && " ctx views None

and private generateGuardJoined
    (first: string)
    (ctx: CodegenContext)
    (views: ResizeArray<ViewFragment>)
    (guard: TypedExpr option)
    : unit =

    let guardCtx = { ctx with Prelude = None }
    let mutable joined = 0

    let next () =
        append ctx (if joined = 0 then first else " && ")
        joined <- joined + 1

    let mutable i = 0

    while i < views.Count do
        let view = views[i]

        if containsHoist view.Applied then
            codegenError
                view.Applied.Range
                "this view's step needs statements to evaluate, but C# gives `case ... when` no statement position; move the call into the arm body"

        next ()
        generateExpr guardCtx view.Applied
        append ctx " is "
        generateViewInner ctx views view
        i <- i + 1

    match guard with
    | Some g ->
        if containsHoist g then
            codegenError
                g.Range
                "this `match` guard needs statements to evaluate, but C# gives `case ... when` no statement position; move the test into the arm body"

        next ()
        generateExpr guardCtx g
    | None -> ()

and private generateMatch
    (ctx: CodegenContext)
    (target: BlockTarget)
    (expr: TypedExpr)
    (matchTarget: TypedExpr)
    (clauses: TMatchClause list)
    : unit =

    // Emitted as a switch *statement* so that arms may contain statements,
    // produce void, or jump into the enclosing loop.
    let live = liveClauses clauses

    // C# only treats a switch statement as exhaustive when it has a `default`
    // section, and `case _:` is not legal syntax, so a trailing irrefutable
    // clause is emitted as the default section instead of a case.
    let irrefutableTail, cases =
        match List.rev live with
        | last :: revRest when fitsDefaultSection last -> Some last, List.rev revRest
        | _ -> None, live

    // A last clause that can only meet its own case is the default section
    // too, with its fields bound from the scrutinee; see `impliedLastCase`.
    let impliedTail, cases =
        match irrefutableTail with
        | Some _ -> None, cases
        | None ->
            match impliedLastCase ctx.Registry cases with
            | Some last -> Some last, cases |> List.take (cases.Length - 1)
            | None -> None, cases

    /// Every label this switch will carry, alternatives flattened.
    let labelsOf (c: TMatchClause) =
        match c.Pattern.Node with
        | TPOr alts -> alts
        | _ -> [ c.Pattern ]

    let binderOnly (p: TypedPattern) =
        match p.Node with
        | TPIdent _
        | TPWildcard -> true
        | _ -> false

    /// Whether the label `l` of the clause `c` matches every value of its case.
    let settles (l: TypedPattern) (c: TMatchClause) =
        c.Guard.IsNone
        && (match l.Node with
            | TPConstruct(_, args) -> List.forall isIrrefutablePattern args
            | _ -> false)

    /// Whether the label `l` of `c` matches every value of its case and only
    /// binds its fields, so that it needs neither a type test nor a pattern.
    let direct (l: TypedPattern) (c: TMatchClause) =
        settles l c
        && (match l.Node with
            | TPConstruct(_, args) -> List.forall binderOnly args
            | _ -> false)

    // The sections of a switch on the case's tag (`taggedUnionCases`), or None
    // to switch on the type.
    //
    // - Each section holds the labels of one case, in clause order, up to the
    //   first that matches every value of the case: a later one is never
    //   reached.
    // - Cases whose section is the same single label, binding nothing, share
    //   the section.
    // - Taken only when every label is a case of the union, and when no clause
    //   lands in two sections: its body would be emitted twice.
    let taggedSections: (int list * (TypedPattern * TMatchClause) list) list option =
        match NumericLiteral.settled matchTarget.Type with
        | TCon(key, _) ->
            match taggedUnionCases ctx.Registry key with
            | Some names when names.Length >= taggedMatchMinCases ->
                let labels =
                    cases |> List.indexed |> List.collect (fun (i, c) -> labelsOf c |> List.map (fun l -> l, i, c))

                let caseOf (l: TypedPattern) =
                    match l.Node with
                    | TPConstruct(n, _) when List.contains n names -> Some n
                    | _ -> None

                if not labels.IsEmpty && labels |> List.forall (fun (l, _, _) -> (caseOf l).IsSome) then
                    let rec upToSettled acc labels =
                        match labels with
                        | [] -> List.rev acc
                        | (l, i, c) :: rest ->
                            if settles l c then List.rev ((l, i, c) :: acc) else upToSettled ((l, i, c) :: acc) rest

                    let groups =
                        names
                        |> List.indexed
                        |> List.choose (fun (k, n) ->
                            match upToSettled [] (labels |> List.filter (fun (l, _, _) -> caseOf l = Some n)) with
                            | [] -> None
                            | group -> Some(k, group))

                    // The clause a section can share with others, if any.
                    let shared group =
                        match group with
                        | [ (l: TypedPattern, i, c) ] when
                            settles l c
                            && (match l.Node with
                                | TPConstruct(_, args) -> args |> List.forall (fun a -> a.Node = TPWildcard)
                                | _ -> false)
                            ->
                            Some i
                        | _ -> None

                    let sections =
                        groups
                        |> List.fold
                            (fun acc (k, group) ->
                                match shared group with
                                | Some i when acc |> List.exists (fun (_, _, s) -> s = Some i) ->
                                    acc |> List.map (fun (ks, g, s) -> if s = Some i then ks @ [ k ], g, s else ks, g, s)
                                | s -> acc @ [ [ k ], group, s ])
                            []

                    let clauseUses =
                        sections
                        |> List.collect (fun (_, group, _) -> group |> List.map (fun (_, i, _) -> i) |> List.distinct)

                    if List.length clauseUses = List.length (List.distinct clauseUses) then
                        sections
                        |> List.map (fun (ks, group, _) -> ks, group |> List.map (fun (l, _, c) -> l, c))
                        |> Some
                    else
                        None
                else
                    None
            | _ -> None
        | _ -> None

    // A `char` is a `BjoChar`, so `TPChar` is the property pattern
    // `BjoChar { Value: 97 }` rather than a constant — which looks like it
    // should cost the jump table, and does not. Roslyn lowers a set of property
    // patterns on one property to a switch on that property: emitting
    // `switch (c.Value)` with integer labels by hand was measured against it
    // and produced the same IL, to the byte. Left alone on purpose.

    // `default:` carries no pattern, so an irrefutable `TPIdent` clause needs the
    // scrutinee hoisted into a local that it can alias. A switch on the tag
    // reads the scrutinee twice: for the tag, and for the case's fields.
    let needsTemp =
        taggedSections.IsSome
        || match irrefutableTail, impliedTail with
           | Some c, _ ->
               match c.Pattern.Node with
               | TPIdent _ -> true
               | _ -> false
           | None, Some c ->
               match c.Pattern.Node with
               | TPConstruct(_, args) -> args |> List.exists (fun a -> a.Node <> TPWildcard)
               | _ -> false
           | None, None -> false

    let scrutinee =
        let steady =
            match matchTarget.Node with
            | TIdent(n, []) -> not (Set.contains n ctx.Assigned)
            | _ -> false

        if needsTemp && steady then
            // A name that nothing assigns has the one value: it is read where
            // a temporary would be.
            let scratch = StringBuilder()
            generateExpr { ctx with Builder = scratch; Prelude = None } matchTarget
            Some(scratch.ToString())
        elif needsTemp then
            let tmp = freshName "__match"
            emitStatement ctx (fun c ->
                indent c
                append c $"var %s{tmp} = "
                generateExpr c matchTarget
                appendLine c ";")
            Some tmp
        else
            None

    // A `goto case` binds to the nearest enclosing switch, so a jump from inside
    // this one has to route through the loop's discriminant instead.
    let nested (c: CodegenContext) =
        { c with
            Loop = c.Loop |> Option.map (fun l -> { l with NestedSwitches = l.NestedSwitches + 1 }) }

    let inner = nested ctx

    // A `Return` target always terminates the section itself
    // (return / continue / goto / throw), so a break would be unreachable.
    let emitBreak (armTarget: BlockTarget) cb =
        match armTarget with
        | Return -> ()
        | _ -> indent cb; appendLine cb "break;"

    /// Binds the fields that `pattern`, a case with names or `_` for fields,
    /// names, read from the scrutinee `tmp` as that case without a type test.
    let bindCaseFields (cb: CodegenContext) (pattern: TypedPattern) (tmp: string) =
        match pattern.Node with
        | TPConstruct(name, [ { Node = TPIdent n } ]) when (optionField cb.UnionCases name).IsSome ->
            let field = (optionField cb.UnionCases name).Value
            let mark = scrutineeMark pattern ("field " + field)
            indent cb
            appendLine cb $"var %s{sanitizeName n} = %s{tmp}.%s{mark}%s{field};"
        | TPConstruct(name, args) when (structCaseTag cb.Registry pattern.Type name).IsSome ->
            for i, a in List.indexed args do
                match a.Node with
                | TPIdent n ->
                    let mark = scrutineeMark pattern ("property " + structFieldName name i)
                    indent cb
                    appendLine cb $"var %s{sanitizeName n} = %s{tmp}.%s{mark}%s{structFieldName name i};"
                | _ -> ()
        | TPConstruct(name, args) when args |> List.exists (fun a -> a.Node <> TPWildcard) ->
            let outs =
                args
                |> List.map (fun a ->
                    match a.Node with
                    | TPIdent n -> $"out var %s{sanitizeName n}"
                    | _ -> "out _")
                |> String.concat ", "

            let caseType = caseTypeString cb pattern name
            let deconstruct = patternMark $"member Deconstruct %s{markedType caseType}"
            indent cb
            appendLine cb $"System.Runtime.CompilerServices.Unsafe.As<%s{caseType}>(%s{unsafeAsMark caseType}%s{tmp}).Deconstruct(%s{deconstruct}%s{outs});"
        | _ -> ()

    /// Emits a `case` label per alternative of `label`, with the clause's guard.
    let emitCaseLabel (c: CodegenContext) (label: TypedPattern) (clause: TMatchClause) =
        indent c
        append c "case "
        // A label per alternative means a set of view names per
        // alternative too, which is what the fresh list is for.
        let views = ResizeArray()
        // C# reads `case _:` as a constant named `_`, so a
        // wildcard alternative is written as a discarded var.
        match label.Node with
        | TPWildcard -> append c "var _"
        | _ -> generatePattern c views label
        generateClauseGuard c views clause.Guard
        appendLine c ":"

    /// Emits the `default:` section, headed `header` (`default:`, and a label
    /// when one jumps to it).
    let emitDefault (c: CodegenContext) (armTarget: BlockTarget) (header: string) =
        indent c
        match irrefutableTail with
        | Some clause ->
            appendLine c $"%s{header} {{"
            withIndent c (fun cb ->
                match clause.Pattern.Node, scrutinee with
                | TPIdent name, Some tmp ->
                    indent cb; appendLine cb $"var %s{sanitizeName name} = %s{tmp};"
                | _ -> ()
                generateBlock cb armTarget clause.Body
                emitBreak armTarget cb)
            indent c; appendLine c "}"
        | None ->
        match impliedTail with
        | Some clause ->
            appendLine c $"%s{header} {{"
            withIndent c (fun cb ->
                // The value is of this case, so it is read as one without a
                // second test.
                match scrutinee with
                | Some tmp -> bindCaseFields cb clause.Pattern tmp
                | None -> ()
                generateBlock cb armTarget clause.Body
                emitBreak armTarget cb)
            indent c; appendLine c "}"
        | None ->
            appendLine c $"%s{header} throw BjolangRuntime.MatchFailure(\"%s{Lexer.formatPos expr.Range}\");"

    let emitTypeSwitch (armTarget: BlockTarget) =
        emitStatement ctx (fun c ->
            indent c
            append c "switch ("
            (match scrutinee with
             | Some tmp -> append c tmp
             | None -> generateExpr c matchTarget)
            appendLine c ") {")

        withIndent inner (fun c ->
            for clause in cases do
                // One label per alternative rather than C#'s `a or b` pattern:
                // a section headed by constant labels is what Roslyn lowers to
                // a jump table, and an or-pattern is a chain of tests.
                //
                // A guard repeats on each label. It has to — a `when` belongs
                // to the label it follows — and it is the same expression, so
                // the arm is still entered exactly when the clause says.
                for label in labelsOf clause do
                    emitCaseLabel c label clause

                indent c
                // Each section gets its own block so locals declared by different
                // arms cannot collide in the shared switch scope.
                appendLine c "{"
                withIndent c (fun cb ->
                    generateBlock cb armTarget clause.Body
                    emitBreak armTarget cb)
                indent c; appendLine c "}"

            emitDefault c armTarget "default:")

        indent ctx; appendLine ctx "}"

    // The switch on the tag: `switch (s.__Tag)`, a section per case.
    //
    // - A section whose one label only binds fields binds them with
    //   `Unsafe.As`, as `default:` does for an implied last case.
    // - Otherwise its labels go in a switch on the type inside the section,
    //   whose `default:` is the last label when that only binds fields, or
    //   else a jump to this switch's `default:`.
    let emitTagSwitch (armTarget: BlockTarget) (tmp: string) sections =
        let jumps = sections |> List.exists (fun (_, group) -> let l, c = List.last group in not (direct l c))
        let noMatch = if jumps then Some(freshName "__nomatch") else None

        emitStatement ctx (fun c ->
            indent c
            appendLine c $"switch (%s{tmp}.__Tag) {{")

        withIndent inner (fun c ->
            for tags, group in sections do
                for k in tags do
                    indent c
                    appendLine c $"case %d{k}:"

                indent c
                appendLine c "{"
                withIndent c (fun cb ->
                    match group with
                    | [ l, clause ] when direct l clause ->
                        bindCaseFields cb l tmp
                        generateBlock cb armTarget clause.Body
                        emitBreak armTarget cb
                    | _ ->
                        indent cb
                        appendLine cb $"switch (%s{tmp}) {{"
                        withIndent (nested cb) (fun ci ->
                            let last, lastClause = List.last group

                            for l, clause in List.take (group.Length - 1) group do
                                emitCaseLabel ci l clause
                                indent ci; appendLine ci "{"
                                withIndent ci (fun cb2 ->
                                    generateBlock cb2 armTarget clause.Body
                                    emitBreak armTarget cb2)
                                indent ci; appendLine ci "}"

                            if direct last lastClause then
                                indent ci; appendLine ci "default: {"
                                withIndent ci (fun cb2 ->
                                    bindCaseFields cb2 last tmp
                                    generateBlock cb2 armTarget lastClause.Body
                                    emitBreak armTarget cb2)
                                indent ci; appendLine ci "}"
                            else
                                emitCaseLabel ci last lastClause
                                indent ci; appendLine ci "{"
                                withIndent ci (fun cb2 ->
                                    generateBlock cb2 armTarget lastClause.Body
                                    emitBreak armTarget cb2)
                                indent ci; appendLine ci "}"
                                indent ci; appendLine ci $"default: goto %s{noMatch.Value};")
                        indent cb; appendLine cb "}"
                        emitBreak armTarget cb)
                indent c; appendLine c "}"

            let header =
                match noMatch with
                | Some label -> $"default: %s{label}:"
                | None -> "default:"

            emitDefault c armTarget header)

        indent ctx; appendLine ctx "}"

    let emitSwitch (armTarget: BlockTarget) =
        match taggedSections, scrutinee with
        | Some sections, Some tmp -> emitTagSwitch armTarget tmp sections
        | _ -> emitTypeSwitch armTarget

    match target with
    | DeclareAndAssign (varType, varName) ->
        indent ctx; appendLine ctx $"{varType} {varName};"
        emitSwitch (Assign varName)
    | _ -> emitSwitch target

// ---------------------------------------------------------------------------
// Loops
// ---------------------------------------------------------------------------

/// The label a loop's `while` gets when a loop nested inline in its members
/// jumps out to it, or `""`.
and private topLabelFor (members: TLoopMember list) : string =
    if LoopLowering.jumpedToFromNested members then freshName "__top" else ""

/// Emits a loop's top label ahead of its `while`, if it has one.
and private emitTopLabel (ctx: CodegenContext) (label: string) : unit =
    if label <> "" then
        indent ctx
        appendLine ctx $"%s{label}: ;"

/// Resolves the loop scope `steps` levels outward from `scope`.
and private tryOutwardLoop (scope: LoopScope option) (steps: int) : LoopScope option =
    match scope, steps with
    | Some l, 0 -> Some l
    | Some l, n when n > 0 -> tryOutwardLoop l.Outer (n - 1)
    | _ -> None

/// Emits parallel assignments into loop slots, skipping self-assignments and
/// allocating `__next` temporaries only when a later argument reads an earlier
/// updated slot.
and private emitSlotMoves (ctx: CodegenContext) (slotPairs: (Name * TypedExpr) list) : unit =
    let moves =
        slotPairs
        |> List.filter (fun (slotOrig, arg) ->
            match arg.Node with
            | TIdent(n, []) -> sanitizeName n <> sanitizeName slotOrig
            | _ -> true)

    let direct =
        moves
        |> List.mapi (fun k (slotOrig, _) ->
            moves |> List.skip (k + 1) |> List.forall (fun (_, later) -> not (occursIn slotOrig later)))

    let temps = moves |> List.map (fun _ -> freshName "__next")

    for ((slotOrig, arg), tmp), isDirect in List.zip (List.zip moves temps) direct do
        let slot = sanitizeName slotOrig
        let declared = localDeclarationType arg.Type

        emitStatement ctx (fun c ->
            indent c
            if isDirect then append c $"%s{slot} = " else append c $"%s{declared} %s{tmp} = "
            generateExpr c arg
            appendLine c ";")

    for ((slotOrig, _), tmp), isDirect in List.zip (List.zip moves temps) direct do
        if not isDirect then
            indent ctx; appendLine ctx $"%s{sanitizeName slotOrig} = %s{tmp};"

and private generateRecur
    (ctx: CodegenContext)
    (target: BlockTarget)
    (expr: TypedExpr)
    (depth: int)
    (index: int)
    (args: TypedExpr list)
    : unit =

    let loop =
        match tryOutwardLoop ctx.Loop depth with
        | Some l -> l
        | None ->
            codegenError expr.Range "internal error: a loop jump was emitted with no loop in scope at its depth"

    // A jump discards the enclosing block's remaining work. Under any target
    // (Return, Discard, Assign, DeclareAndAssign), the slot variables are updated
    // and the loop continues to the next iteration.

    let member_ = loop.Members[index]

    if member_.Slots.Length <> args.Length then
        codegenError
            expr.Range
            $"internal error: jump to '%s{Name.text member_.LoopName}' carries %d{args.Length} arguments for %d{member_.Slots.Length} slots"

    emitSlotMoves ctx (List.zip (member_.Slots |> List.map fst) args)

    if depth > 0 then
        // Out of the nested loops to the top of the enclosing one, whose `while`
        // starts the member again from its slots.
        if loop.TopLabel = "" then
            codegenError expr.Range "internal error: a jump out of a nested loop has no label to go to"

        if loop.Merged then
            indent ctx; appendLine ctx $"%s{loop.StateVar} = %d{index};"

        indent ctx; appendLine ctx $"goto %s{loop.TopLabel};"
    elif loop.Merged then
        // `goto case` is a direct jump to another switch section rather than a
        // re-dispatch through the discriminant, so prefer it where it is legal.
        if loop.NestedSwitches = 0 then
            indent ctx; appendLine ctx $"goto case %d{index};"
        else
            indent ctx; appendLine ctx $"%s{loop.StateVar} = %d{index};"
            indent ctx; appendLine ctx "continue;"
    else
        indent ctx; appendLine ctx "continue;"

/// The vector part of a loop (see `vectorLoopOf`). It is written before the
/// scalar loop, and moves the cursors forward one vector at a time while a
/// full vector remains. The scalar loop then does the remaining elements.
///
/// The vector part runs only if the hardware accelerates `Vector256`, if each
/// `Contiguous` driver has its values in one span, and if each array holds the
/// elements the vector part reads or writes. Thus the loads and stores need no
/// bounds checks. If a test fails, the scalar loop does all the elements, and
/// does the same bounds checks as before.
///
/// A `BlockCollector` gets room for all the elements of the vector part at
/// once. Each lane that is None is then made None, one at a time; a column
/// with few nulls has few. When a `:when` keeps some lanes only, the lanes
/// that it keeps are put next to each other in a buffer, and the buffer goes
/// to the collector when it is full and after the loop. A count adds the
/// number of lanes in its mask, and a sum adds the lanes in its mask to a
/// vector, whose lanes are added to the accumulator after the loop.
and private emitVectorLoop (ctx: CodegenContext) (v: VectorLoop) : unit =
    let text (e: TypedExpr) =
        let sb = StringBuilder()
        generateExpr { ctx with Builder = sb } e
        sb.ToString()
    let vector = "System.Runtime.Intrinsics.Vector256"
    let marshal = "System.Runtime.InteropServices.MemoryMarshal"
    let count = $"{vector}<{typeToString v.Lane}>.Count"
    let full = $"((1 << {count}) - 1)"
    let cursor (slot: Name) = sanitizeName slot
    let call (dictionary: TypedExpr) (methodName: string) (args: string list) =
        let args = String.concat ", " args
        let mark = dictionaryCallMark dictionary false (Name.ofString methodName) dictionary.Type
        $"{text dictionary}.{sanitizeIdent methodName}(%s{mark}{args})"
    // The binding check's marks for the calls written below, by the overload
    // each means.
    let rec laneOf e =
        match e with
        | VLoad(a, _) -> (arrayElement a.Type).Value
        | VLoadSpan(i, _) -> v.Drivers[i].Value
        | VSplat s -> NumericLiteral.settled s.Type
        | VBinary(_, a, _) -> laneOf a
        | VConvert("ConvertToDouble", _) -> TypeConstants.doubleType
        | VConvert _ -> TypeConstants.singleType
        | VIndex _ -> TypeConstants.intType
    let lane e = typeToString (laneOf e)
    let vectorOfT = "System.Runtime.Intrinsics.Vector256{``0}"
    let generic name parameters = fixedMark $"M:System.Runtime.Intrinsics.Vector256.%s{name}``1(%s{parameters})"
    let loadMark t = generic "LoadUnsafe" "``0@,System.UIntPtr" [ t ]
    let storeMark t = generic "StoreUnsafe" $"%s{vectorOfT},``0@,System.UIntPtr" [ t ]
    let arrayRefMark t = fixedMark "M:System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference``1(``0[])" [ t ]
    let spanRefMark span t = fixedMark $"M:System.Runtime.InteropServices.MemoryMarshal.GetReference``1(%s{span}{{``0}})" [ t ]
    let operatorMark op =
        let vector = "System.Runtime.Intrinsics.Vector256{`0}"
        fixedMark $"M:System.Runtime.Intrinsics.Vector256`1.%s{operatorMetadataNames[op]}(%s{vector},%s{vector})" []
    let values = v.Drivers |> List.map (fun _ -> freshName "__vvalues")
    let valid = v.Drivers |> List.map (fun _ -> freshName "__vvalid")
    let bits = v.Drivers |> List.map (fun _ -> freshName "__vbits")
    let rec maskDrivers m =
        match m with
        | MValid k -> Set.singleton k
        | MAnd(a, b)
        | MOr(a, b) -> Set.union (maskDrivers a) (maskDrivers b)
        | MNot a -> maskDrivers a
        | MAll
        | MNone
        | MCompare _ -> Set.empty
    let isAll = isAllMask
    let masks =
        [ match v.Sink with
          | Some store -> yield store.Present; yield store.Keep
          | None -> ()
          for _, _, m in v.Reductions -> m ]
    let masked = masks |> List.map maskDrivers |> Set.unionMany
    let ok = freshName "__vok"
    let n = freshName "__vn"
    let finished = freshName "__vdone"
    let k = freshName "__vk"

    indent ctx; appendLine ctx "{"
    withIndent ctx (fun c ->
        let tests =
            [ yield $"{vector}.IsHardwareAccelerated"
              for slot, _ in v.Cursors do
                  yield $"{cursor slot} >= 0"
              for read, out, cursors in v.AliasChecks do
                  let different = $"(object)({text read}) != (object)({text out})"
                  match cursors with
                  | Some(a, b) -> yield $"({different} || {cursor a} == {cursor b})"
                  | None -> yield different
              for d in v.Drivers do
                  yield call d.Dictionary "contiguous?" [ text d.Seq ] ]
        indent c; appendLine c $"""bool {ok} = {String.concat " && " tests};"""
        indent c; appendLine c $"if ({ok}) {{"
        withIndent c (fun c ->
            v.Drivers
            |> List.iteri (fun i d ->
                indent c
                appendLine c $"""System.ReadOnlySpan<{typeToString d.Value}> {values[i]} = {call d.Dictionary "contiguous-values" [ text d.Seq ]};"""
                if Set.contains i masked then
                    indent c
                    appendLine c $"""System.ReadOnlySpan<byte> {valid[i]} = {call d.Dictionary "contiguous-valid" [ text d.Seq ]};""")
            indent c; appendLine c $"int {n} = int.MaxValue;"
            let bound (limit: string) (slot: Name) =
                let mark = fixedMark "M:System.Math.Min(System.Int32,System.Int32)" []
                indent c; appendLine c $"{n} = System.Math.Min(%s{mark}{n}, {limit} - {cursor slot});"
            for slot, limit in v.Cursors do
                match limit with
                | LimitInt e -> bound (text e) slot
                | LimitArray a -> bound $"({text a}).Length" slot
                | LimitDriver i -> bound $"{values[i]}.Length" slot
            for a, slot in v.Arrays |> List.distinctBy (fun (a, s) -> text a, s) do
                bound $"({text a}).Length" slot
            for i in masked do
                // A bitmap must hold a bit for each value.
                indent c
                appendLine c $"if ({valid[i]}.Length != 0 && (long){valid[i]}.Length * 8 < {values[i]}.Length) {n} = 0;"
            indent c; appendLine c $"if ({n} >= {count}) {{"
            withIndent c (fun c ->
                indent c; appendLine c $"int {finished} = {n} - {n} %% {count};"
                // Values that do not change are put in all lanes once, before
                // the loop.
                let rec expr e =
                    match e with
                    | VLoad(a, slot) ->
                        let t = lane e
                        $"{vector}.LoadUnsafe(%s{loadMark t}ref {marshal}.GetArrayDataReference(%s{arrayRefMark t}{text a}), (nuint)({cursor slot} + {k}))"
                    | VLoadSpan(i, slot) ->
                        let t = lane e
                        let spanMark = spanRefMark "System.ReadOnlySpan" t
                        $"{vector}.LoadUnsafe(%s{loadMark t}ref {marshal}.GetReference(%s{spanMark}{values[i]}), (nuint)({cursor slot} + {k}))"
                    | VSplat s ->
                        let name = freshName "__vsplat"
                        let t = lane e
                        indent c
                        let create = generic "Create" "``0" [ t ]
                        appendLine c $"var {name} = {vector}.Create<{t}>(%s{create}{text s});"
                        name
                    | VBinary(op, a, b) ->
                        let a = expr a
                        let b = expr b
                        $"(%s{operatorMark op}{a} {op} {b})"
                    | VConvert(f, a) ->
                        let source =
                            match DotNetInterop.tryClrTypeOf (laneOf a) with
                            | Some t -> t.FullName
                            | None -> "?"
                        let mark = fixedMark $"M:System.Runtime.Intrinsics.Vector256.%s{f}(System.Runtime.Intrinsics.Vector256{{%s{source}}})" []
                        $"{vector}.{f}(%s{mark}{expr a})"
                    | VIndex slot ->
                        let create = generic "Create" "``0" [ "int" ]
                        let plus = operatorMark "+"
                        $"(%s{plus}{vector}.Create<int>(%s{create}{cursor slot} + {k}) + {vector}<int>.Indices)"
                let rec maskText m =
                    match m with
                    | MAll -> full
                    | MNone -> "0"
                    | MValid i -> bits[i]
                    | MAnd(MAll, a)
                    | MAnd(a, MAll) -> maskText a
                    | MAnd(a, b) -> $"({maskText a} & {maskText b})"
                    | MOr(a, b) -> $"({maskText a} | {maskText b})"
                    | MNot a -> $"(~{maskText a} & {full})"
                    | MCompare(op, a, b) ->
                        let f =
                            match op with
                            | "<" -> "LessThan"
                            | ">" -> "GreaterThan"
                            | "<=" -> "LessThanOrEqual"
                            | _ -> "GreaterThanOrEqual"
                        let t = lane a
                        let extract = generic "ExtractMostSignificantBits" vectorOfT [ t ]
                        let compare = generic f $"%s{vectorOfT},%s{vectorOfT}" [ t ]
                        $"(int){vector}.ExtractMostSignificantBits(%s{extract}{vector}.{f}(%s{compare}{expr a}, {expr b}))"
                let maskOf m = if isAll m then None else Some(maskText m)
                // The texts are made before the loop, so that the splats they
                // need are declared there.
                let reductions =
                    v.Reductions
                    |> List.map (fun (slot, r, m) ->
                        match r with
                        | RCount -> slot, None, maskOf m
                        | RSum(value, t) ->
                            let sum = freshName "__vsum"
                            indent c
                            appendLine c $"var {sum} = {vector}<{typeToString t}>.Zero;"
                            slot, Some(sum, expr value, typeToString t), maskOf m)
                // The statements of one vector, and those after the loop.
                let body = ResizeArray<CodegenContext -> unit>()
                let after = ResizeArray<CodegenContext -> unit>()
                let line (s: string) (c: CodegenContext) = indent c; appendLine c s
                for i in masked do
                    let d = v.Drivers[i]
                    let mark = soleMark "Bjolang.Runtime.BjoVectors" "Bits" []
                    body.Add(line $"int {bits[i]} = Bjolang.Runtime.BjoVectors.Bits(%s{mark}{valid[i]}, {cursor d.Cursor} + {k}, {count});")
                match v.Sink with
                | Some({ Kind = SinkArray(out, slot) } as store) ->
                    let value = expr store.Value
                    let t = lane store.Value
                    body.Add(line $"{vector}.StoreUnsafe(%s{storeMark t}{value}, ref {marshal}.GetArrayDataReference(%s{arrayRefMark t}{text out}), (nuint)({cursor slot} + {k}));")
                | Some({ Kind = SinkBlock(collector, acc, dictionary) } as store) when isAll store.Keep ->
                    let value = expr store.Value
                    let present = maskOf store.Present
                    let start = freshName "__vstart"
                    let span = freshName "__vspan"
                    let acc = sanitizeName acc
                    let collector = text collector
                    indent c; appendLine c $"""int {start} = {call dictionary "block-count" [ collector; acc ]};"""
                    indent c; appendLine c $"""{acc} = {call dictionary "block-grow" [ collector; acc; finished ]};"""
                    indent c
                    appendLine c $"""System.Span<{typeToString store.Type}> {span} = {call dictionary "block-span" [ collector; acc; start; finished ]};"""
                    let t = lane store.Value
                    let spanMark = spanRefMark "System.Span" t
                    body.Add(line $"{vector}.StoreUnsafe(%s{storeMark t}{value}, ref {marshal}.GetReference(%s{spanMark}{span}), (nuint){k});")
                    match present with
                    | Some m ->
                        let mask = freshName "__vmask"
                        let lane = freshName "__vlane"
                        let none = call dictionary "block-none!" [ collector; acc; $"{start} + {k} + {lane}" ]
                        body.Add(line $"int {mask} = {m};")
                        body.Add(line $"if ({mask} != {full}) {{")
                        body.Add(line $"    for (int {lane} = 0; {lane} < {count}; {lane}++) {{")
                        body.Add(line $"        if ((({mask} >> {lane}) & 1) == 0) {none};")
                        body.Add(line "    }")
                        body.Add(line "}")
                    | None -> ()
                | Some({ Kind = SinkBlock(collector, acc, dictionary) } as store) ->
                    // The lanes that are kept go to a buffer, next to each
                    // other. A vector is stored at the end of the buffer, and
                    // then each lane is copied to the end of the kept ones,
                    // which is never after it; the count of the kept ones
                    // grows by 1 only for a lane that is kept. So there is no
                    // jump that depends on the mask.
                    let t = typeToString store.Type
                    let keep = freshName "__vkeep"
                    let some = freshName "__vsome"
                    let buffer = freshName "__vbuffer"
                    let none = freshName "__vnone"
                    let kept = freshName "__vkept"
                    let at = freshName "__vat"
                    let lane = freshName "__vlane"
                    let start = freshName "__vstart"
                    let i = freshName "__vi"
                    let acc = sanitizeName acc
                    let collector = text collector
                    let present = maskOf store.Present
                    let keepText = maskText store.Keep
                    let value =
                        match store.Value with
                        | VIndex _ -> None
                        | other -> Some(expr other)
                    let rent t = fixedMark $"member Rent System.Buffers.ArrayPool<%s{t}>" []
                    let release t = fixedMark $"member Return System.Buffers.ArrayPool<%s{t}>" []
                    indent c; appendLine c $"{t}[] {buffer} = System.Buffers.ArrayPool<{t}>.Shared.Rent(%s{rent t}1024);"
                    if present.IsSome then
                        let rentBool = rent "bool"
                        indent c; appendLine c $"bool[] {none} = System.Buffers.ArrayPool<bool>.Shared.Rent(%s{rentBool}{buffer}.Length);"
                    indent c; appendLine c $"int {kept} = 0;"
                    let flush (c: CodegenContext) =
                        indent c; appendLine c $"if ({kept} > 0) {{"
                        withIndent c (fun c ->
                            indent c; appendLine c $"""int {start} = {call dictionary "block-count" [ collector; acc ]};"""
                            indent c; appendLine c $"""{acc} = {call dictionary "block-grow" [ collector; acc; kept ]};"""
                            indent c
                            let asSpan = fixedMark "M:System.MemoryExtensions.AsSpan``1(``0[],System.Int32,System.Int32)" [ t ]
                            let copyTo = fixedMark $"member CopyTo System.Span<%s{t}>" []
                            appendLine c $"""System.MemoryExtensions.AsSpan(%s{asSpan}{buffer}, 0, {kept}).CopyTo(%s{copyTo}{call dictionary "block-span" [ collector; acc; start; kept ]});"""
                            if present.IsSome then
                                indent c
                                appendLine c $"""for (int {i} = 0; {i} < {kept}; {i}++) if ({none}[{i}]) {call dictionary "block-none!" [ collector; acc; $"{start} + {i}" ]};"""
                            indent c; appendLine c $"{kept} = 0;")
                        indent c; appendLine c "}"
                    body.Add(line $"int {keep} = {keepText};")
                    present |> Option.iter (fun m -> body.Add(line $"int {some} = {m};"))
                    body.Add(fun c ->
                        indent c; appendLine c $"if ({kept} > {buffer}.Length - {count}) {{"
                        withIndent c flush
                        indent c; appendLine c "}")
                    body.Add(line $"int {at} = {kept};")
                    value
                    |> Option.iter (fun value ->
                        body.Add(line $"{vector}.StoreUnsafe(%s{storeMark t}{value}, ref {marshal}.GetArrayDataReference(%s{arrayRefMark t}{buffer}), (nuint){at});"))
                    let laneValue =
                        match store.Value with
                        | VIndex slot -> $"{cursor slot} + {k} + {lane}"
                        | _ -> $"{buffer}[{at} + {lane}]"
                    body.Add(line $"for (int {lane} = 0; {lane} < {count}; {lane}++) {{")
                    body.Add(line $"    {buffer}[{kept}] = {laneValue};")
                    present |> Option.iter (fun _ -> body.Add(line $"    {none}[{kept}] = (({some} >> {lane}) & 1) == 0;"))
                    body.Add(line $"    {kept} += ({keep} >> {lane}) & 1;")
                    body.Add(line "}")
                    after.Add(flush)
                    after.Add(line $"System.Buffers.ArrayPool<{t}>.Shared.Return(%s{release t}{buffer});")
                    if present.IsSome then
                        let releaseBool = release "bool"
                        after.Add(line $"System.Buffers.ArrayPool<bool>.Shared.Return(%s{releaseBool}{none});")
                | None -> ()
                for slot, sum, m in reductions do
                    let acc = sanitizeName slot
                    match sum, m with
                    | None, None -> body.Add(line $"{acc} += {count};")
                    | None, Some m ->
                        let mark = fixedMark "M:System.Numerics.BitOperations.PopCount(System.UInt32)" []
                        body.Add(line $"{acc} += System.Numerics.BitOperations.PopCount(%s{mark}(uint)({m}));")
                    | Some(s, value, _), None -> body.Add(line $"{s} += {value};")
                    | Some(s, value, t), Some m ->
                        let mark = soleMark "Bjolang.Runtime.BjoVectors" "Lanes" [ t ]
                        body.Add(line $"{s} += {value} & Bjolang.Runtime.BjoVectors.Lanes<{t}>(%s{mark}{m});")
                    match sum with
                    | Some(s, _, t) ->
                        let mark = generic "Sum" vectorOfT [ t ]
                        after.Add(line $"{acc} += {vector}.Sum(%s{mark}{s});")
                    | None -> ()
                indent c; appendLine c $"for (int {k} = 0; {k} < {finished}; {k} += {count}) {{"
                withIndent c (fun c -> for f in body do f c)
                indent c; appendLine c "}"
                for f in after do f c
                for slot, _ in v.Cursors do
                    indent c; appendLine c $"{cursor slot} += {finished};")
            indent c; appendLine c "}")
        indent c; appendLine c "}")
    indent ctx; appendLine ctx "}"

/// Copies each slot into its per-iteration local. A local with the slot's own
/// name needs no copy: `LoopLowering` gives it that name when the body forms no
/// closure (`LoopLowering.formsClosure`).
and private emitIterationCopies (ctx: CodegenContext) (member_: TLoopMember) : unit =
    for (slot, _), local in List.zip member_.Slots member_.Locals do
        if local <> slot then
            indent ctx
            appendLine ctx $"var %s{sanitizeName local} = %s{sanitizeName slot};"

/// Emits `StringBounds.Of(...)` locals before a loop's `while` and top label so
/// loop iterations reuse the hoisted backing array and byte length.
and private emitStringBounds (ctx: CodegenContext) (member_: TLoopMember) : unit =
    match ctx.StringBounds.TryGetValue member_.Body with
    | true, hoists ->
        for name, source in hoists do
            emitStatement ctx (fun c ->
                indent c
                append c $"var %s{sanitizeIdent name} = BjoString.StringBounds.Of("
                generateExpr c source
                appendLine c ");")
    | _ -> ()

/// Emits `TLoop (_, None)`: the loop *is* this function's body, so the
/// `while (true)` lives in the function's own block and its slots are the
/// function's own parameters.
and private generateFunctionBody (ctx: CodegenContext) (body: TypedExpr) : unit =
    match body.Node with
    | TLoop ([ member_ ], None) ->
        let topLabel = topLabelFor [ member_ ]
        emitStringBounds ctx member_
        emitTopLabel ctx topLabel
        indent ctx; appendLine ctx "while (true) {"
        withIndent ctx (fun c ->
            let inner =
                { c with
                    Loop = Some { Members = [ member_ ]; Merged = false; StateVar = ""; NestedSwitches = 0; IsInlineLoop = false; ExitLabel = ""; ExitLabelUsed = ref false; TopLabel = topLabel; Outer = None } }

            emitIterationCopies inner member_
            generateBlock inner Return member_.Body)
        indent ctx; appendLine ctx "}"
    | _ -> generateBlock ctx Return body

/// Emits a `letrec` group as C# local functions.
and private generateLoopGroup (ctx: CodegenContext) (members: TLoopMember list) (body: TypedExpr) : unit =
    let targetsOf (m: TLoopMember) = LoopLowering.recurTargetsIn m.Body

    let jumpedTo =
        members |> List.fold (fun acc m -> Set.union acc (targetsOf m)) Set.empty

    // A jump between members is not a call, so a member the group's body never
    // names is only *entered* by its siblings — it needs no callable form. The
    // fixpoint drops members reachable solely from other unreachable ones.
    let called =
        let allNames = members |> List.map (fun m -> m.LoopName)

        let rec fix (live: Set<Name>) =
            let referenced =
                members
                |> List.filter (fun m -> Set.contains m.LoopName live)
                |> List.fold
                    (fun acc m -> Set.union acc (LoopLowering.referencedNames m.Body))
                    (LoopLowering.referencedNames body)

            let next = allNames |> List.filter referenced.Contains |> Set.ofList
            if next = live then live else fix next

        fix (Set.ofList allNames)

    let hasCrossMemberJump =
        members
        |> List.mapi (fun i m -> targetsOf m |> Set.exists (fun j -> j <> i))
        |> List.exists id

    if members.Length > 1 && hasCrossMemberJump then
        generateMergedLoop ctx members called
    else
        for i, member_ in List.indexed members do
            // Nothing enters this member: emitting it would be dead code, and a
            // C# local function that is never used is a warning.
            if Set.contains member_.LoopName called then
                generateSingleLoop ctx members member_ (jumpedTo.Contains i)

and private generateSingleLoop
    (ctx: CodegenContext)
    (members: TLoopMember list)
    (member_: TLoopMember)
    (loops: bool)
    : unit =

    // Nothing jumps here, so the slot/local split has no purpose: the parameters
    // can simply carry the source's names.
    let paramNames = if loops then member_.Slots |> List.map fst else member_.Locals

    // A group emitted this way has no jumps between its members, so a jump out
    // of a loop nested in this member's body comes back to this member.
    let topLabel = if loops then topLabelFor [ member_ ] else ""

    // A local loop introduces no type parameters of its own; it inherits the
    // enclosing method's. That also makes polymorphic recursion unrepresentable
    // rather than something to detect and reject.
    // The colour `EffectGraph` decided for the group. A loop member that stays a
    // C# local function is a local function like any other, so it is emitted
    // like one — `async` and a `ValueTask<T>`, with its callers awaiting
    // because the arrow they call through was painted at the same time.
    let effect = groundEffect member_.Effect

    indent ctx
    if effect = EAsync then append ctx "async "
    append ctx (returnTypeString effect member_.RetType)
    append ctx " "
    append ctx (sanitizeName member_.LoopName)
    append ctx "("
    for i, ((_, slotType), paramName) in List.indexed (List.zip member_.Slots paramNames) do
        if i > 0 then append ctx ", "
        append ctx (typeToString slotType)
        append ctx " "
        append ctx (sanitizeName paramName)
    appendLine ctx ") {"

    withIndent ctx (fun c ->
        // A local function is a method of its own: it can neither jump into the
        // enclosing loop nor yield into the enclosing sequence.
        let inner =
            { c with
                InSeq = false
                Joins = Map.empty
                InTry = false
                // A suspending one never returns void, for the reason a
                // bjoroutine does not: an `async ValueTask<Bjoml.Unit>` body
                // returns a unit rather than falling off the end.
                ReturnsVoid = isVoidType member_.RetType && effect <> EAsync
                Loop = Some { Members = members; Merged = false; StateVar = ""; NestedSwitches = 0; IsInlineLoop = false; ExitLabel = ""; ExitLabelUsed = ref false; TopLabel = topLabel; Outer = None } }

        if loops then
            emitStringBounds inner member_
            emitTopLabel inner topLabel
            indent inner; appendLine inner "while (true) {"
            withIndent inner (fun c2 ->
                emitIterationCopies c2 member_
                generateBlock c2 Return member_.Body)
            indent inner; appendLine inner "}"
        else
            generateBlock inner Return member_.Body)

    indent ctx; appendLine ctx "}"

/// Emits a mutually recursive group as one local function whose parameters are
/// the union of the members' slots plus a state discriminant.
///
/// Switch sections are the right jump target: C# forbids jumping *into* a
/// lexical block, so plain labels would force every member's body into one flat
/// scope and require alpha-renaming all their locals to avoid collisions.
and private generateMergedLoop (ctx: CodegenContext) (members: TLoopMember list) (called: Set<Name>) : unit =
    let first = List.head members
    // One colour for the group, which a merged loop needs more than a split one
    // does: this is a single C# method, so there is only one signature to put a
    // colour on. `EffectGraph` decides it per group for exactly that reason.
    let effect = groundEffect first.Effect
    let asyncStr = if effect = EAsync then "async " else ""
    let retStr = returnTypeString effect first.RetType

    // Only return types can disagree. Members cannot differ in type parameters:
    // a local binding is never generalized, so a loop introduces none of its own
    // (`TestFiles/probe/generic_local_rec.bjo`), and every member of a group
    // inherits the same enclosing method's set.
    // Compared as payloads rather than as emitted return types, so that the
    // message names what the reader wrote — `int` against `string`, not
    // `ValueTask<int>` against `ValueTask<string>`, which would be a difference
    // the source does not contain.
    for m in members do
        if typeToString m.RetType <> typeToString first.RetType then
            codegenError
                m.Body.Range
                $"'%s{Name.text first.LoopName}' and '%s{Name.text m.LoopName}' tail-call each other but return %s{typeToString first.RetType} and %s{typeToString m.RetType}; a merged loop has one return type, so split the group so that they do not tail-call each other"

    let groupName = freshName "__group"
    let stateVar = freshName "__state"
    let allSlots = members |> List.collect (fun m -> m.Slots)

    indent ctx
    append ctx asyncStr
    append ctx retStr
    append ctx $" %s{groupName}(int %s{stateVar}"
    for (slotName, slotType) in allSlots do
        append ctx ", "
        append ctx (typeToString slotType)
        append ctx " "
        append ctx (sanitizeName slotName)
    appendLine ctx ") {"

    let topLabel = topLabelFor members

    withIndent ctx (fun c ->
        emitTopLabel c topLabel
        indent c; appendLine c $"while (true) switch (%s{stateVar}) {{"
        withIndent c (fun cs ->
            for i, member_ in List.indexed members do
                indent cs; appendLine cs $"case %d{i}: {{"
                withIndent cs (fun cb ->
                    let inner =
                        { cb with
                            InSeq = false
                            Joins = Map.empty
                            InTry = false
                            ReturnsVoid = isVoidType member_.RetType && effect <> EAsync
                            Loop = Some { Members = members; Merged = true; StateVar = stateVar; NestedSwitches = 0; IsInlineLoop = false; ExitLabel = ""; ExitLabelUsed = ref false; TopLabel = topLabel; Outer = None } }

                    emitIterationCopies inner member_
                    generateBlock inner Return member_.Body)
                indent cs; appendLine cs "}"

            indent cs
            appendLine cs ("default: throw new Exception(" + exceptionMark () + "\"Unreachable loop state\");"))
        indent c; appendLine c "}")

    indent ctx; appendLine ctx "}"

    // Entry wrappers keep each member callable — and passable as a value — from
    // outside the group. A member its siblings only ever *jump* to is reached
    // through the discriminant instead, and needs none.
    for i, member_ in List.indexed members do
        if Set.contains member_.LoopName called then
            let owned = member_.Slots |> List.map fst |> Set.ofList

            indent ctx
            append ctx asyncStr
            append ctx retStr
            append ctx $" %s{sanitizeName member_.LoopName}("
            for j, (slotName, slotType) in List.indexed member_.Slots do
                if j > 0 then append ctx ", "
                append ctx (typeToString slotType)
                append ctx " "
                append ctx (sanitizeName slotName)
            // The wrapper awaits the group and hands the result back, so its own
            // state machine is one `await` deep. An expression-bodied async
            // local function is legal C#, so the shape does not change.
            let awaitStr = if effect = EAsync then "await " else ""
            append ctx $") => %s{awaitStr}%s{groupName}(%d{i}"
            for (slotName, _) in allSlots do
                append ctx ", "
                append ctx (if owned.Contains slotName then sanitizeName slotName else "default!")
            appendLine ctx ");"

/// The keyword parameters whose local cannot have the parameter's own name.
///
/// A default is evaluated before its own parameter and the later ones are
/// bound, so a name of one of those in it means the module-level binding —
/// `#:inc inc` defaults to the module's `inc`. C# scopes a local over its
/// whole block, so a local of that name would capture the reference.
and private renamedKeywordLocals (kwArgs: (Name * HMType * TypedExpr) list) : Set<Name> =
    let mentioned (e: TypedExpr) =
        e
        |> TypeVisitor.foldExpr
            (fun acc x ->
                match x.Node with
                | TIdent(n, _)
                | TSet(n, _)
                | TRecordSet(n, _) -> Set.add n acc
                | _ -> acc)
            Set.empty

    kwArgs
    |> List.fold
        (fun (seen, renamed) (n, _, d) ->
            let seen = Set.union seen (mentioned d)
            seen, (if Set.contains n seen then Set.add n renamed else renamed))
        (Set.empty, Set.empty)
    |> snd

/// The C# local a keyword parameter is bound to in the body.
and private keywordLocalName (renamed: Set<Name>) (kwName: Name) =
    if Set.contains kwName renamed then sanitizeIdent ("__kwl_" + Name.text kwName) else sanitizeName kwName

/// The context with the first `count` of these keyword parameters as locals,
/// which is what the default of the next one is evaluated in; all of them for
/// the body.
///
/// `AlphaRename` renames a positional parameter that takes a module-level name,
/// but leaves a keyword parameter alone, because its spelling is the calling
/// convention. Without this, `(defun (f #:circle ...) (circle r))` in a module
/// that also defines `circle` would call the module's function.
and private keywordScope (ctx: CodegenContext) (kwArgs: (Name * HMType * TypedExpr) list) (count: int) : CodegenContext =
    if kwArgs.IsEmpty then
        ctx
    else
        let renamed = renamedKeywordLocals kwArgs
        let bound = kwArgs |> List.truncate count |> List.map (fun (n, _, _) -> n)

        { ctx with
            GlobalBindings =
                bound
                |> List.fold
                    (fun acc n ->
                        if Set.contains n renamed then Map.add n ("", Name.ofString("__kwl_" + Name.text n)) acc else Map.remove n acc)
                    ctx.GlobalBindings
            Methods = bound |> List.fold (fun acc n -> Set.remove n acc) ctx.Methods }

and private withKeywordLocals (ctx: CodegenContext) (kwArgs: (Name * HMType * TypedExpr) list) : CodegenContext =
    keywordScope ctx kwArgs kwArgs.Length

/// Emits the prologue that turns keyword parameters back into ordinary locals.
///
/// A keyword parameter whose default is not a constant arrives as an `Option`,
/// so that one omitted is distinguishable from one passed explicitly at its
/// default value — the callee has to know which, because it is the callee that
/// evaluates the default expression. That expression may be statement-shaped,
/// may read the parameters declared before it, and may have effects, so it is
/// emitted as a block rather than an expression.
///
/// A constant default needs none of that. The value is in the signature, C# has
/// already put it in place, and the two cases the `Option` exists to tell apart
/// have the same answer — so the parameter arrives as the declared type and the
/// prologue is the binding alone. `csharpConstantDefault` draws the line, and
/// `generateParameterList` emits the matching half of the signature; the choice
/// is made per parameter, so a function with one default of each kind gets one
/// of each here.
///
/// The keyword-free entry point has no parameter to ask about, so every default
/// is simply evaluated, in declaration order — which is the order they may read
/// each other in, and the order the general entry evaluates them in too.
///
/// A rest parameter needs a line here only when there are keyword parameters
/// beside it: that is the case where it is declared under `restParamName` so
/// that the call site can name it, and the body still wrote its own name.
///
/// Shared by methods and local functions, which take keyword arguments the same
/// way because they are written the same way.
and private generateArgumentPrologue
    (ctx: CodegenContext)
    (kwArgs: (Name * HMType * TypedExpr) list)
    (restArg: (Name * HMType) option)
    (entry: KeywordEntry)
    : unit =

    let renamed = renamedKeywordLocals kwArgs

    for i, (kwName, kwType, kwDefault) in List.indexed kwArgs do
        let cType = typeToString kwType
        let sName = keywordLocalName renamed kwName
        let pName = keywordParamName (Name.text kwName)
        let defaultCtx = keywordScope ctx kwArgs i
        match entry, csharpConstantDefault kwType kwDefault with
        | KeywordDefaultsOnly, Some constant ->
            indent ctx
            appendLine ctx $"{cType} {sName} = {constant};"
        | KeywordDefaultsOnly, None ->
            indent ctx
            appendLine ctx $"{cType} {sName};"
            generateBlock defaultCtx (Assign(sName)) kwDefault
        | KeywordParameters, Some _ ->
            // Copied to the name the body wrote rather than the parameter being
            // given that name outright: the parameter's name is the calling
            // convention and cannot be chosen to suit the body.
            indent ctx
            appendLine ctx $"{cType} {sName} = {pName};"
        | KeywordParameters, None ->
            indent ctx
            appendLine ctx $"{cType} {sName};"
            indent ctx
            appendLine ctx $"if ({pName}.IsSome) {{"
            withIndent ctx (fun c -> indent c; appendLine c $"{sName} = {pName}.Value;")
            indent ctx
            appendLine ctx "} else {"
            withIndent defaultCtx (fun c -> generateBlock c (Assign(sName)) kwDefault)
            indent ctx
            appendLine ctx "}"

    match restArg with
    | Some (restName, restElemType) when not kwArgs.IsEmpty ->
        indent ctx
        appendLine ctx $"{typeToString restElemType}[] {sanitizeName restName} = {restParamName};"
    | _ -> ()

/// `ctx` with a C# local function of this name and type in scope.
and private withLocalMethod (ctx: CodegenContext) (name: Name) (funType: HMType) : CodegenContext =
    { ctx with LocalMethods = Map.add name (localTypeParams ctx.TypeParams funType, funType) ctx.LocalMethods }

/// Emits a non-recursive local function.
///
/// A C# local function takes optional parameters and a `params` array just as a
/// method does, so a local `defun` is emitted with the same calling convention
/// a top-level one gets and the same emitter builds the parameter list.
and private generateLocalFunction
    (ctx: CodegenContext)
    (name: Name)
    (fn: LocalFun)
    (argTypes: HMType list)
    (retType: HMType)
    (lambdaBody: TypedExpr)
    (funType: HMType)
    : unit =

    // The flat argument types are laid out mandatory, keyword, rest — the order
    // `Params` is in — so the mandatory ones are whatever is left at the front.
    let restCount = if fn.RestArg.IsSome then 1 else 0
    let mandatoryCount = fn.Params.Length - fn.KeywordArgs.Length - restCount

    let mandatory =
        List.zip fn.Params argTypes |> List.truncate mandatoryCount

    // `collectTypeVars` knows nothing about what is already in scope, so a local
    // function over `Vec<'a>` inside a method generic in `'a` would emit
    // `void f<T_a>(...)`, shadowing rather than unifying with the enclosing one.
    let typeParams = localTypeParams ctx.TypeParams funType

    let tyParamsStr =
        if typeParams.IsEmpty then ""
        else "<" + (typeParams |> List.map typeParamNameOf |> String.concat ", ") + ">"

    // The colour `EffectGraph` decided for this function, which is emitted here
    // exactly as a method's is. C# has had async local functions since 7.0, so
    // a local one needs nothing a method did not.
    let effect =
        match funType with
        | TFun(_, _, eff) -> groundEffect eff
        | _ -> ESync

    indent ctx
    if effect = EAsync then append ctx "async "
    append ctx (returnTypeString effect retType)
    append ctx " "
    append ctx (sanitizeName name)
    append ctx tyParamsStr
    append ctx "("
    // A local function gets no keyword-free twin: C# has no overloading for
    // local functions, two in one scope are a duplicate-name error, and a
    // distinct name would be one the call site has no way to know it should
    // write. It keeps the general entry, which is what it always had.
    generateParameterList ctx (Name.text name) mandatory fn.KeywordArgs fn.RestArg KeywordParameters
    appendLine ctx ") {"
    // A local function is a new function scope: it cannot jump into the
    // enclosing loop, nor yield into the enclosing sequence. Its own type
    // parameters are in scope in its body, so a function nested in it that
    // mentions one uses it rather than declaring a second of the same name.
    //
    // A suspending one never returns void, for the reason a bjoroutine does
    // not: an `async ValueTask<Bjoml.Unit>` body returns a unit rather than
    // falling off the end.
    withIndent
        { ctx with
            Loop = None
            Joins = Map.empty
            InTry = false
            InSeq = false
            ReturnsVoid = isVoidType retType && effect <> EAsync
            TypeParams = Set.union ctx.TypeParams (typeParams |> List.map typeParamKey |> Set.ofList) }
        (fun c ->
            generateArgumentPrologue c fn.KeywordArgs fn.RestArg KeywordParameters
            generateBlock (withKeywordLocals c fn.KeywordArgs) Return lambdaBody)
    indent ctx
    appendLine ctx "}"

// ---------------------------------------------------------------------------
// Declarations
// ---------------------------------------------------------------------------

/// Emits a whole method: signature, the keyword-parameter unwrap prologue, and
/// the body. Shared by module-level functions and trait-`impl` methods, which
/// differ only in `modifier` and `genericParams`.
///
/// `ctx` must already carry the type parameters that are in scope: a module
/// function's are its own, an `impl` method's belong to the enclosing class.
///
/// We explicitly map the method signature line (`source`). 
/// If C# compilation fails on a parameter or return type, this ensures the 
/// error points to the user's Bjolang source rather than the generated C# file.
let private generateMethod
    (ctx: CodegenContext)
    (source: Lexer.Range)
    (modifier: string)
    (genericParams: string)
    (constraintClause: string)
    (name: string)
    (args: (Name * HMType) list)
    (kwArgs: (Name * HMType * TypedExpr) list)
    (restArg: (Name * HMType) option)
    (retType: HMType)
    (effect: Effect)
    (body: TypedExpr)
    (entry: KeywordEntry)
    : unit =

    lineDirective ctx source
    indent ctx
    append ctx modifier
    // `async` goes between the accessibility modifiers and the return type, so
    // it is appended to whatever the caller passed rather than prefixed to it.
    if effect = EAsync then append ctx "async "
    append ctx (returnTypeString effect retType)
    append ctx " "
    append ctx (sanitizeIdent name)
    append ctx genericParams
    append ctx "("
    generateParameterList ctx name args kwArgs restArg entry
    append ctx ")"
    // A `where` clause sits between the parameter list and the body, and is
    // where a CLR constraint ends up: no parameter, no dictionary, just a bound
    // on the type parameter that the runtime specializes against.
    append ctx constraintClause
    append ctx " {\n"
    // A method is where `ReturnsVoid` is first established; every nested scope
    // that opens a C# method of its own overrides it.
    //
    // A bjoroutine never returns void, whatever its payload: an `async
    // ValueTask<Bjoml.Unit>` method returns a unit rather than falling off the
    // end. That is the same path a `(-> ... void)` ordinary function already
    // takes.
    let ctx = { ctx with ReturnsVoid = (effect = ESync && isVoidType retType) }

    withIndent ctx (fun c ->
        generateArgumentPrologue c kwArgs restArg entry
        generateFunctionBody (withKeywordLocals c kwArgs) body)
    indent ctx
    appendLine ctx "}"
    hiddenDirective ctx

// ---------------------------------------------------------------------------
// Materialization
// ---------------------------------------------------------------------------
//
// A trait implementation for a type this module declares is emitted *into* that
// type as the .NET member .NET asks for: `Eq` as `Equals`/`GetHashCode`, and
// `Ord` as `IComparable<T>` with its `CompareTo`.
//
// C# synthesizes those members only when they are not written, and a record's
// `==` calls `Equals`. So after this `EqualityComparer<T>.Default` *is* the
// implementation the program wrote, and `Map`, `Set`, `HashSet<T>`, `Distinct()`
// and every other .NET consumer agree with `=` — with no dictionary threaded
// anywhere and no signature changed.
//
// The orphan rule is what makes the lookup possible at all: an implementation
// for a type declared here is in this module too, so both are in hand at the
// moment the type is emitted.

/// The C# `where` clauses that the constraints over .NET interfaces among
/// `constraints` amount to, or `""` when there are none.
///
/// For a constrained function, and for an implementation class with a
/// `(where (Num %a))`. Other constraints are dictionaries and add nothing here.
let rec private clrWhereClauses (registry: TraitRegistry) (constraints: TraitConstraint list) : string =
    formatWhere (clrWhereBounds registry constraints)

/// The bounds of `clrWhereClauses`, each a type parameter's name and a bound as
/// C# writes it.
and private clrWhereBounds (registry: TraitRegistry) (constraints: TraitConstraint list) : (string * string) list =
    // A superclass of another constraint on the same type is left out: a .NET
    // interface trait's superclasses are the interfaces its own extends, so
    // `INumber` already says `IComparisonOperators`.
    let implied (c: TraitConstraint) =
        constraints
        |> List.exists (fun other ->
            other.TargetType = c.TargetType
            && other.TraitName <> c.TraitName
            && withSuperclasses registry [ { other with Pins = [] } ]
               |> List.exists (fun s -> s.TraitName = c.TraitName && s.TargetType = c.TargetType))

    // What the trait's interface requires of the implementor. See
    // `ClrConstraints.traitBounds`.
    let interfaceBounds =
        constraints
        |> List.collect (fun c ->
            match c.TargetType, Map.tryFind c.TraitName registry.Traits with
            | (TVar _ as target), Some info ->
                let rename = Map.ofList [ Name.ofString("'" + typeParamKey info.ImplementorVar), target ]

                ClrConstraints.traitBounds registry c.TraitName
                |> List.map (fun b -> typeToString target, clrBoundText (substTypeVars rename) b)
            | _ -> [])

    let bounds =
        constraints
        |> List.filter (implied >> not)
        |> List.choose (fun c ->
            match Map.tryFind c.TraitName registry.Traits with
            | Some info ->
                info.ClrConstraint
                |> Option.bind (fun clr ->
                    match c.TargetType with
                    | TVar _ as target ->
                        // The interface is written over the trait's own
                        // implementor variable; the constraint says which
                        // of *this* declaration's variables stands in for it.
                        let subst = Map.ofList [ Name.ofString("'" + Name.text info.ImplementorVar), target ]
                        let args = clr.Args |> List.map (substTypeVars subst)

                        let applied =
                            if args.IsEmpty then
                                clr.InterfaceName
                            else
                                let argsStr = args |> List.map typeToString |> String.concat ", "
                                $"%s{clr.InterfaceName}<%s{argsStr}>"

                        Some(typeToString target, applied)
                    | _ -> None)
            | None -> None)

    interfaceBounds @ bounds

/// A bound of `ClrConstraints` as C# writes it, with `rename` applied to the
/// type an interface bound names.
and private clrBoundText (rename: HMType -> HMType) (b: ClrConstraints.Bound) : string =
    match b with
    | ClrConstraints.ValueType -> "struct"
    | ClrConstraints.ReferenceType -> "class"
    | ClrConstraints.Constructor -> "new()"
    | ClrConstraints.Implements t -> typeToString (rename t)

/// The C# `where` clauses of these bounds, each a type parameter's name and a
/// bound as C# writes it.
///
/// Grouped by type parameter, because C# takes one `where` per parameter with
/// its bounds comma-separated and rejects a second clause for the same one. A
/// variable under two interfaces that do not imply each other, such as
/// `INumber` and `IComparable`, is ordinary, so this is the common case rather
/// than a corner.
///
/// C# also fixes the order within a clause: `struct` or `class` first, then a
/// base class, then the interfaces, and `new()` last.
and private formatWhere (bounds: (string * string) list) : string =
    let rank (b: string) =
        match b with
        | "struct"
        | "class" -> 0
        | "new()" -> 3
        | _ -> 2

    bounds
    |> List.groupBy fst
    |> List.map (fun (param, group) ->
        let all = group |> List.map snd |> List.distinct |> List.sortBy rank |> String.concat ", "
        $" where %s{param} : %s{all}")
    |> String.concat ""

/// The traits a materialized implementation's `(where ...)` may ask for: the
/// ones `standInClass` can build a dictionary for from inside the type.
let private standInTraits = set [ Name.ofString "Eq"; Name.ofString "Ord" ]

/// The implementation of `traitName` for `typeKey` that can be materialized, if
/// there is one. `typeArity` is the number of type parameters the emitted type
/// declares.
///
/// The target has to be fully generic: every argument a distinct type
/// variable, one per parameter, so that instantiating the impl class with the
/// type's own parameters, in order, is the impl the trait system would have
/// picked. `CheckDecl.registerImplHead` rejects any other `Eq` or `Ord` of a
/// declared record or union; this test is for the other traits' sake.
///
/// A *conditional* implementation — every one a generic type derives — is
/// built from dictionaries for its `(where ...)`, and a C# type parameter
/// carries none: nothing inside `Edge<T>.Equals` is handed the `Eq<T>` the
/// implementation needs. The type builds that dictionary itself, once per
/// closed type, out of stand-ins that answer through `T`'s own .NET members
/// (see `standInClass` and `materializedSupport`). That is only sound for a
/// constraint on one of the type's own parameters, of a trait whose every
/// implementation *is* such a member: `standInTraits`. `CheckDecl` rejects an
/// `Eq` or `Ord` whose `(where ...)` asks for any other trait.
let private materializableImpl
    (registry: TraitRegistry)
    (traitName: Name)
    (typeKey: Name)
    (typeArity: int)
    : bool =
    match ChampMap.tryFind (RegistryKey.impl traitName (genericImplKey typeKey)) registry.ImplTargets with
    | Some target ->
        let vars =
            target.FixedPrefix
            |> List.choose (function
                | TVar v -> Some v
                | _ -> None)

        let standsIn (c: TraitConstraint) =
            Set.contains c.TraitName standInTraits
            && (match c.TargetType with
                | TVar v -> List.contains v vars
                | _ -> false)

        target.FixedPrefix.Length = typeArity
        && vars.Length = typeArity
        && (List.distinct vars).Length = typeArity
        && List.forall standsIn target.Constraints
    | None -> false

/// The static field a conditional implementation's dictionary is kept in, on
/// the type it is materialized into.
let private materializedFieldName (traitName: Name) = $"__%s{sanitizeName traitName}_impl"

/// The stand-in dictionary class for `traitName`, nested in the type that
/// builds an implementation from it.
let private standInName (traitName: Name) = $"__Clr%s{sanitizeName traitName}"

/// A dictionary for `(Eq %a)` or `(Ord %a)` that answers through `%a`'s own
/// .NET members, for the `(where ...)` of a materialized conditional
/// implementation.
///
/// Right because every type's `Eq` and `Ord` *are* those members: materialized
/// into a declared type, native for a primitive, and a delegation to the very
/// same members for the .NET and runtime types `lib/std` implements them for —
/// which `CheckDecl` refuses any other module to do.
///
/// A string compares ordinally, as `(Ord string)` does and as the ordered
/// collections' `DefaultOrder` chooses: `Comparer<string>.Default` would order
/// by the machine's culture, and put "a" before "B" where `compare` puts it
/// after.
///
/// Nested and private in the type that uses it, because the `lib/std` modules
/// share one namespace: a class there under a fixed name would be one more name
/// two modules could both declare.
let private standInClass (traitName: Name) : string =
    let name = standInName traitName

    match Name.text traitName with
    | "Eq" ->
        let eqHash = sanitizeIdent "eq-hash"
        let comparer = "System.Collections.Generic.EqualityComparer<X>.Default"
        $"private sealed class %s{name}<X> : Eq<X> {{ public bool eq(X a, X b) => %s{comparer}.Equals(a, b); public int %s{eqHash}(X a) => a is null ? 0 : %s{comparer}.GetHashCode(a); bool BjolangRuntime.IEvidence.AgreesWithClr => true; }}"
    | "Ord" ->
        let compare = sanitizeIdent "compare"
        let ordinal = "string.CompareOrdinal((string?)(object?)a, (string?)(object?)b)"
        $"private sealed class %s{name}<X> : Ord<X> {{ public int %s{compare}(X a, X b) => typeof(X) == typeof(string) ? %s{ordinal} : System.Collections.Generic.Comparer<X>.Default.Compare(a, b); bool BjolangRuntime.IEvidence.AgreesWithClr => typeof(X) != typeof(string); }}"
    | other -> failwithf $"Internal error: no stand-in dictionary for '%s{other}'"

/// The .NET comparer a dictionary of `traitName` doubles as, at type argument
/// `t`, and the members that make it one, if the trait is `std/eq`'s `Eq` or
/// `Ord`. A collection is handed the dictionary itself where the type's own
/// members would answer differently; see `agreementWithClr`.
let private comparerInterface (registry: TraitRegistry) (traitName: Name) (t: string) : (string * string list) option =
    let members =
        match Map.tryFind traitName registry.Traits with
        | Some info -> info.Signatures |> Map.toList |> List.map fst |> Set.ofList
        | None -> Set.empty

    match Name.text traitName with
    | "Eq" when members = set [ Name.ofString "="; Name.ofString "eq-hash" ] ->
        let iface = $"System.Collections.Generic.IEqualityComparer<%s{t}>"
        let eq = sanitizeIdent "="
        let hash = sanitizeIdent "eq-hash"

        Some(
            iface,
            [ $"bool %s{iface}.Equals(%s{t} x, %s{t} y) => %s{eq}(x, y);"
              $"int %s{iface}.GetHashCode(%s{t} x) => %s{hash}(x);" ]
        )
    | "Ord" when members = set [ Name.ofString "compare" ] ->
        let iface = $"System.Collections.Generic.IComparer<%s{t}>"
        let compare = sanitizeIdent "compare"
        Some(iface, [ $"int %s{iface}.Compare(%s{t} x, %s{t} y) => %s{compare}(x, y);" ])
    | _ -> None

/// Whether a dictionary of this implementation answers what the type's own
/// .NET members answer, as a C# expression over the dictionaries it was built
/// from — or `None` where it may not, and a collection has to be handed the
/// dictionary.
///
/// Three kinds agree. The blanket, which *is* .NET's equality. An
/// implementation for a builtin or .NET type, which only `std` may write and
/// which delegates to those very members (`Naming.isStdModuleKey`). And one
/// materialized into a type this module declares. A union with a materialized
/// `Eq` writes `Equals` on its base, for every case (`ClassUnionBase`). A
/// conditional one agrees only if the
/// dictionaries it stands on do: `(List Money)`'s .NET `Equals` asks `Money`'s.
let private agreementWithClr
    (registry: TraitRegistry)
    (traitName: Name)
    (targetType: HMType)
    (dictFields: (Name * HMType) list)
    : string option =
    let fromDicts () =
        let parts =
            dictFields
            |> List.map (fun (name, t) ->
                match t with
                | TCon(dictTrait, _) when (comparerInterface registry dictTrait "_").IsSome ->
                    Some $"((BjolangRuntime.IEvidence)this.%s{sanitizeName name}).AgreesWithClr"
                | _ -> None)

        if parts |> List.forall Option.isSome then
            match parts |> List.choose id with
            | [] -> Some "true"
            | ps -> Some(String.concat " && " ps)
        else
            None

    match targetType with
    | TVar _ -> Some "true"
    // A newtype is what it wraps to .NET, which asks the wrapped type's own
    // members and never this implementation. A `#:via` one is the wrapped
    // type's and has no class here; one written by hand may differ.
    | TCon(key, _) when isNewtypeKey key -> None
    | TCon(key, args) when
        not (Set.contains (Name.text key) Naming.builtinTypeNames)
        && (Map.containsKey key registry.Records || Map.containsKey key registry.Unions)
        ->
        // .NET's comparers settle a `null` themselves and never ask the
        // implementation, which may order the `null` case elsewhere.
        let nullCase = (nullCaseOf registry key).IsSome

        if materializableImpl registry traitName key args.Length && not nullCase then
            fromDicts ()
        else
            None
    | TCon _
    | TTuple _ -> fromDicts ()
    | _ -> None

/// What a materialized member calls the implementation through: the
/// implementation's singleton, or for a conditional one the static field
/// `materializedSupport` declares.
let private materializedReceiver
    (registry: TraitRegistry)
    (traitName: Name)
    (typeKey: Name)
    (tyArgs: string)
    : string =
    let implKey = genericImplKey typeKey

    match ChampMap.tryFind (RegistryKey.impl traitName implKey) registry.ImplTargets with
    | Some target when not target.Constraints.IsEmpty -> materializedFieldName traitName
    | _ -> $"%s{implClassName (sanitizeName traitName) implKey}%s{tyArgs}.Instance"

/// What a materialized member is being written into. The three differ in what
/// C# would have synthesized in its place, which is what the replacement has to
/// match.
type private MaterializeTarget =
    /// A plain record. The synthesized `Equals(R?)` is virtual, because a
    /// record may be derived from, so the replacement has to be too.
    | OpenRecord
    /// A record struct. No null to guard against, and nothing virtual.
    | ValueRecord
    /// One case record of a union with no materialized `Eq`. It writes no
    /// member: `Ord` is the base's.
    | SealedCase
    /// The abstract base record of a union with no materialized `Eq`. `Ord`
    /// writes every member here. A conditional implementation's dictionary
    /// goes here; see `materializedSupport`. True when one case of the union
    /// is `null` (`nullCaseOf`).
    | UnionBase of hasNullCase: bool
    /// A union's abstract base when the union has a materialized `Eq`. The
    /// base and its cases are then classes, not records, so that `Equals`
    /// and `GetHashCode` can be the base's: a case record writes its own
    /// `Equals`, which returns false for a value of another case. `Ord` is as
    /// on `UnionBase`.
    | ClassUnionBase of hasNullCase: bool
    /// One case class of such a union. It writes no member: the base has them.
    | ClassCase

/// The members `traitName`'s implementation becomes.
///
/// `selfType` is the C# type they are written into — the *case* class for a
/// union — and `instance` is what `materializedReceiver` answered for the type
/// the implementation was written for, which is the union itself in both
/// cases. A union's cases are nested in the generic base, so its parameters and
/// its private static fields are in scope there too.
let private materializedMembers
    (traitName: Name)
    (instance: string)
    (selfType: string)
    (target: MaterializeTarget)
    : string list =

    match traitName, target with
    // A union with a materialized `Eq` is `ClassUnionBase`, so these two
    // never have an `Eq`. A case writes nothing: the base has every member.
    | (Name.Is "Eq"), UnionBase _ -> []
    | _, (SealedCase | ClassCase) -> []
    | (Name.Is "Eq"), ClassUnionBase _ ->
        let hashMember = sanitizeIdent "eq-hash"

        [ $"public bool Equals(%s{selfType}? other) => other is not null && %s{instance}.eq(this, other);"
          $"public override bool Equals(object? obj) => obj is %s{selfType} other && Equals(other);"
          $"public override int GetHashCode() => %s{instance}.%s{hashMember}(this);" ]
    | (Name.Is "Eq"), _ ->
        // A reference type's `Equals` is handed `null` by .NET, which the
        // implementation — an ordinary Bjolang function over two values — has
        // no case for.
        let notNull = if target = ValueRecord then "" else "other is not null && "
        let param = if target = ValueRecord then $"%s{selfType} other" else $"%s{selfType}? other"
        let modifier = if target = OpenRecord then "public virtual " else "public "
        let hashMember = sanitizeIdent "eq-hash"

        [ $"%s{modifier}bool Equals(%s{param}) => %s{notNull}%s{instance}.eq(this, other);"
          $"public override int GetHashCode() => %s{instance}.%s{hashMember}(this);" ]
    // A union's `CompareTo` is on its base: `Comparer<Shape>.Default` asks
    // `Shape` for `IComparable<Shape>`, which a member on `Circle` could not
    // give. A record never writes `CompareTo`, so the base's is reached from
    // every case.
    | (Name.Is "Ord"), ValueRecord ->
        let compareMember = sanitizeIdent "compare"
        [ $"public int CompareTo(%s{selfType} other) => %s{instance}.%s{compareMember}(this, other);" ]
    // `null` is a case of the union here, which the implementation orders.
    | (Name.Is "Ord"), (UnionBase true | ClassUnionBase true) ->
        let compareMember = sanitizeIdent "compare"
        [ $"public int CompareTo(%s{selfType}? other) => %s{instance}.%s{compareMember}(this, other!);" ]
    | (Name.Is "Ord"), (OpenRecord | UnionBase false | ClassUnionBase false) ->
        // Null sorts first, which is `Comparer<T>.Default`'s own convention;
        // the implementation — an ordinary Bjolang function — never sees it.
        let compareMember = sanitizeIdent "compare"
        [ $"public int CompareTo(%s{selfType}? other) => other is null ? 1 : %s{instance}.%s{compareMember}(this, other);" ]
    | _ -> []

/// The trait implementations materialized into a type, in the order their
/// members are emitted. One list so that `Ord` is an entry rather than a second
/// pass.
let private materializedTraits = [ Name.ofString "Eq"; Name.ofString "Ord" ]

/// The interfaces a declared type carries because of the implementations
/// written for it, ready for its base clause.
///
/// `Eq` contributes none: a record implements `IEquatable<T>` whether or not
/// its `Equals` is hand-written. But `Comparer<T>.Default` looks for
/// `IComparable<T>` by *interface*, so a materialized `Ord` has to be declared
/// in the base clause as well as emitted as a member — this is what moves
/// `SortedSet` and `PriorityQueue` on a declared type from "compiles, throws
/// at the first comparison" to working.
let private materializedInterfaces
    (registry: TraitRegistry)
    (typeKey: Name)
    (typeArity: int)
    (selfType: string)
    : string list =
    [ if materializableImpl registry (Name.ofString "Ord") typeKey typeArity then
          $"System.IComparable<%s{selfType}>" ]

/// The body a declared type carries because of the implementations written for
/// it, or `[]` if it carries none.
let private materializedBody
    (registry: TraitRegistry)
    (typeKey: Name)
    (typeArity: int)
    (selfType: string)
    (tyArgs: string)
    (target: MaterializeTarget)
    : string list =
    materializedTraits
    |> List.filter (fun t -> materializableImpl registry t typeKey typeArity)
    |> List.collect (fun t ->
        materializedMembers t (materializedReceiver registry t typeKey tyArgs) selfType target)

/// The static fields and stand-in classes a type carries so that its
/// conditional implementations have a dictionary to be called through, or `[]`.
///
/// One dictionary per closed type, built on first use: a static field of a
/// generic type exists once per instantiation, so `Pair<int>` and
/// `Pair<string>` each hold their own, and no comparison allocates. It is built
/// with the implementation's `Make`, the arguments in `Constraints` order,
/// which is the order `CheckDecl` made the class's `dictFields` in, so the
/// constructor and this call cannot disagree. A constraint names the impl's
/// variable, and its position in the target is the type parameter it stands
/// for: `(impl (Eq (Edge %b)) (where (Eq %b)))` on `(Edge %a)` is `T_a`.
///
/// Written on a record or a record struct, and on a union's abstract base,
/// where the case classes nested in it can read a private member.
let private materializedSupport
    (registry: TraitRegistry)
    (typeKey: Name)
    (typeArgs: Name list)
    : string list =
    let implKey = genericImplKey typeKey

    let tyArgs =
        if typeArgs.IsEmpty then ""
        else "<" + (typeArgs |> List.map typeParamNameOf |> String.concat ", ") + ">"

    let conditional =
        materializedTraits
        |> List.filter (fun t -> materializableImpl registry t typeKey typeArgs.Length)
        |> List.choose (fun t ->
            match ChampMap.tryFind (RegistryKey.impl t implKey) registry.ImplTargets with
            | Some target when not target.Constraints.IsEmpty -> Some(t, target)
            | _ -> None)

    let field (traitName: Name, target: ImplTarget) =
        let cls = $"%s{implClassName (sanitizeName traitName) implKey}%s{tyArgs}"

        let standIn (c: TraitConstraint) =
            let position = target.FixedPrefix |> List.findIndex ((=) c.TargetType)
            $"new %s{standInName c.TraitName}<%s{typeParamNameOf typeArgs[position]}>()"

        let args = target.Constraints |> List.map standIn |> String.concat ", "
        $"private static readonly %s{cls} %s{materializedFieldName traitName} = %s{cls}.Make(%s{args});"

    let standIns =
        conditional
        |> List.collect (fun (_, target) -> target.Constraints |> List.map (fun c -> c.TraitName))
        |> List.distinct
        |> List.map standInClass

    (conditional |> List.map field) @ standIns

/// `;` for a type with nothing to carry, or the block that carries it.
let private appendTypeBody (ctx: CodegenContext) (members: string list) : unit =
    if members.IsEmpty then
        appendLine ctx ";"
    else
        appendLine ctx " {"
        withIndent ctx (fun c ->
            for m in members do
                indent c
                appendLine c m)
        indent ctx
        appendLine ctx "}"

/// How a union case that carries nothing prints: its name without the module.
let private shownCaseName (name: Name) =
    let n = Name.text name

    match Naming.typeKeyParts n with
    | Some(_, bare) -> bare
    | None -> n

/// The members of a union that is a struct at run time (see
/// `structUnionLayout`).
///
/// The struct has one field per slot and the tag. A case is a static member
/// that builds the struct, and each of its fields is a property that reads
/// its slot. Cases share a slot of one size: a slot that holds more than one
/// type is an unsigned integer, and `Unsafe.BitCast` reads and writes it,
/// which costs nothing. The fields do not overlap, because the JIT keeps the
/// fields of such a struct in registers, and does not do that for a struct
/// whose fields overlap (measured: such a struct was slower than a class).
///
/// `materialized` is what the type's `Eq` and `Ord` implementations become.
/// Where `Eq` has none, equality and the hash are written here: per case, over
/// the case's own fields, because a slot that the case does not use is zero
/// and an equal `double` can have different bits.
let private structUnionMembers
    (unionKey: Name)
    (layout: StructUnionLayout)
    (materialized: string list)
    : string list =
    let self = declaredTypeName unionKey
    let unsafe = "System.Runtime.CompilerServices.Unsafe"
    let cat (parts: string list) = String.concat "" parts

    let slots =
        [ if layout.Ref.IsSome then
              RefSlot
          for (size, count) in layout.ValueSlots do
              for i in 0 .. count - 1 do
                  ValueSlot(size, i) ]

    let slotName slot =
        match slot with
        | RefSlot -> "__ref"
        | ValueSlot(size, i) -> $"__v%d{size}_%d{i}"

    let slotType slot =
        match slot with
        | RefSlot ->
            match layout.Ref with
            | Some StringRef -> typeToString TypeConstants.stringType
            | _ -> "object?"
        | ValueSlot(size, _) ->
            let types =
                layout.Cases
                |> List.collect (fun (_, fields) ->
                    fields |> List.filter (fun (_, s) -> s = slot) |> List.map (fst >> typeToString))
                |> List.distinct

            match types, size with
            | [ t ], _ -> t
            | _, 8 -> "ulong"
            | _, 4 -> "uint"
            | _, 2 -> "ushort"
            | _ -> "byte"

    let read (t: string) slot =
        match slot with
        | RefSlot when layout.Ref = Some ObjectRef -> $"%s{unsafe}.As<%s{t}>(%s{slotName slot})!"
        | _ when slotType slot = t -> slotName slot
        | _ -> $"%s{unsafe}.BitCast<%s{slotType slot}, %s{t}>(%s{slotName slot})"

    let write (t: string) slot (value: string) =
        match slot with
        | RefSlot -> value
        | _ when slotType slot = t -> value
        | _ -> $"%s{unsafe}.BitCast<%s{t}, %s{slotType slot}>(%s{value})"

    let fields = [ for slot in slots -> $"private readonly %s{slotType slot} %s{slotName slot};" ]

    let constructor =
        let parameters = slots |> List.map (fun s -> $", %s{slotType s} %s{slotName s}")
        let assigns = slots |> List.map (fun s -> $" this.%s{slotName s} = %s{slotName s};")
        $"private %s{self}(byte tag%s{cat parameters}) {{ Tag = tag;%s{cat assigns} }}"

    let cases = layout.Cases |> List.indexed

    let caseMembers =
        cases
        |> List.collect (fun (tag, (name, caseFields)) ->
            let args =
                slots
                |> List.map (fun slot ->
                    match caseFields |> List.tryFindIndex (fun (_, s) -> s = slot) with
                    | Some i -> write (typeToString (fst caseFields.[i])) slot $"item%d{i + 1}"
                    | None -> "default")

            let ctorArgs = String.concat ", " (string tag :: args)

            let builder =
                if caseFields.IsEmpty then
                    $"public static %s{self} %s{declaredTypeName name} => new(%s{ctorArgs});"
                else
                    let parameters =
                        caseFields
                        |> List.mapi (fun i (t, _) -> $"%s{typeToString t} item%d{i + 1}")
                        |> String.concat ", "

                    $"public static %s{self} %s{declaredTypeName name}(%s{parameters}) => new(%s{ctorArgs});"

            let readers =
                caseFields
                |> List.mapi (fun i (t, slot) ->
                    let ts = typeToString t
                    $"public %s{ts} %s{structFieldName name i} => %s{read ts slot};")

            builder :: readers)

    let hasEq = materialized |> List.exists (fun m -> m.StartsWith "public bool Equals(")

    let equality =
        if hasEq then
            []
        else
            let arms =
                cases
                |> List.filter (fun (_, (_, caseFields)) -> not caseFields.IsEmpty)
                |> List.map (fun (tag, (name, caseFields)) ->
                    let tests =
                        caseFields
                        |> List.mapi (fun i (t, _) ->
                            let f = structFieldName name i
                            $"System.Collections.Generic.EqualityComparer<%s{typeToString t}>.Default.Equals(%s{f}, other.%s{f})")

                    let test = String.concat " && " tests
                    $"%d{tag} => %s{test}, ")

            let hashCases =
                cases
                |> List.filter (fun (_, (_, caseFields)) -> not caseFields.IsEmpty)
                |> List.map (fun (tag, (name, caseFields)) ->
                    let adds = caseFields |> List.mapi (fun i _ -> $"h.Add(%s{structFieldName name i}); ")
                    $"case %d{tag}: %s{cat adds}break; ")

            [ $"public bool Equals(%s{self} other) => Tag == other.Tag && Tag switch {{ %s{cat arms}_ => true }};"
              $"public override int GetHashCode() {{ var h = new System.HashCode(); h.Add(Tag); switch (Tag) {{ %s{cat hashCases}}} return h.ToHashCode(); }}" ]

    let toString =
        let arms =
            cases
            |> List.map (fun (tag, (name, caseFields)) ->
                if caseFields.IsEmpty then
                    $"%d{tag} => \"%s{escapeStringLiteral (shownCaseName name)}\", "
                else
                    let parts =
                        caseFields
                        |> List.mapi (fun i _ ->
                            let sep = if i = 0 then "" else ", "
                            $"\"%s{sep}Item%d{i + 1} = \" + Bjolang.Runtime.BjoNum.ShowField(%s{structFieldName name i})")
                        |> String.concat " + "

                    $"%d{tag} => \"%s{declaredTypeName name} {{ \" + %s{parts} + \" }}\", ")

        $"public override string ToString() => Tag switch {{ %s{cat arms}_ => \"\" }};"

    fields
    @ [ "public readonly byte Tag;"; constructor ]
    @ caseMembers
    @ materialized
    @ equality
    @ [ $"public override bool Equals(object? obj) => obj is %s{self} other && Equals(other);"; toString ]

/// Emits the C# interface, box class, and auto-generated implementation that
/// make `(dyn Trait ...)` a usable dynamic type.
///
/// Emitted directly from `TTrait` rather than a standalone `TImpl`: it exists
/// purely because the trait exists, so importing modules re-derive it rather
/// than importing it from metadata. Nothing here depends on which impls happen
/// to be in scope.
///
/// The receiver parameter is removed from the dynamic interface signature at
/// its exact parameter index (e.g. in `fold`, where it is the third argument)
/// and restored in place by forwarding methods. `TypedAST.dynSafety` guarantees
/// that the implementor appears exactly once as a direct parameter.
let private generateDynTrio
    (ctx: CodegenContext)
    (traitName: Name)
    (implementorVar: Name)
    (assocTypes: Name list)
    (signatures: Map<Name, HMType>)
    : unit =

    let quoted (v: Name) = Name.ofString("'" + Name.text v)
    let implVar = quoted implementorVar
    let assocTexts = assocTypes |> List.map Name.text
    let iface = sanitizeName traitName
    let dynIface = sanitizeIdent (Naming.dynInterfaceName (Name.text traitName))
    let box = sanitizeIdent (Naming.dynBoxName (Name.text traitName))
    let dynImpl = sanitizeIdent (Naming.dynImplName (Name.text traitName))

    /// `<A, B>`, or empty string if empty (since `<>` is invalid C# syntax for type parameters).
    let angled (vars: string list) =
        if vars.IsEmpty then ""
        else "<" + String.concat ", " vars + ">"

    let assocParams = assocTypes |> List.map (fun a -> typeParamNameOf (quoted a))
    let implParam = typeParamNameOf implVar

    // `Foldable<T_col, T_item>` — the dictionary the box dispatches through;
    // the trait applied to the implementor and every associated type in
    // declaration order.
    let dictType = iface + angled (implParam :: assocParams)
    let dynType = dynIface + angled assocParams

    // Class type parameters are in scope for each method body, just like for a
    // normal impl. The indented context is passed through so members stay inside
    // the class.
    let classCtx (c: CodegenContext) (vars: Name list) =
        { c with TypeParams = vars |> List.map typeParamKey |> Set.ofList }

    let classTyVarNames = implVar :: (assocTypes |> List.map quoted)

    /// Deconstructs a trait method into the information needed across the three dynamic classes.
    let methods =
        signatures
        |> Name.entriesByText
        |> List.choose (fun (mName, mType) ->
            match mType with
            | TFun(args, ret, eff) ->
                let receiver = args |> List.findIndex ((=) (TVar implVar))

                // Method-level generic variables (e.g. `fold`'s `%acc`). C# allows
                // generic interface methods, so unlike Rust, no vtable restriction
                // is needed here.
                let methodVars =
                    collectTypeVars mType
                    |> List.distinct
                    |> List.filter (fun v -> not (List.contains v classTyVarNames))

                Some(mName, args, ret, eff, receiver, methodVars)
            | _ -> None)

    // The superclasses the box implements as well (`dynSuperclasses`), each
    // with the field that holds the boxed value's dictionary for it.
    let superclasses =
        match Map.tryFind traitName ctx.Registry.Traits with
        | Some info ->
            dynSuperclasses ctx.Registry info
            |> List.choose (fun s -> Map.tryFind s ctx.Registry.Traits |> Option.map (fun si -> s, si))
            |> List.mapi (fun i (s, si) -> s, si, $"super%d{i}")
        | None -> []

    /// A superclass's methods in the box's variables: its implementor is the
    /// boxed value's type, and a method generic with the name of one of the
    /// box's class type parameters is renamed apart from it.
    let superMethods (superName: Name) (info: TraitInfo) =
        let own = Name.ofString("'" + Name.text info.ImplementorVar)

        info.Signatures
        |> Name.entriesByText
        |> List.choose (fun (mName, mType) ->
            let clashing =
                collectTypeVars mType
                |> List.distinct
                |> List.filter (fun v -> v <> own && List.contains v classTyVarNames)

            let subst =
                (own, TVar implVar) :: (clashing |> List.map (fun v -> v, TVar(Name.ofString(Name.text v + "_" + sanitizeName superName))))
                |> Map.ofList

            match substTypeVars subst mType with
            | TFun(args, ret, eff) as t ->
                let receiver = args |> List.findIndex ((=) (TVar implVar))

                let methodVars =
                    collectTypeVars t
                    |> List.distinct
                    |> List.filter (fun v -> not (List.contains v classTyVarNames))

                Some(mName, args, ret, eff, receiver, methodVars)
            | _ -> None)

    /// Every member of the box and of its interface: the trait's methods,
    /// dispatched through `dict`, and each superclass's, dispatched through
    /// its field under a name that says whose it is. Each is the member's
    /// name, the dictionary's method, the field, and the method as `methods`
    /// gives it.
    let members =
        (methods
         |> List.map (fun (mName, args, ret, eff, receiver, methodVars) ->
             sanitizeName mName, sanitizeName mName, "dict", args, ret, eff, receiver, methodVars))
        @ (superclasses
           |> List.collect (fun (s, si, field) ->
               superMethods s si
               |> List.map (fun (mName, args, ret, eff, receiver, methodVars) ->
                   $"%s{sanitizeName s}_%s{sanitizeName mName}", sanitizeName mName, field, args, ret, eff, receiver, methodVars)))

    /// Parameters remaining after removing the receiver parameter, in original order.
    let withoutReceiver (args: HMType list) (receiver: int) =
        args |> List.indexed |> List.filter (fun (i, _) -> i <> receiver)

    /// A method's C# signature under `name`, which is an identifier already.
    let signature (name: string) (ret: HMType) (eff: Effect) (methodVars: Name list) (parameters: (int * HMType) list) =
        let ps =
            parameters
            |> List.map (fun (i, t) -> $"%s{typeToString t} arg%d{i}")
            |> String.concat ", "

        $"%s{returnTypeString eff ret} %s{name}%s{angled (methodVars |> List.map typeParamNameOf)}(%s{ps})"

    /// Forwarding call to `target`'s `dictMethod`, an identifier already,
    /// re-inserting the receiver argument at its original index.
    let forward (target: string) (dictMethod: string) (methodVars: Name list) (args: HMType list) (receiver: int) (receiverArg: string) =
        let arguments =
            args
            |> List.mapi (fun i _ -> if i = receiver then receiverArg else $"arg%d{i}")
            |> String.concat ", "

        // Explicit type arguments. C# usually infers them, but not when a
        // variable appears only in the return type; explicitly emitting them
        // is simpler than detecting inference edge cases.
        $"%s{target}.%s{dictMethod}%s{angled (methodVars |> List.map typeParamNameOf)}(%s{arguments})"

    // --- Interface exposed by a dynamic box ---------------------------------
    indent ctx
    appendLine ctx $"public interface %s{dynIface}%s{angled assocParams} {{"

    withIndent ctx (fun c ->
        let c = classCtx c (assocTypes |> List.map quoted)

        for (name, _, _, args, ret, eff, receiver, methodVars) in members do
            indent c
            appendLine c $"%s{signature name ret eff methodVars (withoutReceiver args receiver)};")

    indent ctx
    appendLine ctx "}"

    // --- Dynamic box implementation ----------------------------------------
    indent ctx
    appendLine ctx $"public sealed class %s{box}%s{angled (implParam :: assocParams)} : %s{dynType} {{"

    withIndent ctx (fun c ->
        let c = classCtx c classTyVarNames

        // The boxed value's dictionary for each superclass, `Named<T_a>`.
        // A superclass has no associated types (`superclassesBoxable`).
        let superDicts =
            superclasses |> List.map (fun (s, _, field) -> $"%s{sanitizeName s}<%s{implParam}>", field)

        indent c
        appendLine c $"private readonly %s{implParam} value;"
        indent c
        appendLine c $"private readonly %s{dictType} dict;"

        for (superDict, field) in superDicts do
            indent c
            appendLine c $"private readonly %s{superDict} %s{field};"

        let superParams = superDicts |> List.map (fun (t, field) -> $", %s{t} %s{field}") |> String.concat ""
        let superAssigns = superDicts |> List.map (fun (_, field) -> $" this.%s{field} = %s{field};") |> String.concat ""
        let superArgs = superDicts |> List.map (fun (_, field) -> $", %s{field}") |> String.concat ""

        indent c
        appendLine c $"private %s{box}(%s{implParam} v, %s{dictType} d%s{superParams}) {{ value = v; dict = d;%s{superAssigns} }}"

        // Dictionaries first, the trait's and then each superclass's, and the
        // value last, so `Make` signatures match conditional impl `Make`
        // factory signatures.
        //
        // A static `Make` method is used instead of direct instantiation: the
        // return type is the erased interface.
        indent c
        appendLine c
            $"public static %s{dynType} Make(%s{dictType} d%s{superParams}, %s{implParam} v) => new %s{box}%s{angled (implParam :: assocParams)}(v, d%s{superArgs});"

        for (name, dictMethod, field, args, ret, eff, receiver, methodVars) in members do
            let head = signature name ret eff methodVars (withoutReceiver args receiver)
            let body = forward field dictMethod methodVars args receiver "value"
            indent c
            appendLine c $"public %s{head} => %s{body};")

    indent ctx
    appendLine ctx "}"

    // --- Auto-implementation of the trait for the dyn type itself -----------
    //
    // The trait applied to the dyn type and its pinned associated types, e.g.:
    // `Foldable<Foldable_Dyn<T_item>, T_item>`.
    let dynImplBase = String.concat ", " (dynType :: assocParams)

    indent ctx
    appendLine ctx $"public sealed class %s{dynImpl}%s{angled assocParams} : %s{iface}<%s{dynImplBase}> {{"

    withIndent ctx (fun c ->
        let c = classCtx c (assocTypes |> List.map quoted)

        indent c
        appendLine c $"public static readonly %s{dynImpl}%s{angled assocParams} Instance = new();"

        for (mName, args, ret, eff, receiver, methodVars) in methods do
            // The receiver stays in its original parameter position as the
            // dyn-type; invocation forwards to it.
            let parameters =
                args
                |> List.indexed
                |> List.map (fun (i, t) -> if i = receiver then i, TCon(Name.ofString(Naming.dynTypeName (Name.text traitName) assocTexts), assocTypes |> List.map (fun a -> TVar(quoted a))) else i, t)

            let dropped = parameters |> List.filter (fun (i, _) -> i <> receiver)

            let arguments =
                dropped |> List.map (fun (i, _) -> $"arg%d{i}") |> String.concat ", "

            indent c

            appendLine c
                $"public %s{signature (sanitizeName mName) ret eff methodVars parameters} => arg%d{receiver}.%s{sanitizeName mName}%s{angled (methodVars |> List.map typeParamNameOf)}(%s{arguments});")

    indent ctx
    appendLine ctx "}"

    // --- Each superclass's implementation for the dyn type ------------------
    //
    // `Named<Greet_Dyn>`, forwarding to the box, which forwards to the boxed
    // value's own: what `registerDynImpl` registers, named as
    // `buildEvidence` names it (`implClassName`).
    let dynTypeKey = Name.ofString(Naming.dynTypeName (Name.text traitName) assocTexts)
    let dynTypeHM = TCon(dynTypeKey, assocTypes |> List.map (fun a -> TVar(quoted a)))

    for (s, si, _) in superclasses do
        let className = implClassName (sanitizeName s) (implKey dynTypeHM).Value

        indent ctx
        appendLine ctx $"public sealed class %s{className}%s{angled assocParams} : %s{sanitizeName s}<%s{dynType}> {{"

        withIndent ctx (fun c ->
            let c = classCtx c (assocTypes |> List.map quoted)

            indent c
            appendLine c $"public static readonly %s{className}%s{angled assocParams} Instance = new();"

            for (mName, args, ret, eff, receiver, methodVars) in superMethods s si do
                let parameters =
                    args |> List.indexed |> List.map (fun (i, t) -> if i = receiver then i, dynTypeHM else i, t)

                // The receiver is the target of the call, not an argument.
                let arguments =
                    args
                    |> List.indexed
                    |> List.filter (fun (i, _) -> i <> receiver)
                    |> List.map (fun (i, _) -> $"arg%d{i}")
                    |> String.concat ", "

                let call =
                    $"arg%d{receiver}.%s{sanitizeName s}_%s{sanitizeName mName}%s{angled (methodVars |> List.map typeParamNameOf)}(%s{arguments})"

                indent c
                appendLine c $"public %s{signature (sanitizeName mName) ret eff methodVars parameters} => %s{call};")

        indent ctx
        appendLine ctx "}"

let rec generateDecl (ctx: CodegenContext) (decl: TDecl) : unit =
    match decl with
    | TDefun (name, tyArgs, args, kwArgs, restArg, retType, effect, body, r) ->
        let ctx =
            { ctx with
                TypeParams = tyArgs |> List.map typeParamKey |> Set.ofList
                SelfCall = Some(name, tyArgs |> List.map typeParamNameOf) }

        let genericParams =
            if tyArgs.IsEmpty then ""
            else
                let tyArgsStr = tyArgs |> List.map typeParamNameOf |> String.concat ", "
                $"<%s{tyArgsStr}>"

        // Both entries below carry it: the keyword-free twin is a second
        // signature over the same type parameters, and C# requires the clause
        // on every declaration that introduces them.
        let constraintClause =
            Map.tryFind name ctx.ClrConstraints |> Option.defaultValue ""

        // Determine the C# method name for this binding. If the user defined a variable that shadows a built-in function, this assigns it a unique name so it doesn't cause a C# naming collision.
        let emittedName = Prelude.moduleMemberName (Name.text name)

        // `#:no-inline` keeps the calls calls in .NET too: the JIT does not
        // copy the method into its callers.
        let modifiers =
            if Set.contains name ctx.Registry.NotInlined then
                "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)] public static "
            else "public static "

        generateMethod ctx r modifiers genericParams constraintClause emittedName args kwArgs restArg retType effect body KeywordParameters

        // The keyword-free entry, as a C# overload of the same name. Emitted
        // only where it can win anything: keywords that are constants and value types are
        // emitted as regular c# methods with named parameters. 
        //
        // We emit the body inline rather than calling a helper method to avoid 
        // duplicating `generateMethod`'s logic for async, iterators, and generics.
        if needsKeywordFreeEntry kwArgs then
            generateMethod ctx r modifiers genericParams constraintClause emittedName args kwArgs restArg retType effect body KeywordDefaultsOnly

    | TType (defs, _) 
    | TTypeRec (defs, _) ->
        for td in defs do
            // The declaration line, for the reason a method's signature is
            // mapped: a field whose type C# rejects is a diagnostic against it,
            // and unmapped it is reported against the generated file.
            lineDirective ctx td.Range

            let tyArgsStr = 
                if td.TypeArgs.IsEmpty then "" 
                else "<" + (td.TypeArgs |> List.map typeParamNameOf |> String.concat ", ") + ">"
            // A parameterized type materializes too; see `materializableImpl`.
            let materialized selfType target =
                materializedBody ctx.Registry td.Name td.TypeArgs.Length selfType tyArgsStr target

            // The dictionaries a conditional implementation is called through,
            // declared on the type itself or on a union's base.
            let support = materializedSupport ctx.Registry td.Name td.TypeArgs

            // The `: System.IComparable<T>` a materialized `Ord` adds. Written
            // where the declaration line is built, because the base clause
            // precedes the members: eligibility has to be known before the
            // first character of the type is emitted.
            let baseClause selfRef =
                match materializedInterfaces ctx.Registry td.Name td.TypeArgs.Length selfRef with
                | [] -> ""
                | interfaces -> " : " + String.concat ", " interfaces

            match td.Kind with
            | Record(fields, isStruct) ->
                let selfType = declaredTypeName td.Name
                let selfRef = $"%s{selfType}%s{tyArgsStr}"
                let fieldType (f: Ast.RecordField) =
                    typeToString (Annotations.resolveTypeAnnotation ctx.Registry f.Type)

                let members =
                    materialized selfRef (if isStruct then ValueRecord else OpenRecord)

                // A record with a mutable field is still a record — `with`,
                // `ToString` and the synthesized `Equals` are all wanted, and
                // all three are what a record has that a class does not. What
                // it cannot have is a *positional* parameter list, because a
                // primary constructor parameter of a record is init-only.
                //
                // So the whole field list moves into the body and the
                // constructor is written out. Doing it for every field rather
                // than only the mutable ones keeps construction positional and
                // in declaration order, which is what `TRecordMake` already
                // emits: splitting the list would have reordered the operands,
                // and evaluation order is not something to spend on a shorter
                // declaration.
                //
                // A `Struct` never reaches here with a mutable field — the
                // parser refuses the combination — so this is always the
                // reference-record path.
                if fields |> List.exists (fun f -> f.Mutable) then
                    let declarations =
                        fields
                        |> List.map (fun f ->
                            // `init` rather than a positional parameter for the
                            // immutable ones, so that `record-set`'s `with`
                            // still has something to assign.
                            if f.Mutable then $"public %s{fieldType f} %s{sanitizeName f.Name};"
                            else $"public %s{fieldType f} %s{sanitizeName f.Name} {{ get; init; }}")

                    let parameters =
                        fields
                        |> List.map (fun f -> $"%s{fieldType f} %s{sanitizeName f.Name}")
                        |> String.concat ", "

                    let assignments =
                        fields
                        |> List.map (fun f -> $"this.%s{sanitizeName f.Name} = %s{sanitizeName f.Name};")
                        |> String.concat " "

                    let constructor =
                        $"public %s{selfType}(%s{parameters}) {{ %s{assignments} }}"

                    // The hash a mutable record does not have.
                    //
                    // Materialization already writes one where there is an
                    // `Eq` implementation to write it from, and for a derived
                    // implementation that one throws too. This is the other
                    // case: a record with no implementation at all.
                    //
                    // Without it C# synthesizes a hash over all instance
                    // fields, the mutable one included, and a `Map` or a `Set`
                    // uses it without a word: the entry is simply lost the next
                    // time the field is written. Throwing needs no dictionary,
                    // so it reaches where materialization cannot.
                    //
                    // We don't override `Equals` here. C# automatically generates
                    // an `Equals` method that compares every instance field. That's
                    // exactly the behavior we want for a mutable record, so we just
                    // let C# do its thing.
                    let hashed =
                        if members |> List.exists (fun m -> m.Contains "GetHashCode") then
                            []
                        else
                            let shown = escapeStringLiteral (Naming.showTypeName (Name.text td.Name))

                            [ $"public override int GetHashCode() => throw new System.InvalidOperationException(\"%s{shown} has a mutable field, so it has no stable hash: it cannot be a Map or Set key. Compare it with = instead, or write an Eq implementation whose eq-hash reads only the immutable fields.\");" ]

                    indent ctx
                    append ctx $"public record %s{selfType}%s{tyArgsStr}%s{baseClause selfRef}"
                    appendTypeBody ctx (declarations @ [ constructor ] @ support @ members @ hashed)
                else
                    indent ctx
                    let kind = if isStruct then "record struct" else "record"
                    append ctx $"public %s{kind} %s{selfType}%s{tyArgsStr}("
                    for i, f in List.indexed fields do
                        if i > 0 then append ctx ", "
                        append ctx (fieldType f)
                        append ctx " "
                        append ctx (sanitizeName f.Name)
                    append ctx ")"
                    append ctx (baseClause selfRef)
                    appendTypeBody ctx (support @ members)
            | Union _ when (structUnionLayout ctx.Registry td.Name).IsSome ->
                let layout = (structUnionLayout ctx.Registry td.Name).Value
                let selfRef = declaredTypeName td.Name

                let interfaces =
                    $"System.IEquatable<%s{selfRef}>" :: materializedInterfaces ctx.Registry td.Name 0 selfRef

                let sep = ", "

                indent ctx
                append ctx $"public readonly struct %s{selfRef} : %s{interfaces |> String.concat sep}"
                appendTypeBody ctx (structUnionMembers td.Name layout (materialized selfRef ValueRecord))
            | Union cases ->
                let selfRef = $"%s{declaredTypeName td.Name}%s{tyArgsStr}"
                let nullCase = nullCaseOf ctx.Registry td.Name

                // Each case's index, which `generateMatch` switches on (see
                // `taggedUnionCases`).
                let tags = taggedUnionCases ctx.Registry td.Name

                let tagMember (n: Name) =
                    match tags |> Option.bind (List.tryFindIndex (fun c -> c = n)) with
                    | Some k -> [ $"public override int __Tag => %d{k};" ]
                    | None -> []

                // `null` says nothing of its type, so the attribute is what
                // lets the runtime print the case by its name.
                match nullCase with
                | Some n ->
                    indent ctx
                    appendLine ctx $"[Bjolang.Runtime.NullCase(\"%s{escapeStringLiteral (shownCaseName n)}\")]"
                | None -> ()

                // With a materialized `Eq`, the base and the cases are
                // classes: `Equals` and `GetHashCode` are then the base's, for
                // every case. A case record writes its own `Equals`, which
                // returns false for a value of another case before the
                // implementation runs, and C# rejects one written in its place.
                let ownsEquality = materializableImpl ctx.Registry (Name.ofString "Eq") td.Name td.TypeArgs.Length

                let baseTarget, caseTarget =
                    if ownsEquality then ClassUnionBase nullCase.IsSome, ClassCase
                    else UnionBase nullCase.IsSome, SealedCase

                let kind = if ownsEquality then "class" else "record"

                let equatable =
                    if not ownsEquality then baseClause selfRef
                    else
                        let interfaces =
                            $"System.IEquatable<%s{selfRef}>"
                            :: materializedInterfaces ctx.Registry td.Name td.TypeArgs.Length selfRef

                        " : " + String.concat ", " interfaces

                indent ctx
                appendLine ctx $"public abstract %s{kind} %s{selfRef}%s{equatable} {{"
                withIndent ctx (fun ctx ->
                    indent ctx
                    appendLine ctx $"private %s{declaredTypeName td.Name}() {{}}"

                    if tags.IsSome then
                        indent ctx
                        appendLine ctx "public abstract int __Tag { get; }"

                    // A materialized `Ord`'s `CompareTo`, and `Eq`'s members
                    // when the union is classes. See `materializedMembers`. The
                    // dictionaries go here too, for both: the cases reach them
                    // as members of the type they are nested in.
                    for m in support @ materialized selfRef baseTarget do
                        indent ctx
                        appendLine ctx m

                    for c in cases do
                        match c with
                        // The `null` case has no class: no value is of it.
                        | SimpleCase (n, _) when nullCase = Some n -> ()
                        | SimpleCase (n, _) ->
                            indent ctx
                            // One instance per closed type: every use of the
                            // case reads it rather than allocating.
                            let instance = $"public static readonly %s{declaredTypeName n} Instance = new();"
                            // By its name, as the `null` case prints.
                            let toString = $"public override string ToString() => \"%s{escapeStringLiteral (shownCaseName n)}\";"
                            let parens = if ownsEquality then "" else "()"
                            append ctx $"public sealed %s{kind} %s{declaredTypeName n}%s{parens} : %s{declaredTypeName td.Name}%s{tyArgsStr}"
                            appendTypeBody ctx (instance :: toString :: tagMember n @ materialized (declaredTypeName n) caseTarget)
                        | DataCase (n, ftypes, _) when ownsEquality ->
                            // What the record would have had, written out: the
                            // constructor, the properties, `Deconstruct` for the
                            // positional patterns, and the record's text.
                            let caseName = declaredTypeName n
                            let types = ftypes |> List.map (fun ft -> typeToString (Annotations.resolveTypeAnnotation ctx.Registry ft))
                            let items = types |> List.mapi (fun i _ -> $"Item%d{i + 1}")
                            let pairs = List.zip types items
                            let parameters = pairs |> List.map (fun (t, item) -> $"%s{t} %s{item}") |> String.concat ", "
                            let assignments = items |> List.map (fun item -> $"this.%s{item} = %s{item};") |> String.concat " "
                            let outs = pairs |> List.map (fun (t, item) -> $"out %s{t} %s{item}") |> String.concat ", "
                            let reads = items |> List.map (fun item -> $"%s{item} = this.%s{item};") |> String.concat " "

                            let shown =
                                items
                                |> List.mapi (fun i item ->
                                    let sep = if i = 0 then "" else ", "
                                    $" + \"%s{sep}%s{item} = \" + Bjolang.Runtime.BjoNum.ShowField(%s{item})")
                                |> String.concat ""

                            let members =
                                [ $"public %s{caseName}(%s{parameters}) {{ %s{assignments} }}" ]
                                @ (pairs |> List.map (fun (t, item) -> $"public %s{t} %s{item} {{ get; }}"))
                                @ [ $"public void Deconstruct(%s{outs}) {{ %s{reads} }}"
                                    $"public override string ToString() => \"%s{caseName} {{ \"%s{shown} + \" }}\";" ]
                                @ tagMember n

                            indent ctx
                            append ctx $"public sealed class %s{caseName} : %s{declaredTypeName td.Name}%s{tyArgsStr}"
                            appendTypeBody ctx members
                        | DataCase (n, ftypes, _) ->
                            indent ctx
                            append ctx $"public sealed record %s{declaredTypeName n}("
                            for i, ft in List.indexed ftypes do
                                if i > 0 then append ctx ", "
                                append ctx (typeToString (Annotations.resolveTypeAnnotation ctx.Registry ft))
                                append ctx $" Item%d{i+1}"
                            append ctx $") : %s{declaredTypeName td.Name}%s{tyArgsStr}"

                            // The record text C# writes, except that a field
                            // that holds a `null` case is written as its name.
                            // `ShowField` reads the name off the field's type.
                            let printMembers =
                                let fields =
                                    ftypes
                                    |> List.mapi (fun i _ ->
                                        let sep = if i = 0 then "" else ", "
                                        $"builder.Append(\"%s{sep}Item%d{i + 1} = \").Append(Bjolang.Runtime.BjoNum.ShowField(Item%d{i + 1}));")
                                    |> String.concat " "

                                $"protected override bool PrintMembers(System.Text.StringBuilder builder) {{ %s{fields} return true; }}"

                            appendTypeBody ctx (printMembers :: tagMember n @ materialized (declaredTypeName n) SealedCase)
                )
                indent ctx
                appendLine ctx "}"
            // A newtype is what it wraps at run time, so it has no class.
            | Alias _
            | Newtype _ -> ()

        // Whatever is emitted next is scaffolding until it says otherwise, as
        // after a method. An `Alias` emits nothing at all, so this is also what
        // drops the request it never took up.
        hiddenDirective ctx

    // An inline trait emits nothing at all. There is no valid C# interface for
    // `Monad<M>`: the parameter would have to be a type constructor.
    | TTrait (_, _, InlineTrait, _, _, _, _) -> ()

    // A trait that stands for a .NET interface emits no interface of its own —
    // the one it names already exists, and a second of the same shape would be
    // a different type that no .NET value implements.
    //
    // What it does emit is one generic method per declared member, constrained
    // by the interface. Every call goes through these, concrete or not, because
    // a constrained type parameter is the only place *every* member is
    // reachable: `int.Abs(x)` compiles, `int.IsZero(x)` and `byte.Abs(x)` do
    // not, those being explicit implementations. Written this way the question
    // never arises, and the JIT inlines the whole thing.
    | TTrait (name, targetVar, _, _, _, signatures, _) when
        (match Map.tryFind name ctx.Registry.Traits with
         | Some info -> info.ClrConstraint.IsSome
         | None -> false)
        ->
        let info = ctx.Registry.Traits[name]
        let clr = info.ClrConstraint.Value

        let implVar = Name.ofString("'" + Name.text targetVar)
        let implParam = typeParamNameOf implVar

        // The signatures are written over the implementor variable, so naming
        // the helper's type parameter after it makes them render as they stand.
        let applied =
            if clr.Args.IsEmpty then
                clr.InterfaceName
            else
                let argsStr = clr.Args |> List.map typeToString |> String.concat ", "
                $"%s{clr.InterfaceName}<%s{argsStr}>"

        indent ctx
        appendLine ctx $"public static class %s{clrHelperClassName (Name.text name)} {{"

        withIndent ctx (fun ctx ->
            for mName, mType in Name.entriesByText signatures do
                match Map.tryFind mName clr.Members, mType with
                | Some binding, TFun(argTypes, retType, _) ->
                    // A method may be generic in its own right; anything beyond
                    // the implementor is a type parameter of the helper too.
                    let extraVars =
                        (argTypes @ [ retType ])
                        |> List.collect collectTypeVars
                        |> List.distinct
                        |> List.filter (fun v -> typeParamKey v <> typeParamKey implVar)

                    let tyParams =
                        (implParam :: (extraVars |> List.map typeParamNameOf)) |> String.concat ", "

                    let ctx = { ctx with TypeParams = (implVar :: extraVars) |> List.map typeParamKey |> Set.ofList }

                    let parameters =
                        argTypes
                        |> List.mapi (fun i t -> $"%s{typeToString t} a%d{i}")
                        |> String.concat ", "

                    let arguments = argTypes |> List.mapi (fun i _ -> $"a%d{i}")

                    // A static member is named on the type parameter; an
                    // instance one takes its receiver from the first argument,
                    // which a method over the implementor has anyway.
                    let call =
                        if binding.IsStatic then
                            let allArgs = String.concat ", " arguments
                            $"%s{implParam}.%s{binding.MemberName}(%s{allArgs})"
                        else
                            match arguments with
                            | receiver :: rest ->
                                let restArgs = String.concat ", " rest
                                $"%s{receiver}.%s{binding.MemberName}(%s{restArgs})"
                            | [] ->
                                failwithf
                                    $"Type Error: '%s{Name.text mName}' is an instance member of '%s{clr.InterfaceName}', so it needs a receiver — it must take at least one argument."

                    indent ctx
                    appendLine ctx
                        $"public static %s{typeToString retType} %s{sanitizeName mName}<%s{tyParams}>(%s{parameters}) where %s{implParam} : %s{applied} => %s{call};"
                | _ -> ())

        indent ctx
        appendLine ctx "}"

    | TTrait (name, targetVar, _, _, assocTypes, signatures, _) ->
        // Helper to collect all TVar names from a type
        let rec collectTVars t =
            match t with
            | TVar v -> [v]
            | TCon(_, args) -> List.collect collectTVars args
            | TFun(args, ret, _) -> (List.collect collectTVars args) @ collectTVars ret
            | TTuple args -> List.collect collectTVars args
            | TAssoc(_, _, impl) -> collectTVars impl
            | TNum(carrier, _) -> collectTVars carrier
            | _ -> []

        indent ctx
        // Class-level type params: the implementor var + associated types
        let classTyParamsList = targetVar :: assocTypes
        let tyParams = classTyParamsList |> List.map typeParamNameOf |> String.concat ", "
        let asComparer = comparerInterface ctx.Registry name (typeParamNameOf targetVar)

        let bases =
            match asComparer with
            | Some(iface, _) -> $" : %s{iface}, BjolangRuntime.IEvidence"
            | None -> ""

        // What the methods' signatures require of the implementor, as C#
        // refuses the interface without it.
        let implementorWhere =
            let target = TVar(Name.ofString("'" + typeParamKey targetVar))

            ClrConstraints.traitBounds ctx.Registry name
            |> List.map (fun b -> typeToString target, clrBoundText id b)
            |> formatWhere

        appendLine ctx $"public interface %s{sanitizeName name}<%s{tyParams}>%s{bases}%s{implementorWhere} {{"
        withIndent ctx (fun ctx ->
            // The raw trait signature uses unprimed names (e.g. "col"),
            // but the TVars in the resolved HMType are primed (e.g. "'col").
            let classTyVarNames = classTyParamsList |> List.map (fun v -> Name.ofString("'" + Name.text v))

            // Each member's own `(where ...)`, if the trait gave it one: the
            // slot takes one dictionary ahead of the ordinary arguments, and
            // the impl methods carry the same leading parameter — injected at
            // inference — so slot and override agree.
            let memberWheres =
                match Map.tryFind name ctx.Registry.Traits with
                | Some info -> info.MemberWheres
                | None -> Map.empty

            for mName, mType in Name.entriesByText signatures do

                // The dictionary parameter types, in the trait's own variable
                // space: the constrained variable is a method generic, a pin
                // naming an associated type of *this* trait is the class-level
                // parameter that answers it, and a pin to a fresh variable is
                // one more method generic.
                let dictParamTypes =
                    match Map.tryFind mName memberWheres with
                    | Some cs ->
                        cs
                        |> List.map (fun c ->
                            let assocOrder =
                                match Map.tryFind c.TraitName ctx.Registry.Traits with
                                | Some i -> i.AssociatedTypes
                                | None -> []

                            let assocArgs =
                                assocOrder
                                |> List.map (fun a ->
                                    match c.Pins |> List.tryFind (fun (pn, _) -> pn = a) with
                                    | Some(_, t) -> t
                                    | None -> TAssoc(c.TraitName, a, c.TargetType))

                            TCon(c.TraitName, c.TargetType :: assocArgs))
                    | None -> []

                // Method-level generics: TVars in this method that aren't
                // class-level — including any a member's where clause
                // introduced, which appear only in its dictionary's type.
                let methodVars =
                    (collectTVars mType @ (dictParamTypes |> List.collect collectTVars))
                    |> List.distinct
                    |> List.filter (fun v -> not (List.contains v classTyVarNames))

                // A constrained member's slot renames its method generics out
                // of everyone's way. A C# method type parameter *shadows* a
                // class one of the same name, so a slot generic named `T_k`
                // read at an impl class `Addable_MapBuilder<T_k, T_v>` would
                // quietly rebind the class's `T_k` inside the member's own
                // signature — and the override then does not match its slot.
                // Interface matching ignores the names, so renaming here costs
                // nothing anywhere else.
                let mType, dictParamTypes, methodVars =
                    if dictParamTypes.IsEmpty then
                        mType, dictParamTypes, methodVars
                    else
                        let renameSubst =
                            methodVars |> List.map (fun v -> v, TVar(Name.ofString (Name.text v + "__w"))) |> Map.ofList

                        substTypeVars renameSubst mType,
                        dictParamTypes |> List.map (substTypeVars renameSubst),
                        methodVars |> List.map (fun v -> Name.ofString (Name.text v + "__w"))

                let methodTyParamsStr =
                    if methodVars.IsEmpty then ""
                    else "<" + (methodVars |> List.map typeParamNameOf |> String.concat ", ") + ">"

                match mType with
                | TFun (args, ret, eff) ->
                    indent ctx
                    // The slot carries the trait's colour, so that a dispatched
                    // call is an `await` on a `ValueTask<T>` rather than a call
                    // on a `T` that every implementation returns as a fiber.
                    // This is the whole of what an interface has to say about
                    // colour — one claim, in one place, ahead of knowing which
                    // implementation answers it.
                    append ctx (returnTypeString eff ret)
                    append ctx " "
                    append ctx (sanitizeName mName)
                    append ctx methodTyParamsStr
                    append ctx "("

                    let mutable first = true

                    for i, dictType in List.indexed dictParamTypes do
                        if not first then append ctx ", "
                        first <- false
                        append ctx (typeToString dictType)
                        append ctx $" _dict%d{i}"

                    for i, arg in List.indexed args do
                        if not first then append ctx ", "
                        first <- false
                        append ctx (typeToString arg)
                        append ctx $" arg%d{i}"

                    appendLine ctx ");"
                | _ -> () // Should be function

            // Every dictionary is the comparer too; whether a collection may
            // use the type's own members instead is each implementation's to say.
            match asComparer with
            | Some(_, members) ->
                for m in members @ [ "bool BjolangRuntime.IEvidence.AgreesWithClr => false;" ] do
                    indent ctx
                    appendLine ctx m
            | None -> ()
        )
        indent ctx
        appendLine ctx "}"

        // Emit the dynamic trait class trio immediately following the interface.
        // Generated only if the trait is dyn-safe (boxable), as determined by
        // its signature inspection.
        match Map.tryFind name ctx.Registry.Traits with
        | Some info when info.DynSafe = Ok() -> generateDynTrio ctx name targetVar assocTypes signatures
        | _ -> ()

    | TImpl (traitName, kind, holeArity, targetType, assocMap, dictFields, methods, _) ->
        // A blanket impl's target is a bare type variable, which becomes the
        // class's one type parameter: `Discard_Blanket<T_a> : Discard<T_a>`.
        let key = implKey targetType |> Option.defaultValue "Unknown"

        let sanitizedTraitName = sanitizeName traitName
        let className = implClassName sanitizedTraitName key

        // The class's type parameters are the impl's *fixed prefix*. For an
        // interface trait that is the whole target; for an inline trait the
        // trailing `holeArity` arguments belong to the trait's constructor
        // variable, so they are the method's business rather than the class's.
        let targetArgs =
            match targetType with
            | TCon(_, args) -> args
            // A tuple's elements are its arguments, as a constructor's are.
            | TTuple args -> args
            // The implementor *is* the argument for a blanket. Left as `[]`,
            // the class would take no type parameter and its `Instance` field
            // and interface clause would both name an undeclared `T_a`.
            | TVar _ -> [ targetType ]
            | _ -> []

        let prefixArgs = targetArgs |> List.truncate (max 0 (targetArgs.Length - holeArity))

        // Then one for each associated type of a dictionary the class holds,
        // in the order `Lowering.buildEvidence` passes them.
        let assocParamVars =
            match ChampMap.tryFind (RegistryKey.impl traitName key) ctx.Registry.ImplTargets with
            | Some target -> implAssocTypeArgs ctx.Registry target |> List.map (fun (_, v, a) -> assocTypeVar v a)
            | None -> []

        let typeParamVars =
            (prefixArgs |> List.collect collectTypeVars) @ assocParamVars |> List.distinct

        let tyParamsStr =
            if typeParamVars.IsEmpty then ""
            else "<" + (typeParamVars |> List.map typeParamNameOf |> String.concat ", ") + ">"

        // The class's own type parameters are in scope in every method body.
        let ctx = { ctx with TypeParams = typeParamVars |> List.map typeParamKey |> Set.ofList }

        let baseClause =
            match kind with
            | InlineTrait -> ""
            | InterfaceTrait ->
                let targetTypeStr = typeToString targetType
                let assocArgsStr =
                    assocMap
                    |> List.map (fun (_, t) -> typeToString t)
                    |> String.concat ", "
                let traitArgsStr =
                    if String.IsNullOrEmpty(assocArgsStr) then targetTypeStr
                    else $"%s{targetTypeStr}, %s{assocArgsStr}"
                $" : %s{sanitizedTraitName}<%s{traitArgsStr}>"

        // A `(where (Num %a))` is a C# `where` clause on the class, which every
        // method body reads `%a`'s members through.
        let whereStr =
            match ChampMap.tryFind (RegistryKey.impl traitName key) ctx.Registry.ImplTargets with
            | Some target -> clrWhereClauses ctx.Registry (clrConstraints ctx.Registry target)
            | None -> ""

        indent ctx
        appendLine ctx $"public sealed class %s{className}%s{tyParamsStr}%s{baseClause}%s{whereStr} {{"
        withIndent ctx (fun ctx ->
            // An inline trait has no interface to satisfy, so there is nothing
            // for a singleton to be an instance *of*: its landing pads are plain
            // static methods.
            //
            // A conditional impl has no singleton either, for a different
            // reason: it holds the dictionaries its `(where ...)` demands, and
            // those differ per instantiation — `ToStr_List<int>` needs the `int`
            // one — so there is no single value to share. It gets the fields, a
            // constructor and a factory instead, and every dispatch site builds
            // one. The allocation is a sealed object of exactly known type, so
            // the interface call through it stays devirtualizable.
            match kind, dictFields with
            | InterfaceTrait, [] ->
                indent ctx
                appendLine ctx $"public static readonly %s{className}%s{tyParamsStr} Instance = new();"
            | InterfaceTrait, _ ->
                let parameters =
                    dictFields
                    |> List.mapi (fun i (_, t) -> $"%s{typeToString t} d%d{i}")
                    |> String.concat ", "

                let arguments =
                    dictFields |> List.mapi (fun i _ -> $"d%d{i}") |> String.concat ", "

                for (name, t) in dictFields do
                    indent ctx
                    appendLine ctx $"private readonly %s{typeToString t} %s{sanitizeName name};"

                indent ctx
                appendLine ctx $"public %s{className}(%s{parameters}) {{"

                withIndent ctx (fun ctx ->
                    for i, (name, _) in List.indexed dictFields do
                        indent ctx
                        appendLine ctx $"this.%s{sanitizeName name} = d%d{i};")

                indent ctx
                appendLine ctx "}"

                // Named rather than left to `new`, so that `Lowering` can spell
                // the whole thing as one `Class::Make` identifier and let the
                // existing `::` path insert the class's type arguments.
                indent ctx
                appendLine ctx
                    $"public static %s{className}%s{tyParamsStr} Make(%s{parameters}) => new %s{className}%s{tyParamsStr}(%s{arguments});"

                // The dictionary for this very implementation, which a method
                // recursing at its own target type needs: `this`, under the
                // name `Lowering` refers to it by. A property rather than a
                // field, so it costs nothing to hold.
                let selfName = sanitizeName (Lowering.selfDictName traitName)
                let interfaceStr = baseClause.Substring(3)

                indent ctx
                appendLine ctx $"private %s{interfaceStr} %s{selfName} => this;"
            | InlineTrait, _ -> ()

            match kind with
            | InterfaceTrait when (comparerInterface ctx.Registry traitName "_").IsSome ->
                match agreementWithClr ctx.Registry traitName targetType dictFields with
                | Some agrees ->
                    indent ctx
                    appendLine ctx $"bool BjolangRuntime.IEvidence.AgreesWithClr => %s{agrees};"
                | None -> ()
            | _ -> ()

            let modifier =
                match kind with
                | InterfaceTrait -> "public "
                | InlineTrait -> "public static "

            for m in methods do
                match m with
                | TDefun (n, tyArgs, args, kwArgs, restArg, retType, effect, body, mr) ->
                    // Whatever is left over after the class's own parameters is
                    // a method-level generic and must be emitted as one. This is
                    // exactly the restriction inline traits lift: `bind`'s `'b`
                    // belongs to the method, not to the trait's target.
                    let classKeys = typeParamVars |> List.map typeParamKey |> Set.ofList
                    let methodOnlyTyArgs =
                        tyArgs |> List.filter (fun v -> not (Set.contains (typeParamKey v) classKeys))
                    let methodTyArgsStr =
                        if methodOnlyTyArgs.IsEmpty then ""
                        else "<" + (methodOnlyTyArgs |> List.map typeParamNameOf |> String.concat ", ") + ">"
                    // Include method-level type params in scope
                    let methodCtx =
                        { ctx with TypeParams = Set.union ctx.TypeParams (methodOnlyTyArgs |> List.map typeParamKey |> Set.ofList) }
                    // No twin for a trait-`impl` method: a keyword parameter on
                    // one is rejected before it reaches here, and an overload
                    // would in any case have no interface declaration to match.
                    generateMethod methodCtx mr modifier methodTyArgsStr "" (Name.text n) args kwArgs restArg retType effect body KeywordParameters
                | _ -> ()
        )
        indent ctx
        appendLine ctx "}"

    | TModule (name, decls, _) ->
        let isOuterDecl = function
            | TType _ | TTypeRec _ | TTrait _ | TImpl _ -> true
            | _ -> false

        for d in decls |> List.filter isOuterDecl do
            generateDecl ctx d

        let innerDecls = decls |> List.filter (not << isOuterDecl)

        // A static field initializer cannot contain statements, so module values
        // become static fields assigned by a static constructor. That is the last
        // place an IIFE would otherwise still be required.
        //
        // The four shapes are collected into *one* list in declaration order
        // rather than swept up a kind at a time, because the static constructor
        // assigns them in this order and one initializer may read a binding
        // above it. Taken kind by kind, a `def` reading a `def/mutable` declared
        // before it would have seen the field's default instead of its value —
        // silently, since C# is perfectly happy to read a zeroed static.
        let valueDefs =
            innerDecls
            |> List.choose (function
                | TDef(n, v, t, _) -> Some(Choice1Of4(n, v, t))
                | TDefMutable(n, v, t, _) -> Some(Choice2Of4(n, v, t))
                | TDefTuple(names, v, t, _) -> Some(Choice3Of4(names, v, t))
                | TDefPattern(pattern, v, binders, r) -> Some(Choice4Of4(pattern, v, binders, r))
                | _ -> None)

        let className = moduleClassName (Name.text name)

        indent ctx
        appendLine ctx $"public static class %s{className} {{"
        withIndent ctx (fun ctx ->
            // Emit factory methods for union cases. Two unions of the module
            // may each have a case of one name, and the module class holds the
            // factories of both: such a factory has its union's name in front.
            let sharedCaseNames =
                decls
                |> List.filter isOuterDecl
                |> collectDecls (function
                    | TType (defs, _) | TTypeRec (defs, _) ->
                        defs |> List.collect (fun td ->
                            match td.Kind with
                            | Union cases ->
                                cases |> List.map (function SimpleCase (n, _) | DataCase (n, _, _) -> declaredTypeName n)
                            | _ -> [])
                    | _ -> [])
                |> List.countBy id
                |> List.filter (fun (_, count) -> count > 1)
                |> List.map fst
                |> Set.ofList

            let factoryName (unionKey: Name) (caseKey: Name) =
                if Set.contains (declaredTypeName caseKey) sharedCaseNames then
                    declaredTypeName unionKey + "_" + declaredTypeName caseKey
                else
                    declaredTypeName caseKey

            for d in decls |> List.filter isOuterDecl do
                match d with
                | TType (defs, _) | TTypeRec (defs, _) ->
                    for td in defs do
                        let tyArgsStr = 
                            if td.TypeArgs.IsEmpty then "" 
                            else "<" + (td.TypeArgs |> List.map typeParamNameOf |> String.concat ", ") + ">"
                        match td.Kind with
                        | Union cases ->
                            let isStruct = (structUnionLayout ctx.Registry td.Name).IsSome

                            for c in cases do
                                match c with
                                // A struct union's cases are its own static members.
                                | SimpleCase (n, _)
                                | DataCase (n, [], _) when isStruct ->
                                    indent ctx
                                    appendLine ctx $"public static %s{declaredTypeName td.Name} %s{factoryName td.Name n}() => %s{declaredTypeName td.Name}.%s{declaredTypeName n};"
                                | DataCase (n, ftypes, _) when isStruct ->
                                    indent ctx
                                    append ctx $"public static %s{declaredTypeName td.Name} %s{factoryName td.Name n}("
                                    for i, ft in List.indexed ftypes do
                                        if i > 0 then append ctx ", "
                                        append ctx (typeToString (Annotations.resolveTypeAnnotation ctx.Registry ft))
                                        append ctx $" arg{i}"
                                    let argsListStr = String.concat ", " [for i in 0 .. ftypes.Length - 1 -> $"arg{i}"]
                                    appendLine ctx $") => %s{declaredTypeName td.Name}.%s{declaredTypeName n}(%s{argsListStr});"
                                | SimpleCase (n, _) when nullCaseOf ctx.Registry td.Name = Some n ->
                                    indent ctx
                                    appendLine ctx $"public static %s{declaredTypeName td.Name}%s{tyArgsStr} %s{factoryName td.Name n}%s{tyArgsStr}() => null!;"
                                | SimpleCase (n, _) ->
                                    indent ctx
                                    appendLine ctx $"public static %s{declaredTypeName td.Name}%s{tyArgsStr} %s{factoryName td.Name n}%s{tyArgsStr}() => %s{declaredTypeName td.Name}%s{tyArgsStr}.%s{declaredTypeName n}.Instance;"
                                | DataCase (n, ftypes, _) ->
                                    indent ctx
                                    append ctx $"public static %s{declaredTypeName td.Name}%s{tyArgsStr} %s{factoryName td.Name n}%s{tyArgsStr}("
                                    for i, ft in List.indexed ftypes do
                                        if i > 0 then append ctx ", "
                                        append ctx (typeToString (Annotations.resolveTypeAnnotation ctx.Registry ft))
                                        append ctx $" arg{i}"
                                    let argsListStr = String.concat ", " [for i in 0 .. ftypes.Length - 1 -> $"arg{i}"]
                                    appendLine ctx $") => new %s{declaredTypeName td.Name}%s{tyArgsStr}.%s{declaredTypeName n}(%s{argsListStr});"
                        | _ -> ()
                | _ -> ()

            // `readonly` for everything but a `def/mutable`, which `set!` has to
            // be able to write.
            let tupleElemTypes (tupleType: HMType) =
                match tupleType with
                | TTuple ts -> ts
                | _ ->
                    failwithf $"Expected a tuple in this binding but got %s{DotNetInterop.showType tupleType}"

            for d in valueDefs do
                match d with
                // A def of `(include-bytes ...)` is a property: a span cannot
                // be a field, and the data needs no initializer.
                | Choice1Of4(defName, (IncludeBytes(builtin, data)), defType) ->
                    indent ctx
                    appendLine ctx $"public static %s{typeToString defType} %s{Prelude.moduleMemberName (Name.text defName)} => %s{hoistIncludeBytes ctx builtin data};"
                | Choice1Of4(defName, _, defType) ->
                    indent ctx
                    appendLine ctx $"public static readonly %s{typeToString defType} %s{Prelude.moduleMemberName (Name.text defName)};"
                | Choice2Of4(defName, _, defType) ->
                    indent ctx
                    appendLine ctx $"public static %s{typeToString defType} %s{Prelude.moduleMemberName (Name.text defName)};"
                | Choice3Of4(names, _, tupleType) ->
                    for name, elemType in List.zip names (tupleElemTypes tupleType) do
                        // A `_` binds nothing, so it has no field.
                        if Name.text name <> "_" then
                            indent ctx
                            appendLine ctx $"public static readonly %s{typeToString elemType} %s{Prelude.moduleMemberName (Name.text name)};"
                | Choice4Of4(_, _, binders, _) ->
                    for name, bindType in binders do
                        indent ctx
                        appendLine ctx $"public static readonly %s{typeToString bindType} %s{Prelude.moduleMemberName (Name.text name)};"

            for d in innerDecls do
                match d with
                | TDef _
                | TDefMutable _
                | TDefTuple _
                | TDefPattern _ -> ()
                | _ -> generateDecl ctx d

            let initialized =
                valueDefs
                |> List.filter (function
                    | Choice1Of4(_, IncludeBytes _, _) -> false
                    | _ -> true)

            if not initialized.IsEmpty then
                indent ctx
                appendLine ctx $"static %s{className}() {{"

                // The initialisers run with no scope and no cancel token, not
                // in the environment of the code that uses the module first:
                // see `BjolangRuntime.EnterModuleInit`. Not a REPL entry: the
                // REPL initialises an entry at once, on purpose, in the
                // session's scope, which owns what the entry opens.
                let detached = not TypeEnv.compilingReplEntry.Value
                let env = freshName "__moduleEnv"

                if detached then
                    hiddenDirective ctx
                    indent ctx
                    appendLine ctx $"    BjolangRuntime.DynEnv %s{env} = BjolangRuntime.EnterModuleInit();"
                    indent ctx
                    appendLine ctx "    try {"

                let bodyCtx (f: CodegenContext -> unit) =
                    if detached then withIndent ctx (fun c -> withIndent c f) else withIndent ctx f

                // Each initialiser is a C# block of its own. Its locals, as
                // those of a `(begin (def out ...) ...)`, are then its own: two
                // initialisers that each bind `out` do not declare one C# local
                // twice. The initialisers share only the static fields.
                bodyCtx (fun c ->
                    for d in initialized do
                        indent c
                        appendLine c "{"
                        withIndent c (fun c ->
                        match d with
                        | Choice1Of4(defName, defValue, _)
                        | Choice2Of4(defName, defValue, _) ->
                            generateBlock c (Assign(Prelude.moduleMemberName (Name.text defName))) defValue
                        | Choice3Of4(names, defValue, _) ->
                            let tmp = freshName "__tuple"
                            generateBindingValue c (DeclareAndAssign(typeToString defValue.Type, tmp)) defValue

                            for i, name in List.indexed names do
                                // A `_` binds nothing, as in `TLetTuple`.
                                if Name.text name <> "_" then
                                    indent c
                                    appendLine c $"%s{Prelude.moduleMemberName (Name.text name)} = %s{tmp}.%s{CSharpTuple.itemName i};"
                        | Choice4Of4(pattern, defValue, binders, r) ->
                            let tmp = freshName "__bound"
                            generateBindingValue c (DeclareAndAssign(typeToString defValue.Type, tmp)) defValue

                            // The pattern's designations are locals, and a
                            // local spelled like the field it fills would hide
                            // it. Renamed here, where both spellings are known.
                            let locals =
                                binders |> List.map (fun (n, _) -> n, freshBinding "__part") |> Map.ofList

                            let views = ResizeArray<ViewFragment>()
                            indent c
                            append c $"if (%s{tmp} is "
                            generatePattern c views (renamePatternBinders locals pattern)
                            generateIsGuard c views
                            appendLine c ") {"

                            withIndent c (fun inner ->
                                for name, _ in binders do
                                    indent inner
                                    appendLine inner $"%s{Prelude.moduleMemberName (Name.text name)} = %s{Name.text locals[name]};")

                            indent c
                            appendLine c "}"

                            // `Exhaustiveness` has refused a pattern that can
                            // fail, so this is the `default:` of a switch over
                            // one case: unreachable, and emitted because C#
                            // calls a field assigned only inside an `if`
                            // unassigned.
                            indent c
                            appendLine c "else {"

                            withIndent c (fun inner ->
                                indent inner
                                appendLine inner $"throw BjolangRuntime.MatchFailure(\"%s{Lexer.formatPos r}\");")

                            indent c
                            appendLine c "}")
                        indent c
                        appendLine c "}")

                if detached then
                    hiddenDirective ctx
                    indent ctx
                    appendLine ctx "    } finally {"
                    indent ctx
                    appendLine ctx $"        BjolangRuntime.LeaveModuleInit(%s{env});"
                    indent ctx
                    appendLine ctx "    }"

                indent ctx
                appendLine ctx "}"
        )
        indent ctx
        appendLine ctx "}"

    | _ -> ()


/// `metadataDeps` is recorded in the assembly for downstream compilations to
/// link against; it is empty for an executable, which nothing links to.
/// `linkedDlls` is every assembly this compilation references, and each one
/// contributes a `using static` so that names re-exported through one DLL can
/// still be found in the class that actually defines them.
/// The cases of the builtin unions — `Syntax` and `CancelReason` — which are
/// defined in the runtime rather than declared by any `def/type`.
///
/// Seeded rather than collected, since there is no declaration anywhere to read
/// them off. With this in place the generic pattern and construction paths
/// handle them exactly as they handle a union the program declared —
/// `Bjolang.Runtime.Syntax.SList(var xs)` and `new Bjolang.Runtime.Syntax.SList(xs)`
/// — and no special case is needed.
// ---------------------------------------------------------------------------
// Loop-invariant string bounds
// ---------------------------------------------------------------------------

/// Maps string cursor builtins to their hoisted `StringBounds` runtime methods.
let private boundsSteps: Map<string, string> =
    Map
        [ "string-cursor-end?", "StringBoundsAtEnd"
          "string-cursor-ref", "StringBoundsRef"
          "string-cursor-next", "StringBoundsNext"
          "string-cursor-prev", "StringBoundsPrev"
          "string-cursor-ref+next", "StringBoundsRefNext" ]

/// The names that `expr` binds at its own node.
let private bindersAt (expr: TypedExpr) : Name list =
    let ofFun (fn: LocalFun) =
        fn.Params
        @ (fn.KeywordArgs |> List.map (fun (n, _, _) -> n))
        @ (fn.RestArg |> Option.map fst |> Option.toList)

    match expr.Node with
    | TLet(n, _, fn, _, _) -> n :: ofFun fn
    | TLetRec(bindings, _) -> bindings |> List.collect (fun (n, _, fn, _) -> n :: ofFun fn)
    | TLetTuple(names, _, _) -> names
    | TLetMutable(n, _, _) -> [ n ]
    | TLambda(args, _) -> args
    | TMatch(_, clauses) -> clauses |> List.collect (fun c -> AlphaRename.patternNames c.Pattern)
    | TDefMatch(binder, _, _, arms) ->
        AlphaRename.patternNames binder
        @ (arms |> List.collect (fun a -> AlphaRename.patternNames a.Pattern))
    | TLoop(members, _) ->
        members
        |> List.collect (fun m -> m.LoopName :: (m.Slots |> List.map fst) @ m.Locals)
    | _ -> []

/// Whether `name` is bound anywhere in `expr`.
let private bindsAnywhere (name: Name) (expr: TypedExpr) : bool =
    TypeVisitor.foldExpr (fun found e -> found || List.contains name (bindersAt e)) false expr

/// Rewrites the parts of a loop member's body that run in the member's own
/// iteration, in the C# method of the loop. `f` returns the rewritten node, or
/// None to look inside it.
///
/// Not rewritten:
/// - A lambda, a sequence, a hoisted body, a spawned call, a task event and a
///   local function. They run in a C# member of their own.
/// - The members of a nested loop. `hoistStringBounds` treats them as loops
///   of their own. The body that enters a nested loop runs in this iteration,
///   and is rewritten.
let rec private mapAtLevel (f: TypedExpr -> TypedExpr option) (expr: TypedExpr) : TypedExpr =
    match f expr with
    | Some rewritten -> rewritten
    | None ->
        match expr.Node with
        | TLambda _
        | TSeq _
        | THoist _
        | TBjo _
        | TTaskEvent _
        | TLoop(_, None) -> expr
        | TLet(name, true, fn, value, body) -> { expr with Node = TLet(name, true, fn, value, mapAtLevel f body) }
        | TLetRec(bindings, body) -> { expr with Node = TLetRec(bindings, mapAtLevel f body) }
        | TLoop(members, Some body) -> { expr with Node = TLoop(members, Some(mapAtLevel f body)) }
        | _ -> TypeVisitor.mapChildren (mapAtLevel f) expr

/// The argument lists of the jumps to member `index` of the loop whose member
/// body `expr` is. `level` is the number of loops between `expr` and that
/// loop. The same scopes as `LoopLowering.jumpsAt`.
let rec private jumpsTo (index: int) (level: int) (expr: TypedExpr) : TypedExpr list list =
    match expr.Node with
    | TRecur(depth, i, args) ->
        (if depth = level && i = index then [ args ] else []) @ List.collect (jumpsTo index level) args
    | TLambda _
    | TSeq _
    | THoist _
    | TBjo _ -> []
    | TLoop(members, bodyOpt) ->
        (members |> List.collect (fun m -> jumpsTo index (level + 1) m.Body))
        @ (bodyOpt |> Option.map (jumpsTo index level) |> Option.defaultValue [])
    | _ -> TypeVisitor.children expr |> List.collect (jumpsTo index level)

/// Hoists `StringBounds.Of(s)` before loops whose string binding does not change.
/// Rewrites loop-level cursor steps to `BjolangRuntime.StringBounds*` so the
/// backing array and byte length are loaded once instead of null-checked per step.
/// Inner loops are processed first so they re-hoist outer loop slots cleanly.
let private hoistStringBounds (ctx: CodegenContext) (decl: TDecl) : TDecl =
    let mutated =
        TypeVisitor.foldDecl
            (fun acc (e: TypedExpr) ->
                match e.Node with
                | TSet(n, _)
                | TLetMutable(n, _, _) -> Set.add n acc
                | _ -> acc)
            Set.empty
            decl

    let isStep (name: Name) =
        let text = Name.text name
        boundsSteps.ContainsKey text && builtinNamed ctx name = Some text

    let withWhile (members: TLoopMember list) (bodyOpt: TypedExpr option) : Set<int> =
        match bodyOpt with
        | None -> if members.Length = 1 then Set.singleton 0 else Set.empty
        | Some body ->
            if (LoopLowering.flatLoopEntry members body).IsSome then
                Set.singleton 0
            elif (LoopLowering.mergedLoopEntry members body).IsSome then
                Set.empty
            else
                let targets = members |> List.map (fun m -> LoopLowering.recurTargetsIn m.Body)

                let crossJump =
                    targets |> List.indexed |> List.exists (fun (i, t) -> t |> Set.exists (fun j -> j <> i))

                if members.Length > 1 && crossJump then
                    Set.empty
                else
                    targets
                    |> List.indexed
                    |> List.filter (fun (i, t) -> t.Contains i)
                    |> List.map fst
                    |> Set.ofList

    let hoistMember (index: int) (m: TLoopMember) : TLoopMember =
        // The strings that the member's own steps take, in the order found.
        let named = ResizeArray<Name * TypedExpr>()

        mapAtLevel
            (fun e ->
                match e.Node with
                | TApply({ Node = TIdent(step, _) }, [ ({ Node = TIdent(s, []) } as str); _ ], []) when
                    isStep step && not (named |> Seq.exists (fun (n, _) -> n = s))
                    ->
                    named.Add((s, str))
                    None
                | _ -> None)
            m.Body
        |> ignore

        let jumps = lazy (jumpsTo index 0 m.Body)

        // The string to get the bounds of before the `while`, if `s` does not
        // change in the loop.
        let sourceOf (s: Name) (str: TypedExpr) : TypedExpr option =
            if mutated.Contains s || bindsAnywhere s m.Body then
                None
            else
                let slotIndex =
                    List.tryFindIndex (fun l -> l = s) m.Locals
                    |> Option.orElse (m.Slots |> List.tryFindIndex (fun (n, _) -> n = s))

                match slotIndex with
                | Some k ->
                    let slot, slotType = m.Slots[k]

                    let passesOn (args: TypedExpr list) =
                        args.Length = m.Slots.Length
                        && (match args[k].Node with
                            | TIdent(a, []) -> a = m.Locals[k] || a = slot
                            | _ -> false)

                    if List.forall passesOn jumps.Value then
                        Some { str with Node = TIdent(slot, []); Type = slotType }
                    else
                        None
                | None ->
                    if ctx.GlobalBindings.ContainsKey s || Prelude.builtinNames.Contains s then
                        None
                    else
                        Some str

        let hoists =
            [ for s, str in named do
                  match sourceOf s str with
                  | Some source -> yield s, Gensym.fresh "_bounds", source
                  | None -> () ]

        if hoists.IsEmpty then
            m
        else
            let boundsOf = hoists |> List.map (fun (s, b, _) -> s, b) |> Map.ofList

            let rec rewrite (e: TypedExpr) : TypedExpr option =
                match e.Node with
                | TApply({ Node = TIdent(step, _) }, [ ({ Node = TIdent(s, []) } as str); cursor ], []) when
                    isStep step && boundsOf.ContainsKey s
                    ->
                    let bounds =
                        { str with
                            Node = TIdent(boundsOf[s], [])
                            Type = TCon((Name.ofString "StringBounds"), []) }

                    Some
                        { e with
                            Node = TForeignStaticCall("BjolangRuntime", boundsSteps[Name.text step], [ bounds; mapAtLevel rewrite cursor ], None) }
                | _ -> None

            let body = mapAtLevel rewrite m.Body
            ctx.StringBounds[body] <- hoists |> List.map (fun (_, b, source) -> Name.text b, source)
            { m with Body = body }

    let hoistLoop (e: TypedExpr) : TypedExpr =
        match e.Node with
        | TLoop(members, bodyOpt) ->
            let eligible = withWhile members bodyOpt

            if eligible.IsEmpty then
                e
            else
                let members =
                    members |> List.mapi (fun i m -> if eligible.Contains i then hoistMember i m else m)

                { e with Node = TLoop(members, bodyOpt) }
        | _ -> e

    TypeVisitor.mapDecl (TypeVisitor.mapExpr hoistLoop) decl

/// Finds the loops of `decl` that get a vector part (see `vectorLoopOf`), and
/// puts them in `ctx.VectorLoops`. Returns `decl` without the marks of
/// `VectorMarks`: each mark is replaced by the call that it marks.
///
/// Set the environment variable BJOLANG_NO_VECTORS to find no loops. The
/// compiler then writes the scalar loops only, which is the baseline that a
/// benchmark of the vector parts needs.
let private findVectorLoops (ctx: CodegenContext) (env: Env) (decl: TDecl) : TDecl =
    let evidence (traitName: string) (e: TypedExpr) =
        try
            Some(Lowering.buildEvidence env Lowering.Scope.Empty (Name.ofString traitName) e.Type e.Range "for a vector loop")
        with _ ->
            None

    if isNull (Environment.GetEnvironmentVariable "BJOLANG_NO_VECTORS") then
        decl
        |> TypeVisitor.foldDecl
            (fun () e ->
                match e.Node with
                | TLoop(members, Some body) ->
                    match LoopLowering.flatLoopEntry members body with
                    | Some(member_, _) ->
                        vectorLoopOf ctx evidence member_
                        |> Option.iter (fun v -> ctx.VectorLoops[member_.LoopName] <- v)
                    | None -> ()
                | _ -> ())
            ()

    let unmark (e: TypedExpr) =
        match e.Node with
        | TApply({ Node = TIdent(((Name.Is VectorMarks.ElementMark) | (Name.Is VectorMarks.StepMark)), _) }, args, []) -> List.last args
        | _ -> e

    TypeVisitor.mapDecl (TypeVisitor.mapExpr unmark) decl

let builtinUnionCases: Map<Name, UnionCaseInfo> =
    let syntaxCases =
        [ "SSym"; "SDatum"; "SInt"; "SStr"; "SChar"; "SKey"; "SList"; "SPunct" ]
        |> List.map (fun name -> Name.ofString name, { ParentTypeName = Name.ofString "Syntax"; IsDataCase = true })

    // `Deadline` and `Scope-Ended` carry nothing, so they are *values* rather
    // than calls and take the nullary path — which is what `IsDataCase = false`
    // selects.
    let cancelReasonCases =
        [ "Requested", true; "Deadline", false; "Scope-Ended", false; "Failed", true ]
        |> List.map (fun (name, isData) ->
            Name.ofString name, { ParentTypeName = Name.ofString "CancelReason"; IsDataCase = isData })

    syntaxCases @ cancelReasonCases |> Map.ofList

/// The names that arrive already bound, from `using static BjolangRuntime`.
///
/// A module may declare a binding of its own called `list`, and an importer
/// then has two of that name in scope with nothing in the identifier to say
/// which. Read off `Prelude` rather than listed here: the builtins are what
/// that environment *is*, and a second copy would go stale the first time one
/// was added.
let private builtinBindings: Set<Name> = Prelude.builtinNames

/// The C# `where` clauses a function's CLR constraints amount to.
///
/// `""` when it has none, which is every function in a program that never
/// writes one — so this is also what keeps the emitted C# byte-identical for
/// everything that came before.
let private clrConstraintClauses (env: Env) (decls: TDecl list) : Map<Name, string> =
    let fromTraits =
        env.Bindings
        |> NameMap.map (fun _ binding ->
            let (Scheme(_, constraints, _)) = binding.Scheme
            clrWhereBounds env.Registry constraints)

    // What a generic function's use of .NET generics requires of its type
    // parameters. See `ClrConstraints.infer`.
    let inferred =
        ClrConstraints.infer env.Registry decls
        |> Map.map (fun _ bounds ->
            bounds
            |> List.map (fun (p, b) ->
                let text =
                    match b with
                    | ClrConstraints.ValueType -> "struct"
                    | ClrConstraints.ReferenceType -> "class"
                    | ClrConstraints.Constructor -> "new()"
                    | ClrConstraints.Implements t -> typeToString t

                typeParamName p, text))

    Seq.append (NameMap.keys fromTraits) (Map.keys inferred)
    |> Seq.distinct
    |> Seq.choose (fun name ->
        let all =
            (NameMap.tryFind name fromTraits |> Option.defaultValue [])
            @ (Map.tryFind name inferred |> Option.defaultValue [])

        if all.IsEmpty then None else Some(name, formatWhere all))
    |> Map.ofSeq

/// `decl` with each newtype's constructor and pattern taken out: `(Banana x)`
/// is `x` at run time, and the pattern `(Banana p)` is `p`. What is left has
/// newtypes only in its types, which `typeToString` spells as what they wrap.
let rec private eraseNewtypeTerms (decl: TDecl) : TDecl =
    let rec pat (p: TypedPattern) : TypedPattern =
        match p.Node with
        | TPConstruct(name, [ inner ]) when isNewtypeKey name -> pat inner
        | _ -> TypeVisitor.mapPatternChildrenWith id pat p

    let rec expr (e: TypedExpr) : TypedExpr =
        let e = TypeVisitor.mapChildren expr e

        match e.Node with
        | TApply({ Node = TIdent(name, _) }, [ value ], []) when isNewtypeKey name -> value
        | TMatch(target, clauses) ->
            { e with Node = TMatch(target, clauses |> List.map (fun c -> { c with Pattern = pat c.Pattern })) }
        | TDefMatch(binder, scrutinee, sequel, arms) ->
            let arms = arms |> List.map (fun (a: TDefMatchArm) -> { a with Pattern = pat a.Pattern })
            { e with Node = TDefMatch(pat binder, scrutinee, sequel, arms) }
        | _ -> e

    match decl with
    | TDefPattern(pattern, value, binders, r) -> TDefPattern(pat pattern, expr value, binders, r)
    | TModule(name, decls, r) -> TModule(name, List.map eraseNewtypeTerms decls, r)
    | TImpl(traitName, kind, holeArity, targetType, assoc, dicts, methods, r) ->
        TImpl(traitName, kind, holeArity, targetType, assoc, dicts, List.map eraseNewtypeTerms methods, r)
    | _ -> TypeVisitor.mapDecl expr decl

let generateProgram
    (env: Env)
    (metadata: ModuleMetadata.Published)
    (linkedDlls: string list)
    (mainModulePath: string)
    (decls: TDecl list)
    : string =
    let registry = env.Registry
    emittedConstantDefaults.Value <- []

    // `prune` raises when the implementor has no implementation. That was
    // reported during checking, so here it only means "not reducible".
    reduceProjection.Value <- fun t -> try Some(Unification.prune registry t) with _ -> None
    newtypes.Value <- registry.Newtypes

    let decls = if newtypes.Value.IsEmpty then decls else List.map eraseNewtypeTerms decls

    let unionCases =
        decls
        |> collectDecls (function
            | TType (defs, _) | TTypeRec (defs, _) ->
                defs |> List.collect (fun td ->
                    match td.Kind with
                    | Union cases ->
                        cases |> List.map (fun c ->
                            match c with
                            | SimpleCase (name, _) -> name, { ParentTypeName = td.Name; IsDataCase = false }
                            | DataCase (name, _, _) -> name, { ParentTypeName = td.Name; IsDataCase = true }
                        )
                    | _ -> []
                )
            | _ -> []
        )
        // A declared case is keyed by the module that declared it, so it cannot
        // land on one of the builtin names here — a program's own `SList` is
        // `main__SList`. The two sets merge rather than compete.
        |> List.fold (fun acc (n, info) -> Map.add n info acc) builtinUnionCases

    // Two names a module binds that C# spells alike: `a-b` and `asubb`, `a?`
    // and `a_QMARK`. Mangling is not injective, and the module class would
    // declare the member twice (CS0111, CS0102).
    for d in decls do
        match d with
        | TModule (_, innerDecls, _) ->
            innerDecls
            |> List.collect (function
                | TDef (n, _, _, r)
                | TDefMutable (n, _, _, r)
                | TDefun (n, _, _, _, _, _, _, _, r) -> [ (n, r) ]
                | TDefTuple (names, _, _, r) -> names |> List.map (fun n -> (n, r))
                | TDefPattern (_, _, binders, r) -> binders |> List.map (fun (n, _) -> (n, r))
                | _ -> [])
            |> List.distinctBy fst
            |> List.groupBy (fun (n, _) -> Prelude.moduleMemberName (Name.text n))
            |> List.iter (fun (spelled, named) ->
                match named with
                | (first, _) :: (second, r) :: _ ->
                    codegenError
                        r
                        $"'%s{Name.text first}' and '%s{Name.text second}' are both '%s{spelled.TrimStart '@'}' in the C# this module is compiled to, which cannot declare one name twice. Rename one of them."
                | _ -> ())

            // The same for types: `Some-clash` and `Somesubclash` are one C#
            // class, and so are their impl classes (CS0101). An alias declares
            // nothing. A newtype has no class, but its impls do, named after
            // it. The cases of a union are checked within it, since each
            // union's cases are its own.
            let bare (key: Name) =
                match Naming.typeKeyParts (Name.text key) with
                | Some (_, name) -> name
                | None -> Name.text key

            let reportClashes (named: (Name * Lexer.Range) list) =
                named
                |> List.distinctBy fst
                |> List.groupBy (fun (n, _) -> declaredTypeName n)
                |> List.iter (fun (spelled, group) ->
                    match group with
                    | (first, _) :: (second, r) :: _ ->
                        codegenError
                            r
                            $"'%s{bare first}' and '%s{bare second}' are both '%s{spelled.TrimStart '@'}' in the C# this module is compiled to, which cannot declare one name twice. Rename one of them."
                    | _ -> ())

            let typeDefs =
                innerDecls
                |> List.collect (function
                    | TType (defs, _)
                    | TTypeRec (defs, _) -> defs
                    | _ -> [])

            typeDefs
            |> List.filter (fun td ->
                match td.Kind with
                | Alias _ -> false
                | _ -> true)
            |> List.map (fun td -> td.Name, td.Range)
            |> reportClashes

            for td in typeDefs do
                match td.Kind with
                | Union cases ->
                    cases
                    |> List.map (function
                        | SimpleCase (n, r) -> n, r
                        | DataCase (n, _, r) -> n, r)
                    |> reportClashes
                | _ -> ()
        | _ -> ()

    // Where each top-level name is emitted from, and under what member name.
    //
    // Every import is here, and is qualified with its module class. A bare
    // identifier reaches every module class this file has a `using static`
    // for, and that includes each module's private members, which no import
    // lists: bjosql's own `string-take` made every bare call to the prelude's
    // ambiguous (CS0121).
    //
    // Later entries win, as a later import wins in inference: both read the
    // modules in the same order.
    let definitions =
        decls
        |> collectDecls (function
            | TModule (moduleName, innerDecls, _) ->
                let modName = Name.text moduleName

                innerDecls |> List.collect (function
                    | TDef (n, _, _, _) -> [ (n, (modName, n)) ]
                    | TDefMutable (n, _, _, _) -> [ (n, (modName, n)) ]
                    | TDefTuple (names, _, _, _) -> names |> List.map (fun n -> (n, (modName, n)))
                    | TDefPattern (_, _, binders, _) -> binders |> List.map (fun (n, _) -> (n, (modName, n)))
                    | TDefun (n, _, _, _, _, _, _, _, _) -> [ (n, (modName, n)) ]
                    // Its home, under its own name: a modifier may have renamed
                    // it, and a facade passing it on generated no code for it.
                    | TExtern (visible, origin, _, _) -> [ (visible, (origin.OriginModule, origin.OriginalName)) ]
                    | _ -> []
                )
            | _ -> []
        )
        |> Map.ofList

    // Aliases last, and resolved against the definitions: an alias whose
    // origin module is unknown to inference is one of this program's own
    // bindings, or a builtin with no class to name.
    let globalBindings =
        decls
        |> collectDecls (function
            | TAlias (visible, Some resolution, _) ->
                let target =
                    if resolution.OriginModule <> "" then
                        resolution.OriginModule, resolution.OriginalName
                    else
                        match Map.tryFind resolution.OriginalName definitions with
                        | Some found -> found
                        | None -> "", resolution.OriginalName

                [ (visible, target) ]
            | _ -> []
        )
        |> List.fold (fun acc (n, target) -> Map.add n target acc) definitions

    // A trait method is left out because its reference is not a method group at
    // all: dictionary lowering has rewritten it by the time this is read.
    let moduleFunctions =
        decls
        |> collectDecls (function
            | TModule (_, innerDecls, _) ->
                innerDecls |> List.collect (function
                    | TDefun (n, _, _, _, _, _, _, _, _) -> [ n ]
                    | TExtern (visible, _, _, _) -> [ visible ]
                    | _ -> []
                )
            | _ -> []
        )
        |> List.filter (fun n -> not (Set.contains n env.TraitMethodNames))
        |> Set.ofList

    let ctx =
        { Builder = StringBuilder()
          Line = { Pending = None; Mapped = false }
          Literals =
            { Fields = System.Collections.Generic.Dictionary()
              Taken = System.Collections.Generic.HashSet()
              Decls = ResizeArray() }
          IndentLevel = 0
          UnionCases = unionCases
          GlobalBindings = globalBindings
          ModuleFunctions = moduleFunctions
          LocalFunctions =
            decls
            |> collectDecls (function
                | TModule (moduleName, innerDecls, _) ->
                    innerDecls |> List.choose (function
                        | TDefun (n, _, args, kwArgs, restArg, _, _, _, _) ->
                            let positional = args.Length + (if restArg.IsSome then 1 else 0)
                            let keywordFree = if needsKeywordFreeEntry kwArgs then Some positional else None

                            let options =
                                kwArgs
                                |> List.filter (fun (_, kwType, kwDefault) -> (csharpConstantDefault kwType kwDefault).IsNone)
                                |> List.map (fun (kwName, _, _) -> keywordParamName (Name.text kwName))
                                |> Set.ofList

                            Some((Name.text moduleName, n), (positional + kwArgs.Length, keywordFree, options))
                        | _ -> None)
                | _ -> [])
            |> Map.ofList
          LocalMethods = Map.empty
          Methods =
            decls
            |> collectDecls (function
                | TModule (_, innerDecls, _) ->
                    innerDecls |> List.choose (function
                        | TDefun (n, _, _, _, _, _, _, _, _) -> Some n
                        | TExtern (visible, origin, _, _) when origin.IsMethod -> Some visible
                        | _ -> None)
                | _ -> [])
            |> Set.ofList
            |> Set.intersect moduleFunctions
            // A builtin some module binds over is that binding instead.
            |> Set.union (
                builtinBindings
                |> Set.filter (fun n ->
                    not (Map.containsKey n globalBindings || Set.contains n env.TraitMethodNames)))
          Prelude = None
          Loop = None
          Returns = Map.empty
          Joins = Map.empty
          InTry = false
          TypeParams = Set.empty
          SelfCall = None
          InSeq = false
          Registry = registry
          ClrConstraints = clrConstraintClauses env decls
          FunMetas = NameMap.fold (fun acc k v -> NameMap.add k v acc) env.ResolvedFunMetas env.FunMetas
          ReturnsVoid = false
          OwnStatement = false
          VectorLoops = System.Collections.Generic.Dictionary()
          StringBounds = System.Collections.Generic.Dictionary(HashIdentity.Reference)
          Assigned =
            let acc = System.Collections.Generic.HashSet<Name>()

            let collect (e: TypedExpr) =
                e
                |> TypeVisitor.foldExpr
                    (fun () x ->
                        match x.Node with
                        | TLetMutable(n, _, _)
                        | TSet(n, _) -> acc.Add n |> ignore
                        | _ -> ())
                    ()

                e

            decls
            |> List.iter (fun d ->
                TypeVisitor.mapDecl collect d |> ignore

                match d with
                | TModule(_, innerDecls, _) ->
                    for inner in innerDecls do
                        match inner with
                        | TDefMutable(n, _, _, _) -> acc.Add n |> ignore
                        | _ -> ()
                | _ -> ())

            Set.ofSeq acc }

    appendLine ctx "using System;"
    appendLine ctx "using static BjolangRuntime;"
    
    // Emit 'using static' for all modules to allow unqualified access. A module
    // reached both directly and through another module's import would otherwise
    // be named twice, which C# warns about.
    //
    // Each module is named by it's search path, so that "mydit/foo.bjo" and (std foo) don't collide
    // This is also checked transitively: a module that is loaded and have things re-exported is also
    // protected.
    let modulePaths =
        (mainModulePath :: linkedDlls) |> List.map IO.Path.GetFullPath |> List.distinct

    // Import the namespaces for the dependencies so we can access their types, and statically import their module classes so we can directly call their functions.
    let namespaceUsings = modulePaths |> List.map Naming.moduleNamespace |> List.distinct

    let moduleUsings =
        modulePaths
        |> List.map (fun path -> $"%s{Naming.moduleNamespace path}.%s{moduleClassName path}")
        |> List.distinct

    ambiguousModuleClasses.Value <-
        moduleUsings
        |> List.countBy (fun q -> q.Substring(q.LastIndexOf '.' + 1))
        |> List.filter (fun (_, n) -> n > 1)
        |> List.map fst
        |> Set.ofList

    for ns in namespaceUsings do
        appendLine ctx $"using %s{ns};"

    for className in moduleUsings do
        appendLine ctx $"using static %s{className};"
        
    // What an importer reads, and the docs, go in the module's interface file
    // (`Bjolang.Runtime.BjoInterfaceFile`), which the build writes beside the
    // assembly. The assembly only says that it has one.
    if ModuleMetadata.hasInterface metadata Docs.published.Value then
        appendLine ctx $"[assembly: System.Reflection.AssemblyMetadata(\"%s{Bjolang.Runtime.BjoInterfaceFile.MarkerKey}\", \"bjoi\")]"

    
    appendLine ctx ""
    // Only generate code for the main module (the last one).
    // The modules are namespaced according to folder. Classes and types are not renamed
    if not decls.IsEmpty then
        let mainModule = findVectorLoops ctx env (List.last decls) |> hoistStringBounds ctx
        appendLine ctx $"namespace %s{Naming.moduleNamespace mainModulePath} {{"
        withIndent ctx (fun ctx -> generateDecl ctx mainModule)

        // Last, because the table is only complete once everything that could
        // add to it has been generated — and appended rather than inserted, so
        // that not one line of the code above moves and the `#line` directives
        // still map to what they mapped to before.
        //
        // Field initializers and nothing else: see `literalHolderClass`. A
        // `static __Literals()` here would take `beforefieldinit` off the class
        // and put an initialization check on every read of every field, which
        // is the cost this is supposed to remove.
        if ctx.Literals.Decls.Count > 0 then
            hiddenDirective ctx

            withIndent ctx (fun ctx ->
                indent ctx
                appendLine ctx $"internal static class %s{literalHolderClass} {{"

                withIndent ctx (fun ctx ->
                    for decl in ctx.Literals.Decls do
                        indent ctx
                        appendLine ctx decl)

                indent ctx
                appendLine ctx "}")

        appendLine ctx "}"

    ctx.Builder.ToString()
