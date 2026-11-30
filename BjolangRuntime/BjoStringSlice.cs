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

using System.Runtime.CompilerServices;
using BjoString;
using static BjolangRuntime;

namespace Bjolang.Runtime;

/// Runtime helpers bridging <see cref="Utf8Slice"/> to Bjolang's <see cref="BjoChar"/> and <see cref="Option{T}"/>.
[NonUserCode]
public static class BjoStringSlice {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BjoChar Ref(Utf8Slice sl, StringCursor c) =>
        BjoChar.FromRune(sl.Ref(c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (BjoChar, StringCursor) RefNext(Utf8Slice sl, StringCursor c) {
        var step = sl.RefNext(c);
        (BjoChar, StringCursor) result = default;
        result.Item1 = BjoChar.FromRune(step.Item1);
        result.Item2 = step.Item2;
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<StringCursor> Search(Utf8Slice sl, Utf8String needle) =>
        sl.IndexOf(needle) is { } c ? Some(c) : None<StringCursor>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<StringCursor> SearchSlice(Utf8Slice sl, Utf8Slice needle) =>
        sl.IndexOf(needle) is { } c ? Some(c) : None<StringCursor>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<StringCursor> SearchBackward(Utf8Slice sl, Utf8String needle) =>
        sl.LastIndexOf(needle) is { } c ? Some(c) : None<StringCursor>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<StringCursor> SearchBackwardSlice(Utf8Slice sl, Utf8Slice needle) =>
        sl.LastIndexOf(needle) is { } c ? Some(c) : None<StringCursor>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<StringCursor> SearchAny(Utf8Slice sl, Utf8String chars, StringCursor from) =>
        sl.IndexOfAny(chars, from) is { } c ? Some(c) : None<StringCursor>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<StringCursor> SearchAnySlice(Utf8Slice sl, Utf8Slice chars, StringCursor from) =>
        sl.IndexOfAny(chars, from) is { } c ? Some(c) : None<StringCursor>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<(Utf8Slice, Utf8Slice)> SplitOnce(Utf8Slice sl, Utf8String sep) =>
        sl.TrySplitOnce(sep, out var before, out var after)
            ? Some((before, after))
            : None<(Utf8Slice, Utf8Slice)>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<(Utf8Slice, Utf8Slice)> SplitOnceSlice(Utf8Slice sl, Utf8Slice sep) =>
        sl.TrySplitOnce(sep, out var before, out var after)
            ? Some((before, after))
            : None<(Utf8Slice, Utf8Slice)>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Equals(Utf8Slice a, Utf8Slice b) => a.Equals(b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsString(Utf8Slice sl, Utf8String s) => sl.Equals(s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Hash(Utf8Slice sl) => sl.GetHashCode();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Compare(Utf8Slice a, Utf8Slice b) {
        int c = a.CompareTo(b);
        return c < 0 ? -1 : c > 0 ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareString(Utf8Slice sl, Utf8String s) {
        int c = sl.CompareTo(s);
        return c < 0 ? -1 : c > 0 ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AppendToBuilder(Utf8StringBuilder sb, Utf8Slice sl) => sb.Append(sl);
}
