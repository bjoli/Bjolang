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

/// Turning generated C# into an assembly, in this process.
///
/// The alternative is `csc`, and with `-shared` that is not slow: the
/// VBCSCompiler server keeps Roslyn warm and its reference set parsed, and one
/// small build costs about 80ms through it. What a process cannot do is hand
/// back an assembly without writing a file, and it cannot share anything with
/// the compilation that asked for it. Both matter exactly where a process
/// boundary is the thing being removed — a REPL entry, and a multi-module build
/// that no longer spawns a compiler per module.
///
/// The reference set is where the sharing is. A `MetadataReference` is a parsed
/// view of an assembly's metadata; there are about 167 of them in the .NET
/// reference pack, and building them takes long enough that doing it per module
/// is most of what an in-process build would otherwise save. They are held for
/// the life of the process.
module Bjolang.CSharpEmit

open System
open System.Collections.Concurrent
open System.IO
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.CSharp
open Microsoft.CodeAnalysis.Emit

// ---------------------------------------------------------------------------
// The reference set
// ---------------------------------------------------------------------------

/// The .NET installation this compiler is running on.
let private dotnetRoot =
    let coreLib = typeof<obj>.Assembly.Location
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName coreLib, "..", "..", ".."))

/// The reference assemblies, not the implementation ones.
///
/// Same choice `Program.tryFastCompile` makes, and for the same reason: an
/// assembly compiled against the shared framework records a dependency on
/// `System.Private.CoreLib`, which nothing consuming it through the ordinary
/// reference assemblies can resolve. The two build paths have to agree on which
/// assemblies they mean, or a `.dll` built by one cannot be linked by the
/// other.
let referenceAssemblyDir: string =
    let runtimeDir = Path.GetDirectoryName(typeof<obj>.Assembly.Location)

    let refPack =
        Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref", Path.GetFileName runtimeDir, "ref")

    if Directory.Exists refPack then
        match Directory.GetDirectories refPack |> Array.tryHead with
        | Some tfmDir -> tfmDir
        | None -> runtimeDir
    else
        runtimeDir

/// Is this one of the .NET installation's own assemblies?
///
/// Decides how it is read. Nothing here ever rewrites a file under the
/// installation, so those are memory-mapped and paged in as needed; a Bjolang
/// module's `.dll` may well be rebuilt later in the same process, and a mapping
/// held over a file that is then truncated is not a stale reference but a
/// corrupt one.
let private isInstalled (path: string) =
    path.StartsWith(dotnetRoot, StringComparison.Ordinal)

/// Parsed metadata, by path and the timestamp it was read at.
///
/// The timestamp is in the key rather than checked against it, so that
/// rebuilding a dependency and referencing it again in the same process gets
/// the new one. The old entry stays — an assembly already handed to a
/// `CSharpCompilation` cannot be taken back — which is a bounded leak: one
/// entry per rebuild of a module, in a process that builds each module once.
let private references = ConcurrentDictionary<string * int64, MetadataReference>()

let private referenceTo (path: string) : MetadataReference option =
    if not (File.Exists path) then
        None
    else
        let key = path, File.GetLastWriteTimeUtc(path).Ticks

        Some(
            Cache.getOrAdd references key (
                fun _ ->
                    if isInstalled path then
                        MetadataReference.CreateFromFile path :> MetadataReference
                    else
                        MetadataReference.CreateFromImage(File.ReadAllBytes path) :> MetadataReference
            )
        )

/// Every reference assembly in the .NET pack, parsed once for the process.
let private frameworkReferences =
    lazy
        (Timing.phase "roslyn: framework references" (fun () ->
            Directory.GetFiles(referenceAssemblyDir, "*.dll")
            |> Array.choose referenceTo
            |> List.ofArray))

/// Whether every emit in this process goes through here.
///
/// One flag for the whole process, and decided before the first emit rather
/// than per emit. That is not tidiness. This Roslyn and the SDK's `csc` are two
/// different builds of the same compiler, so they do not produce the same
/// bytes — and a rule like "in-process once this process is warm" makes the
/// choice depend on whether a background thread finished first. Measured: a
/// four-module build came out with two modules from each, differently every
/// run. "The same source gives the same assembly" then fails for a reason
/// nothing in the source explains.
let mutable private preferred = false

/// Whether anyone asked for a pre-warm.
let mutable private prewarmStarted = false

/// Emits this process has completed, the pre-warm included.
let private emitCount = ref 0

/// A stand-in for the C# `Codegen` produces.
///
/// The shape is what matters, not the body. What the first emit in a process
/// pays for is JITting Roslyn *and* reading the metadata of every assembly the
/// binder has to look inside — and metadata is read lazily, per type, so a
/// warm-up that binds nothing warms nothing. Measured: a throwaway
/// `static class W { static int F() => 1; }` left the following real emit at
/// 400ms, which is what it cost with no warm-up at all.
///
/// So this opens the runtime assemblies the way generated code does — the same
/// `using static`, a list, a string, a console call — and the real emit after
/// it reuses the `AssemblyMetadata` behind every one of those references.
let private prewarmSource =
    """using System;
using static BjolangRuntime;
public static class BjolangPrewarm_Module {
    public static readonly SchemeList.SchemeList<string> Names =
        SchemeList.SchemeList.Cons("a", SchemeList.SchemeList.Empty<string>());
    public static string Describe(int n) {
        var text = n.ToString();
        Console.Out.Write(text);
        return string.Concat(text, "!");
    }
}"""

/// Compiles `prewarmSource` off the main thread.
///
/// Roslyn arrives as plain IL — the SDK's `csc` ships ReadyToRun, the NuGet
/// package does not — so the first `Emit` in a process is several hundred
/// milliseconds slower than every one after it. That is time the frontend is
/// going to spend parsing and type checking anyway, so it is spent in parallel
/// with it and joined by the first real emit.
///
/// `runtime-async=on`: every bjoroutine is an `async ValueTask<T>` method that
/// the runtime suspends and resumes (`BjolangRuntime/Cml/Fiber.cs`), not a
/// state machine. The prewarm parses with the same options as an emit.
let private parseOptions =
    CSharpParseOptions(LanguageVersion.Latest)
        .WithFeatures([ System.Collections.Generic.KeyValuePair("runtime-async", "on") ])

let private prewarmed =
    lazy
        (System.Threading.Tasks.Task.Run(fun () ->
            let sw = Diagnostics.Stopwatch.StartNew()

            try
                let text = Text.SourceText.From(prewarmSource, Text.Encoding.UTF8)
                let tree = CSharpSyntaxTree.ParseText(text, parseOptions)

                let refs =
                    frameworkReferences.Value
                    @ (Paths.runtimeAssemblies |> List.choose referenceTo)

                let compilation =
                    CSharpCompilation.Create(
                        "BjolangPrewarm",
                        [ tree ],
                        refs,
                        CSharpCompilationOptions(
                            OutputKind.DynamicallyLinkedLibrary,
                            optimizationLevel = OptimizationLevel.Release,
                            nullableContextOptions = NullableContextOptions.Annotations,
                            deterministic = true
                        )
                    )

                use stream = new MemoryStream()
                use pdb = new MemoryStream()

                compilation.Emit(
                    stream,
                    pdb,
                    options = EmitOptions(debugInformationFormat = DebugInformationFormat.PortablePdb)
                )
                |> ignore
                System.Threading.Interlocked.Increment emitCount |> ignore
            with _ ->
                // A warm-up that fails has cost the build nothing. The real
                // emit reports whatever is actually wrong.
                ()

            Timing.note "roslyn: pre-warm (background)" sw.Elapsed.TotalMilliseconds))

/// Commits this process to emitting here, and starts the pre-warm.
///
/// For a caller that knows it will emit many times and cares more about the
/// marginal cost than the first one. Measured on a single-module program: the
/// first emit costs ~190ms behind a pre-warm and ~400ms without one, while
/// `csc -shared` costs ~82ms however often it is called — but the *second*
/// emit in this process costs ~14ms, which nothing across a process boundary
/// can approach.
///
/// So: a REPL, where every entry after the first is what the whole thing is
/// judged on. A batch build is the other case and stays with `csc`, whose
/// server is a warm Roslyn one process away and needs no warm-up of ours.
let preferInProcess () : unit =
    preferred <- true
    prewarmStarted <- true
    prewarmed.Force() |> ignore

let inProcessPreferred () : bool = preferred || DotNetInterop.DocId.checkBinding

/// Sets the choice `preferInProcess` made back to `value`. A server keeps the
/// choice of each compile to that compile: a batch it ran must not change the
/// backend of the next single build. See `preferred`.
let restorePreference (value: bool) : unit = preferred <- value

/// Emits completed, the pre-warm included. Reported, not dispatched on.
let emitsDone () : int = emitCount.Value

// ---------------------------------------------------------------------------
// Emitting
// ---------------------------------------------------------------------------

type Target =
    | Library
    | Executable

/// How the three callers differ.
///
/// `Optimize` is not a preference. Without it Roslyn marks the assembly
/// debuggable, which tells the JIT to leave it alone, and the same generated
/// C# then runs several times slower — so it is on everywhere except a `-d`
/// build, where stepping matters more.
///
/// `EmitPdb` is what carries the `#line` mapping from generated C# back to the
/// Bjolang it came from into a stack trace. A build writes one beside the
/// output. A REPL entry does not: the entry is gone when the next one is typed,
/// there is no file for a debugger to open, and the symbols would double what a
/// keystroke costs.
type Options =
    { AssemblyName: string
      Target: Target
      Optimize: bool
      EmitPdb: bool
      /// The Bjolang and runtime assemblies this compilation links. The
      /// framework's are added here.
      References: string list }

/// What came out, or what stopped it.
type Result =
    | Emitted of assembly: byte array * pdb: byte array option
    | Failed of diagnostics: string list

/// The directory the generated C# is reported as living in.
///
/// Invented, and the same whichever backend ran. What `Codegen` writes goes to
/// a temp directory named after a fresh GUID, and `-debug:portable` records the
/// path of the source an assembly was built from — so the real path would make
/// every build of unchanged source produce a different `.dll`. A `#line` maps
/// each statement back to the `.bjo` anyway, which is the path a reader
/// actually wants.
let generatedSourceRoot = "/bjolang/"

let private compilationOf (options: Options) (source: string) =
    let kind =
        match options.Target with
        | Library -> OutputKind.DynamicallyLinkedLibrary
        | Executable -> OutputKind.ConsoleApplication

    let level =
        if options.Optimize then
            OptimizationLevel.Release
        else
            OptimizationLevel.Debug

    // The encoding is not decoration. A pdb records the checksum of the source
    // it maps to, and Roslyn refuses to emit one for text whose encoding it was
    // not told — `error CS8055`, which names neither the pdb nor the caller.
    let text = Text.SourceText.From(source, Text.Encoding.UTF8)

    let tree =
        CSharpSyntaxTree.ParseText(
            text,
            parseOptions,
            path = generatedSourceRoot + "Program.cs"
        )

    let refs = frameworkReferences.Value @ (options.References |> List.choose referenceTo)

    CSharpCompilation.Create(
        options.AssemblyName,
        [ tree ],
        refs,
        // Deterministic, so that unchanged source and an unchanged reference
        // set give a byte-identical assembly. That is what a timestamp-based
        // staleness cache is worth anything on top of, and it is the property
        // a process per module used to provide by accident.
        CSharpCompilationOptions(
            kind,
            optimizationLevel = level,
            nullableContextOptions = NullableContextOptions.Annotations,
            deterministic = true
        )
    )

/// The C# a reader would have been shown by `csc`.
///
/// Warnings are dropped. `csc` prints them and the compiler has never passed
/// them on, and a generated file is not somewhere a warning can be acted on.
let private errorsOf (diagnostics: Diagnostic seq) =
    diagnostics
    |> Seq.filter (fun d -> d.Severity = DiagnosticSeverity.Error)
    |> Seq.map string
    |> List.ofSeq

/// A type in the canonical form of the bindings log: its namespace, its
/// enclosing types and its name without the arity, each with its own type
/// arguments in braces; a type parameter by its name. Tuple element names are
/// dropped.
let rec private canonicalType (t: ITypeSymbol) : string =
    match t with
    | :? IArrayTypeSymbol as a ->
        let rank = if a.Rank = 1 then "[]" else "[" + String.replicate (a.Rank - 1) "," + "]"
        canonicalType a.ElementType + rank
    | :? IPointerTypeSymbol as p -> canonicalType p.PointedAtType + "*"
    | :? ITypeParameterSymbol as p -> p.Name
    | :? INamedTypeSymbol as n ->
        let n = if n.IsTupleType && not (isNull n.TupleUnderlyingType) then n.TupleUnderlyingType else n

        let own =
            if n.TypeArguments.IsEmpty then n.Name
            else n.Name + "{" + String.Join(",", n.TypeArguments |> Seq.map canonicalType) + "}"

        match n.ContainingType with
        | null when n.ContainingNamespace.IsGlobalNamespace -> own
        | null -> n.ContainingNamespace.ToDisplayString() + "." + own
        | outer -> canonicalType outer + "." + own
    | _ -> t.ToDisplayString()

/// A bound member in the canonical form of the bindings log:
/// - a predefined operator: `op NAME TYPE`, the type it is declared on;
/// - a delegate's `Invoke`: `invoke TYPE`;
/// - a C# local function: `localfun NAME`;
/// - any other: its documentation-comment ID, then ` on TYPE` for a member of
///   a constructed generic type;
/// - either of the last two followed by ` <T1,...>`, a method's type
///   arguments.
let private canonicalMember (symbol: ISymbol) : string =
    let typeArgs =
        match symbol with
        | :? IMethodSymbol as m when not m.TypeArguments.IsEmpty ->
            " <" + String.Join(",", m.TypeArguments |> Seq.map canonicalType) + ">"
        | _ -> ""

    match symbol with
    | :? IMethodSymbol as m when m.MethodKind = MethodKind.BuiltinOperator -> $"op %s{m.Name} %s{canonicalType m.ContainingType}"
    | :? IMethodSymbol as m when m.MethodKind = MethodKind.DelegateInvoke -> $"invoke %s{canonicalType m.ContainingType}"
    | :? IMethodSymbol as m when m.MethodKind = MethodKind.LocalFunction -> $"localfun %s{m.Name}%s{typeArgs}"
    | _ ->
        let id =
            match symbol.OriginalDefinition.GetDocumentationCommentId() with
            | null -> symbol.ToDisplayString()
            | id -> id

        let on =
            match symbol.ContainingType with
            | null -> ""
            | t when t.IsGenericType -> " on " + canonicalType t
            | _ -> ""

        id + on + typeArgs

/// Where `BJOLANG_BINDINGS_OUT` names a directory, the binding check writes
/// what Roslyn bound at each mark to `ASSEMBLY.txt` in it, for bjoc's binding
/// pass to be compared with: a line per mark in `canonicalMember`'s form,
/// `implicit ...` for a conversion and `none` for a pattern with no member.
let private bindingsOut = Option.ofObj (Environment.GetEnvironmentVariable "BJOLANG_BINDINGS_OUT")

/// The binding check: each call `Codegen` marked `/*@bind ID*/` after its `(`
/// is compared with the member Roslyn bound there.
///
/// - A mark is trailing trivia of the token it follows, and that token's
///   parent finds the marked node:
///   - after the `(` of a call's arguments, the call or object creation;
///   - after the `[` of an indexer's arguments, the element access;
///   - after the `.` of a member access, the member access;
///   - after the `(` of a parenthesized expression, the operator or cast
///     inside it;
///   - after the `(` of `unchecked(...)`, the operator inside it;
///   - after the `:` of a property subpattern, the member it reads;
///   - after the `(` of a positional pattern, its `Deconstruct`;
///   - after the `[` of a list pattern, its length property.
/// - `implicit ID` after the `(` of a parenthesized expression is the
///   conversion of that expression to the type its context gives it: `none`
///   for an identity or implicit reference conversion, else the ID of its
///   user-defined method.
/// - A mark's text is `ID|T1|T2...`. ID is one of:
///   - a documentation-comment ID;
///   - `local Class name count`, a module function compiled in this same
///     compilation, which no ID can be computed for yet;
///   - `localfun name`, a C# local function;
///   - `invoke Type`, the `Invoke` of a delegate type;
///   - `member name Type`, a method of that name declared on the constructed
///     type: a trait method, a predefined operator (on the type its operands
///     are promoted to), or a generic-math operator (on its interface);
///   - `memberof name Type`, the same on the type's generic definition, for
///     a call through a dictionary whose constructed type is its
///     declaration's;
///   - `field name Type` and `property name Type`, a field or property of
///     that name declared on the constructed type;
///   - `none`, for a pattern that binds no member, as a tuple's does.
/// - A mark of a pattern starts `pattern `, and so does its line in the
///   bindings log.
/// - `T1...` are the type arguments of a generic method call, compared after
///   binding each as a C# type at the call. They are the leading ones: a
///   function with trait associated types has more, which C# infers from the
///   dictionary arguments.
/// - Returns one message per mismatch, and per mark that found no call or no
///   bound member.
/// - Only run under `BJOLANG_CHECK_BINDING=1` (`DotNetInterop.DocId`).
let private checkBindingsIn (compilation: CSharpCompilation) (logged: ResizeArray<string>) : string list =
    [ for tree in compilation.SyntaxTrees do
          let model = compilation.GetSemanticModel(tree, false)

          for trivia in tree.GetRoot().DescendantTrivia() do
              let text = trivia.ToString()

              if text.StartsWith("/*@bind ", StringComparison.Ordinal) then
                  let marked = text.Substring(8, text.Length - 10)
                  let isPattern = marked.StartsWith("pattern ", StringComparison.Ordinal)
                  let expected = if isPattern then marked.Substring 8 else marked
                  let line = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1

                  // `ID|T1|T2`: the member's identity, then the type
                  // arguments of a generic method call, as C# types.
                  let parts = expected.Split '|'

                  // `implicit ID`: the conversion of the parenthesized
                  // expression to the type its context gives it.
                  let isConversion = parts[0].StartsWith("implicit ", StringComparison.Ordinal)
                  let identity = if isConversion then parts[0].Substring 9 else parts[0]

                  let call: SyntaxNode option =
                      match trivia.Token.Parent with
                      | :? Syntax.ParenthesizedExpressionSyntax as parens when isConversion -> Some parens
                      | _ when isConversion -> None
                      | :? Syntax.ArgumentListSyntax as list -> Some list.Parent
                      | :? Syntax.BracketedArgumentListSyntax as list -> Some list.Parent
                      | :? Syntax.MemberAccessExpressionSyntax as access -> Some access
                      | :? Syntax.ParenthesizedExpressionSyntax as parens -> Some parens.Expression
                      | :? Syntax.CheckedExpressionSyntax as checkedExpr -> Some checkedExpr.Expression
                      | :? Syntax.BaseExpressionColonSyntax as colon -> Some colon.Expression
                      | :? Syntax.PositionalPatternClauseSyntax as clause -> Some clause.Parent
                      | :? Syntax.ListPatternSyntax as list -> Some list
                      | _ -> None

                  match call with
                  | None -> yield $"binding check, generated line %d{line}: found no call or member access at the mark for %s{expected}"
                  | Some call ->
                      let info = model.GetSymbolInfo call

                      // What a pattern binds is in its operation: the
                      // `Deconstruct` of a positional pattern, and the
                      // length property of a list pattern.
                      let bound =
                          match call, model.GetOperation call with
                          | :? Syntax.RecursivePatternSyntax, (:? Operations.IRecursivePatternOperation as p) -> p.DeconstructSymbol
                          | :? Syntax.ListPatternSyntax, (:? Operations.IListPatternOperation as p) -> p.LengthSymbol
                          | _ -> info.Symbol

                      let typeAt (text: string) =
                          model.GetSpeculativeTypeInfo(
                              call.SpanStart,
                              SyntaxFactory.ParseTypeName text,
                              SpeculativeBindingOption.BindAsTypeOrNamespace
                          ).Type

                      // Identity, which ignores tuple element names: IL does
                      // not carry them.
                      let sameType (actual: ITypeSymbol) (expectedType: ITypeSymbol) =
                          not (isNull expectedType)
                          && compilation.ClassifyConversion(actual, expectedType).IsIdentity

                      let describe (m: IMethodSymbol) =
                          $"%A{m.MethodKind} %s{m.ToDisplayString()}"

                      // `None` when the bound member is the expected one, else
                      // how to name the one Roslyn bound.
                      let mismatch (symbol: ISymbol) =
                          match identity.Split ' ', symbol with
                          | words, _ when words[0] = "field" || words[0] = "property" ->
                              let name = words[1]
                              let typeText = identity.Substring(words[0].Length + name.Length + 2)

                              let kindMatches =
                                  match symbol with
                                  | :? IFieldSymbol -> identity.StartsWith "field "
                                  | :? IPropertySymbol -> identity.StartsWith "property "
                                  | _ -> false

                              // `@long` is the identifier `long`.
                              if kindMatches && symbol.Name = name.TrimStart '@' && sameType symbol.ContainingType (typeAt typeText) then
                                  None
                              else
                                  Some $"%A{symbol.Kind} %s{symbol.ToDisplayString()}"
                          | _, (:? IMethodSymbol as m) when identity.StartsWith("invoke ", StringComparison.Ordinal) ->
                              if m.MethodKind = MethodKind.DelegateInvoke && sameType m.ContainingType (typeAt (identity.Substring 7)) then
                                  None
                              else
                                  Some(describe m)
                          | _, (:? IMethodSymbol as m) when identity.StartsWith("member ", StringComparison.Ordinal) ->
                              let rest = identity.Substring 7
                              let space = rest.IndexOf ' '
                              let name, typeText = rest.Substring(0, space), rest.Substring(space + 1)

                              if m.Name = name && sameType m.ContainingType (typeAt typeText) then None else Some(describe m)
                          | _, (:? IMethodSymbol as m) when identity.StartsWith("memberof ", StringComparison.Ordinal) ->
                              let rest = identity.Substring 9
                              let space = rest.IndexOf ' '
                              let name, typeText = rest.Substring(0, space), rest.Substring(space + 1)

                              let definition =
                                  match typeAt typeText with
                                  | null -> null
                                  | t -> t.OriginalDefinition

                              if m.Name = name && SymbolEqualityComparer.Default.Equals(m.ContainingType.OriginalDefinition, definition) then
                                  None
                              else
                                  Some(describe m)
                          | [| "localfun"; name |], (:? IMethodSymbol as m) ->
                              if m.MethodKind = MethodKind.LocalFunction && m.Name = name then None else Some(describe m)
                          | [| "local"; className; name; count |], (:? IMethodSymbol as m) ->
                              if SymbolEqualityComparer.Default.Equals(m.ContainingType.OriginalDefinition, typeAt className)
                                 && m.Name = name
                                 && string m.Parameters.Length = count then
                                  None
                              else
                                  Some $"%s{m.ContainingType.ToDisplayString()}.%s{m.Name} with %d{m.Parameters.Length} parameters"
                          | _ ->
                              match Option.ofObj (symbol.OriginalDefinition.GetDocumentationCommentId()) with
                              | Some id when id = identity -> None
                              | Some id -> Some id
                              | None -> Some(symbol.ToDisplayString())

                      let conversion = model.GetConversion call

                      if bindingsOut.IsSome then
                          let line =
                              match bound with
                              | _ when isConversion ->
                                  match conversion.MethodSymbol with
                                  | null when conversion.IsIdentity || (conversion.IsImplicit && conversion.IsReference) -> "implicit none"
                                  | null -> $"implicit %A{conversion}"
                                  | m -> "implicit " + canonicalMember m
                              | null when identity = "none" -> "none"
                              | null -> "unbound"
                              | symbol -> canonicalMember symbol

                          logged.Add((if isPattern then "pattern " else "") + line)

                      match bound with
                      | null when not isConversion && identity = "none" -> ()
                      | symbol when not isConversion && identity = "none" -> yield $"binding check, generated line %d{line}: the checker resolved no member, Roslyn bound %s{symbol.ToDisplayString()}"
                      | _ when isConversion && identity = "none" ->
                          if not (conversion.IsIdentity || (conversion.IsImplicit && conversion.IsReference)) then
                              yield $"binding check, generated line %d{line}: the checker resolved no conversion, Roslyn bound %A{conversion}"
                      | _ when isConversion ->
                          match conversion.MethodSymbol with
                          | null -> yield $"binding check, generated line %d{line}: the checker resolved %s{identity}, Roslyn bound %A{conversion}"
                          | m ->
                              match mismatch m with
                              | Some bound -> yield $"binding check, generated line %d{line}: the checker resolved %s{identity}, Roslyn bound %s{bound}"
                              | None -> ()
                      | null -> yield $"binding check, generated line %d{line}: Roslyn bound nothing for %s{identity} (%A{info.CandidateReason})"
                      | symbol ->
                          match mismatch symbol, symbol with
                          | Some bound, _ -> yield $"binding check, generated line %d{line}: the checker resolved %s{identity}, Roslyn bound %s{bound}"
                          | None, (:? IMethodSymbol as m) when parts.Length > 1 ->
                              let typeArgs = parts[1..]

                              // Fewer is a function with trait associated
                              // types, which C# infers from the dictionaries.
                              if m.TypeArguments.Length < typeArgs.Length then
                                  yield $"binding check, generated line %d{line}: the checker gave %d{typeArgs.Length} type arguments for %s{identity}, Roslyn bound %d{m.TypeArguments.Length}"
                              else
                                  for i in 0 .. typeArgs.Length - 1 do
                                      let actual = m.TypeArguments[i]

                                      if not (sameType actual (typeAt typeArgs[i])) then
                                          yield $"binding check, generated line %d{line}: type argument %d{i + 1} of %s{identity}: the checker resolved %s{typeArgs[i]}, Roslyn bound %s{actual.ToDisplayString()}"
                          | None, _ -> () ]

/// `checkBindingsIn`, and the bindings log where one is asked for.
let private checkBindings (compilation: CSharpCompilation) : string list =
    let logged = ResizeArray<string>()

    let errors = checkBindingsIn compilation logged

    match bindingsOut with
    | Some dir ->
        // A file per assembly: the test runner compiles in several processes
        // at once, and their appends to one file interleave.
        Directory.CreateDirectory dir |> ignore
        File.WriteAllLines(Path.Combine(dir, compilation.AssemblyName + ".txt"), logged)
    | None -> ()

    errors

let emit (options: Options) (source: string) : Result =
    // Waited for, not raced. Both would otherwise JIT the same methods at once
    // and contend over it, which is slower than either alone: a first emit
    // running alongside its own pre-warm took 400ms, and the same emit behind a
    // finished one takes 190.
    if prewarmStarted then
        Timing.phase "roslyn: wait for pre-warm" (fun () -> prewarmed.Value.Wait())

    Timing.phase "roslyn: emit" (fun () ->
        let compilation = compilationOf options source

        let bindingErrors =
            if DotNetInterop.DocId.checkBinding then
                Timing.phase "binding check" (fun () -> checkBindings compilation)
            else
                []

        use assemblyStream = new MemoryStream()
        use pdbStream = new MemoryStream()

        let emitOptions =
            if options.EmitPdb then
                EmitOptions(debugInformationFormat = DebugInformationFormat.PortablePdb)
            else
                EmitOptions()

        let result =
            if options.EmitPdb then
                compilation.Emit(assemblyStream, pdbStream, options = emitOptions)
            else
                compilation.Emit(assemblyStream, options = emitOptions)

        System.Threading.Interlocked.Increment emitCount |> ignore

        if not bindingErrors.IsEmpty then
            Failed bindingErrors
        elif result.Success then
            Emitted(
                assemblyStream.ToArray(),
                if options.EmitPdb then Some(pdbStream.ToArray()) else None
            )
        else
            Failed(errorsOf result.Diagnostics))

/// Emits to `outputPath`, writing the symbols beside it. Answers the
/// diagnostics that stopped it.
let emitToFile (options: Options) (source: string) (outputPath: string) : string list =
    match emit options source with
    | Failed diagnostics -> diagnostics
    | Emitted(assembly, pdb) ->
        AtomicFile.writeBytes outputPath assembly

        match pdb with
        | Some bytes -> AtomicFile.writeBytes (Path.ChangeExtension(outputPath, ".pdb")) bytes
        | None -> ()

        []
