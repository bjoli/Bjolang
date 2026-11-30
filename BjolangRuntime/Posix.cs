// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.
//
// As a special exception to the Mozilla Public License, version 2.0, if you
// compile your application source code and portions of this software are
// embedded into the generated object code or executable form as a normal
// consequence of the compilation process (such as inline functions,
// templates, generics, or macros), you may redistribute such embedded portions
// in such object code or executable form without complying with the source code
// availability requirements or notice obligations of Section 3 of the MPL 2.0.

using System;
using System.Runtime.InteropServices;

namespace Bjolang.Runtime;

/// File owners and the user and group databases, for `(std posix)`.
///
/// - Owners: `statx` of libc, on Linux and Android. Its layout is the same on
///   every architecture, which `struct stat`'s is not. Elsewhere there is no
///   owner: -1.
/// - Names: `getpwuid_r` and `getgrgid_r`, on any Unix. The name is the first
///   field of `struct passwd` and of `struct group` on all of them.
[NonUserCode]
public static unsafe class Posix {
    private const int AtFdCwd = -100;
    private const uint StatxUid = 0x8;
    private const uint StatxGid = 0x10;
    // The offsets in `struct statx`: stx_mask (4), stx_blksize (4),
    // stx_attributes (8), stx_nlink (4), stx_uid, stx_gid.
    private const int UidOffset = 20;
    private const int GidOffset = 24;
    private const int StatxSize = 256;
    private const int Erange = 34;

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, byte* path, int flags, uint mask, byte* buf);

    [DllImport("libc")]
    private static extern int getpwuid_r(uint uid, byte* pwd, byte* buf, nuint buflen, IntPtr* result);

    [DllImport("libc")]
    private static extern int getgrgid_r(uint gid, byte* grp, byte* buf, nuint buflen, IntPtr* result);

    private static readonly bool HasStatx = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid();

    private static readonly bool IsUnix =
        HasStatx || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD();

    /// The user id that owns `path`, following links. -1 when nothing is
    /// there, when it cannot be read, or off Linux and Android.
    public static long Owner(byte[] path) => Ids(path, StatxUid, UidOffset);

    /// The group id of `path`, following links. -1 as for `Owner`.
    public static long Group(byte[] path) => Ids(path, StatxGid, GidOffset);

    /// The name of user `uid`, or "" when there is none.
    public static string UserName(long uid) => Lookup(uid, false);

    /// The name of group `gid`, or "" when there is none.
    public static string GroupName(long gid) => Lookup(gid, true);

    private static long Ids(byte[] path, uint mask, int offset) {
        if (!HasStatx) return -1;
        var terminated = new byte[path.Length + 1];
        Array.Copy(path, terminated, path.Length);
        byte* buf = stackalloc byte[StatxSize];
        int rc;
        fixed (byte* p = terminated) rc = statx(AtFdCwd, p, 0, mask, buf);
        if (rc != 0) return -1;
        return *(uint*)(buf + offset);
    }

    // The buffer for the strings grows on ERANGE, up to 1 MiB.
    private static string Lookup(long id, bool group) {
        if (!IsUnix || id < 0 || id > uint.MaxValue) return "";
        // Larger than `struct passwd` and `struct group` on every Unix.
        byte* entry = stackalloc byte[256];
        for (int size = 1024; size <= 1 << 20; size *= 2) {
            var buf = new byte[size];
            IntPtr result;
            fixed (byte* b = buf) {
                int rc = group
                    ? getgrgid_r((uint)id, entry, b, (nuint)size, &result)
                    : getpwuid_r((uint)id, entry, b, (nuint)size, &result);
                if (rc == 0) {
                    if (result == IntPtr.Zero) return "";
                    return Marshal.PtrToStringUTF8(*(IntPtr*)entry) ?? "";
                }
                if (rc != Erange) return "";
            }
        }
        return "";
    }
}
