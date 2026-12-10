/* This Source Code Form is subject to the terms of the Mozilla Public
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
 */

using System.Text;

namespace Bjolang.Runtime;

/// <summary>
/// Where an identifier came from, which is what decides whether hygiene renames
/// it.
/// </summary>
/// <remarks>
/// This has to be a field rather than something recovered from object identity.
/// <see cref="global::BjolangRuntime.Symbol"/> interns, so the <c>x</c> a macro
/// received in its input and the <c>x</c> it built in a template are the same
/// reference — the classic implicit-renaming trick of comparing against the
/// input form cannot work here.
///
/// <see cref="Template"/> is the default, deliberately: everything a transformer
/// constructs is renamed unless it says otherwise, and the only way to say
/// otherwise is <c>inject</c>.
/// </remarks>
public enum SyntaxOrigin
{
    /// Built by the transformer. Renamed apart from the call site.
    Template = 0,
    /// Taken from the input form, or produced by `inject`. Left alone.
    CallSite = 1,
    /// Written by the reader — the `str` and `->str` of a `#"..."`. Never
    /// renamed, and lowered back to a reference nothing in scope can capture.
    Resolved = 2,
}

/// <summary>
/// A source range, flattened out of the compiler's <c>Lexer.Range</c> so that
/// runtime and compiler can pass one across the reflection boundary.
/// </summary>
/// <remarks>
/// <c>File</c> is carried because <c>include</c> splices files together, so a
/// line number alone is ambiguous.
/// <para>
/// Lines count from 1. Columns count code points from 0, and an end is
/// exclusive.
/// </para>
/// <para>
/// It is a class, not a struct. Every node of every tree the compiler builds
/// holds a range, so as a 40-byte struct with two references it was copied
/// field by field each time a node was built or taken apart. A reference is
/// copied as one pointer. A range that nothing has set is <see cref="Unset"/>,
/// never null.
/// </para>
/// </remarks>
/// <param name="Module">The key of the module whose code this is. It survives a
/// transformer so that a piece of the call site keeps its module when it lands
/// inside an expansion, which is what decides whether it may use an
/// <c>#:opaque</c> type's representation.</param>
/// <param name="StartOffset">The byte offset of the start in the UTF-8 text,
/// or -1 when the reader did not record it. <c>(std read)</c> records it; the
/// compiler's reader does not.</param>
/// <param name="EndOffset">The byte offset just past the end, or -1.</param>
[NonUserCode]
public sealed record SrcRange(
    string? File,
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn,
    string? Module = null,
    int StartOffset = -1,
    int EndOffset = -1)
{
    /// The range nothing has filled in yet. Every unset range is this one.
    public static readonly SrcRange Unset = new(null, 0, 0, 0, 0);

    /// Whether the range has byte offsets.
    public bool HasOffsets => StartOffset >= 0;

    /// A range nothing has filled in yet. The expander replaces these with the
    /// macro call's own range, which is what makes a constructed node report
    /// where it was written rather than nowhere.
    public bool IsUnset => File is null;
}

/// <summary>
/// A piece of syntax: what a macro transformer receives and returns.
/// </summary>
/// <remarks>
/// Shaped exactly like a union the compiler would generate — an abstract record
/// with nested sealed positional records — so that pattern matching and
/// construction need no special cases in <c>Codegen</c>.
///
/// <see cref="Range"/> and <see cref="Origin"/> are deliberately *not* primary
/// constructor parameters. C# synthesizes <c>Deconstruct</c> only for those, so
/// keeping these two out of it is what lets a Bjolang pattern be written
/// <c>(SList items)</c> without mentioning either.
/// </remarks>
[NonUserCode]
public abstract record Syntax
{
    private Syntax() { }

    /// Where this came from. Unset on anything a transformer built; the expander
    /// fills those in with the macro call's range.
    public SrcRange Range { get; init; } = SrcRange.Unset;

    /// Whether hygiene renames identifiers under this node.
    public SyntaxOrigin Origin { get; init; }

    /// The expansion that introduced this identifier, or 0 for one written in
    /// the source.
    /// <list type="bullet">
    /// <item>An expander that marks instead of renaming sets it on each
    /// identifier a transformer built, to the number of that expansion.</item>
    /// <item>The identity of an identifier is its symbol and its mark.</item>
    /// <item><c>with</c>, <see cref="WithRange"/> and <see cref="WithOrigin"/>
    /// keep it. The F# compiler leaves it at 0.</item>
    /// </list>
    public int Mark { get; init; }

    /// An identifier. Subject to renaming when <see cref="Origin"/> is
    /// <see cref="SyntaxOrigin.Template"/>.
    [NonUserCode]
    public sealed record SSym(global::BjolangRuntime.Symbol Item1) : Syntax;

    /// A quoted symbol written as data — `'foo` inside a template. Never
    /// renamed: it is a value, not a reference to a binding.
    [NonUserCode]
    public sealed record SDatum(global::BjolangRuntime.Symbol Item1) : Syntax;

    /// A numeric literal, as written. Text rather than a number for the same
    /// reason `Parser.EInt` is: the same node carries `1` and `1.5`, and which
    /// one it is has not been decided yet.
    [NonUserCode]
    public sealed record SInt(global::BjoString.Utf8String Item1) : Syntax;

    [NonUserCode]
    public sealed record SStr(global::BjoString.Utf8String Item1) : Syntax;

    [NonUserCode]
    public sealed record SChar(BjoChar Item1) : Syntax;

    [NonUserCode]
    public sealed record SKey(global::BjolangRuntime.Keyword Item1) : Syntax;

    /// A parenthesized form. A real `(List Syntax)`, so `map`, `fold` and the
    /// existing trailing-rest pattern work on macro input with nothing added.
    [NonUserCode]
    public sealed record SList(global::SchemeList.SchemeList<Syntax> Item1) : Syntax;

    /// A punctuation token that survives reading: `,`, `,@`, `:`, `.` or `...`.
    ///
    /// These are not identifiers and not data, but they do reach a macro. A
    /// comma is an optional argument separator, `(: name type)` is a signature,
    /// and `...` is a rest pattern — so an input form can contain any of them,
    /// and dropping one would silently change what the macro was handed.
    /// Carrying the spelling is what makes the round trip total.
    [NonUserCode]
    public sealed record SPunct(global::BjoString.Utf8String Item1) : Syntax;

    /// This node with a different range. The expander's fill-in step; F# has no
    /// `with` expression for a C# record.
    public Syntax WithRange(SrcRange range) => this with { Range = range };

    /// This node with a different origin. How `inject` marks an identifier as
    /// belonging to the call site.
    public Syntax WithOrigin(SyntaxOrigin origin) => this with { Origin = origin };

    // Each of these makes a node with its range and origin in one allocation.
    // `WithRange` and `WithOrigin` each copy the node, so a reader that sets
    // both with them makes three.

    public static Syntax SymAt(global::BjolangRuntime.Symbol s, SrcRange range, SyntaxOrigin origin) =>
        new SSym(s) { Range = range, Origin = origin };

    /// An identifier with its range, origin and mark, in one allocation.
    public static Syntax MarkedSymAt(global::BjolangRuntime.Symbol s, SrcRange range, SyntaxOrigin origin, int mark) =>
        new SSym(s) { Range = range, Origin = origin, Mark = mark };

    public static Syntax DatumAt(global::BjolangRuntime.Symbol s, SrcRange range, SyntaxOrigin origin) =>
        new SDatum(s) { Range = range, Origin = origin };

    public static Syntax IntAt(global::BjoString.Utf8String text, SrcRange range, SyntaxOrigin origin) =>
        new SInt(text) { Range = range, Origin = origin };

    public static Syntax StrAt(global::BjoString.Utf8String text, SrcRange range, SyntaxOrigin origin) =>
        new SStr(text) { Range = range, Origin = origin };

    public static Syntax CharAt(BjoChar c, SrcRange range, SyntaxOrigin origin) =>
        new SChar(c) { Range = range, Origin = origin };

    public static Syntax KeyAt(global::BjolangRuntime.Keyword k, SrcRange range, SyntaxOrigin origin) =>
        new SKey(k) { Range = range, Origin = origin };

    public static Syntax ListAt(global::SchemeList.SchemeList<Syntax> items, SrcRange range, SyntaxOrigin origin) =>
        new SList(items) { Range = range, Origin = origin };

    public static Syntax PunctAt(global::BjoString.Utf8String text, SrcRange range, SyntaxOrigin origin) =>
        new SPunct(text) { Range = range, Origin = origin };

    /// The name of an identifier or a quoted symbol, or null for anything else.
    /// Used by `compare`, which is defined on identifiers only.
    public string? IdentifierName => this switch
    {
        SSym s => s.Item1.Name,
        SDatum d => d.Item1.Name,
        _ => null,
    };

    /// Renders back to something that reads as source.
    ///
    /// `sealed` so the nested cases do not each synthesize a record `ToString`
    /// of their own, which would print field names rather than syntax.
    public sealed override string ToString()
    {
        var sb = new StringBuilder();
        Render(sb, this);
        return sb.ToString();
    }

    private static void Render(StringBuilder sb, Syntax node)
    {
        switch (node)
        {
            case SSym s:
                sb.Append(s.Item1.Name);
                break;
            case SDatum d:
                sb.Append('\'').Append(d.Item1.Name);
                break;
            case SInt n:
                sb.Append(n.Item1.ToString());
                break;
            case SStr s:
                sb.Append('"').Append(s.Item1.ToString().Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
                break;
            case SChar c:
                sb.Append("#\\").Append(c.Item1.ToString());
                break;
            case SKey k:
                sb.Append("#:").Append(k.Item1.Name);
                break;
            case SPunct p:
                sb.Append(p.Item1.ToString());
                break;
            case SList l:
                sb.Append('(');
                var first = true;
                for (var cursor = l.Item1; cursor is global::SchemeList.Cons<Syntax> cons; cursor = cons.Cdr)
                {
                    if (!first) sb.Append(' ');
                    first = false;
                    Render(sb, cons.Car);
                }
                sb.Append(')');
                break;
        }
    }
}
