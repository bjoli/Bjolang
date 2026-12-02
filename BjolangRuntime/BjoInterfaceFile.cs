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

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Bjolang.Runtime;

/// <summary>
/// A compiled module's interface file: the <c>.bjoi</c> beside its
/// <c>.dll</c> or <c>.exe</c>, holding what an importer reads and the
/// module's docs.
/// </summary>
///
/// <remarks>
/// <para>Format, UTF-8 text:</para>
/// <list type="bullet">
///   <item>A header line: <c>bjoi 1 MVID LENGTH</c>. <c>MVID</c> is the
///   assembly's module version id. <c>LENGTH</c> is the length of the
///   metadata section, in bytes.</item>
///   <item>The metadata section: <c>ModuleMetadata.serialize</c>'s text, or
///   nothing for a module that publishes none.</item>
///   <item>The docs section: the rest of the file.</item>
/// </list>
///
/// <para>The MVID pairs the file with one build of the assembly. Builds are
/// deterministic, so it changes when the assembly does, and crossgen2 keeps
/// it. A file whose MVID is not the assembly's belongs to another build and is
/// not read.</para>
///
/// <para>The compiler reads the metadata section and stops there, so an
/// importing compilation never parses the docs. The assembly carries the
/// attribute <c>[AssemblyMetadata("BjolangInterface", "bjoi")]</c>, so that
/// a reader can tell a module whose file is missing from a .NET library that
/// has none.</para>
/// </remarks>
[NonUserCode]
public static class BjoInterfaceFile {
    /// <summary>The key of the attribute that says an assembly has an interface file.</summary>
    public const string MarkerKey = "BjolangInterface";

    private const string Magic = "bjoi";
    private const int FormatVersion = 1;

    /// <summary>What <see cref="Read"/> found.</summary>
    public enum Status { Ok, Missing, OtherBuild, Malformed }

    /// <summary>The interface file of <paramref name="assemblyPath"/>.</summary>
    public static string PathFor(string assemblyPath) => Path.ChangeExtension(assemblyPath, ".bjoi");

    /// <summary>
    /// The module version id of the assembly at <paramref name="assemblyPath"/>,
    /// read without loading it. Raises <c>BadImageFormatException</c> for a
    /// file that is not a .NET assembly, and the usual IO exceptions.
    /// </summary>
    public static Guid MvidOf(string assemblyPath) {
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) throw new BadImageFormatException($"{assemblyPath} is not a .NET assembly.");
        var md = pe.GetMetadataReader();
        return md.GetGuid(md.GetModuleDefinition().Mvid);
    }

    /// <summary>
    /// Writes the interface file of the assembly at <paramref name="assemblyPath"/>,
    /// which must be in its final form: its MVID is read from the file.
    /// Replaces any earlier file at once, through a temporary file.
    /// </summary>
    public static void Write(string assemblyPath, string metadata, string docs) {
        var mvid = MvidOf(assemblyPath);
        var path = PathFor(assemblyPath);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var utf8 = new System.Text.UTF8Encoding(false);
        var metadataBytes = utf8.GetBytes(metadata);

        try {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write)) {
                stream.Write(utf8.GetBytes($"{Magic} {FormatVersion} {mvid:D} {metadataBytes.Length}\n"));
                stream.Write(metadataBytes);
                stream.Write(utf8.GetBytes(docs));
            }
            File.Move(temp, path, true);
        } finally {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Removes the interface file of <paramref name="assemblyPath"/>, if there is one.</summary>
    public static void Delete(string assemblyPath) {
        var path = PathFor(assemblyPath);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>
    /// Reads the interface file of the assembly at <paramref name="assemblyPath"/>.
    /// </summary>
    /// <param name="assemblyPath">The module's assembly.</param>
    /// <param name="mvid">The assembly's MVID, or <c>Guid.Empty</c> to read it from the assembly.</param>
    /// <param name="withDocs">Whether to return the docs section; when false, <paramref name="docs"/> is empty.</param>
    /// <param name="metadata">The metadata section, or empty.</param>
    /// <param name="docs">The docs section, or empty.</param>
    /// <returns>
    /// <c>Ok</c>, or why nothing was read: no file, a file of another build
    /// of the assembly, or a file that is not an interface file. Raises the
    /// usual IO exceptions.
    /// </returns>
    public static Status Read(string assemblyPath, Guid mvid, bool withDocs, out string metadata, out string docs) {
        metadata = "";
        docs = "";
        byte[] bytes;
        try {
            bytes = File.ReadAllBytes(PathFor(assemblyPath));
        } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
            return Status.Missing;
        }

        // Only the sections asked for are decoded: the docs can be a quarter
        // of the file.
        var end = Array.IndexOf(bytes, (byte)'\n');
        if (end < 0) return Status.Malformed;

        var header = System.Text.Encoding.ASCII.GetString(bytes, 0, end).Split(' ');
        if (header.Length != 4 || header[0] != Magic || header[1] != FormatVersion.ToString()
            || !Guid.TryParse(header[2], out var recorded)
            || !int.TryParse(header[3], out var length)
            || length < 0 || length > bytes.Length - (end + 1))
            return Status.Malformed;

        if (mvid == Guid.Empty) mvid = MvidOf(assemblyPath);
        if (recorded != mvid) return Status.OtherBuild;

        var start = end + 1;
        metadata = System.Text.Encoding.UTF8.GetString(bytes, start, length);
        if (withDocs) docs = System.Text.Encoding.UTF8.GetString(bytes, start + length, bytes.Length - start - length);
        return Status.Ok;
    }

    /// <summary>
    /// The docs in the interface file of <paramref name="assemblyPath"/>, or
    /// <c>""</c> when it has no file or the file is of another build. Raises
    /// <c>BadImageFormatException</c> for a file that is not a .NET assembly,
    /// and the usual IO exceptions.
    /// </summary>
    public static string ReadDocs(string assemblyPath) {
        return Read(assemblyPath, Guid.Empty, true, out _, out var docs) == Status.Ok ? docs : "";
    }
}
