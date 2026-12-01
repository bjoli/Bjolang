// Loads a compiled Bjolang module while a program runs, and returns one of its
// exported defs. The runtime part of (std plugin); see plugin-plan.org.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;

namespace Bjolang.Runtime;

/// <summary>
/// Why <see cref="Plugins.Load{T}"/> failed. <see cref="Kind"/> is one of the
/// constants of <see cref="Plugins"/>.
/// </summary>
[NonUserCode]
public sealed class PluginException : Exception {
    public int Kind { get; }
    public string Path { get; }
    public string Name { get; }
    /// The .NET type the caller wanted, for <see cref="Plugins.WrongType"/>.
    public string Wanted { get; }
    /// The .NET type the def has, for <see cref="Plugins.WrongType"/>.
    public string Found { get; }
    /// The detail: the loader's message, or the exception of a failed initialization.
    public Exception Cause { get; }

    internal PluginException(int kind, string path, string name, string message,
                             string wanted = "", string found = "", Exception? cause = null)
        : base(message, cause) {
        Kind = kind;
        Path = path;
        Name = name;
        Wanted = wanted;
        Found = found;
        Cause = cause ?? this;
    }
}

/// <summary>
/// Loads compiled Bjolang modules at run time.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Each load has an <see cref="AssemblyLoadContext"/> of its own. An
/// assembly the program can load (its modules, the standard library, the
/// runtime) comes from the program, so the plugin shares its types. Any other
/// comes from the plugin's directory, or from where the build records
/// (<c>.bjobuild</c>) in that directory say the plugin's modules were linked
/// from: a standard library module the program does not import, or a module of
/// a package only the plugin depends on.</item>
/// <item>Loading the same path again loads it anew, from the file as it is
/// now. Nothing is unloaded.</item>
/// <item>Each plugin assembly is read into memory and loaded from there, with
/// its .pdb when there is one. The runtime keeps an image loaded from a path
/// for that path, so a second load from the path of a rebuilt file would
/// return the old code.</item>
/// <item>A def is a public static field of the module's class,
/// <c>&lt;module&gt;_Module</c>. Reading it runs the module's
/// initialization.</item>
/// <item>A Native AOT program cannot load assemblies: every load raises
/// <see cref="BadFile"/>.</item>
/// </list>
/// </remarks>
[NonUserCode]
public static class Plugins {
    public const int NotFound = 0;
    public const int BadFile = 1;
    public const int NoExport = 2;
    public const int WrongType = 3;
    public const int InitFailed = 4;

    private static int loads;

    /// <summary>
    /// The def <paramref name="name"/> (its Bjolang name) of the module at
    /// <paramref name="path"/>, as a <typeparamref name="T"/>. Raises
    /// <see cref="PluginException"/>.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "A plugin is loaded only where the JIT runs.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "A plugin is loaded only where the JIT runs.")]
    [UnconditionalSuppressMessage("AOT", "IL3000", Justification = "A plugin is loaded only where the JIT runs.")]
    public static T Load<T>(string path, string name) {
        if (!RuntimeFeature.IsDynamicCodeSupported) {
            throw new PluginException(BadFile, path, name,
                $"{path}: this program is compiled with Native AOT, which cannot load a module");
        }
        var full = System.IO.Path.GetFullPath(path);
        if (!File.Exists(full)) {
            throw new PluginException(NotFound, path, name, $"{path}: no such file");
        }
        var context = new PluginContext(full, Interlocked.Increment(ref loads));
        Assembly assembly;
        try {
            assembly = PluginContext.LoadFresh(context, full);
        } catch (BadImageFormatException e) {
            throw new PluginException(BadFile, path, name, $"{path}: not an assembly: {e.Message}", cause: e);
        } catch (FileLoadException e) {
            throw new PluginException(BadFile, path, name, $"{path}: {e.Message}", cause: e);
        }
        var key = assembly.GetName().Name ?? "";
        int dot = key.LastIndexOf('.');
        if (!key.StartsWith("BjoMod.", StringComparison.Ordinal) || dot < 0) {
            throw new PluginException(BadFile, path, name, $"{path}: not a Bjolang module");
        }
        var className = key[..dot] + "." + Sanitize(key[(dot + 1)..]) + "_Module";
        var module = assembly.GetType(className);
        if (module is null) {
            throw new PluginException(BadFile, path, name, $"{path}: not a Bjolang module (no class {className})");
        }
        var field = module.GetField(Sanitize(name), BindingFlags.Public | BindingFlags.Static);
        if (field is null) {
            throw new PluginException(NoExport, path, name, $"{path}: no exported def {name}");
        }
        if (!typeof(T).IsAssignableFrom(field.FieldType)) {
            throw new PluginException(WrongType, path, name,
                $"{path}: {name} is a {field.FieldType.FullName}, not a {typeof(T).FullName}",
                wanted: typeof(T).FullName ?? typeof(T).Name, found: field.FieldType.FullName ?? field.FieldType.Name);
        }
        try {
            return (T)field.GetValue(null)!;
        } catch (Exception e) when (e is TypeInitializationException or TargetInvocationException) {
            // Reflection wraps the initializer's exception once or twice.
            Exception cause = e;
            while (cause is TypeInitializationException or TargetInvocationException && cause.InnerException is not null) {
                cause = cause.InnerException;
            }
            throw new PluginException(InitFailed, path, name,
                $"{path}: the module raised while it was initialized: {cause.Message}", cause: cause);
        }
    }

    /// <summary>
    /// How the compiler spells a Bjolang name in C#, as metadata has it (no
    /// <c>@</c>). A copy of <c>sanitizeIdent</c> in Naming.fs, for one segment.
    /// </summary>
    public static string Sanitize(string name) {
        var s = name.Replace("-", "sub").Replace("?", "_QMARK").Replace("!", "_BANG").Replace("+", "add")
            .Replace("*", "mul").Replace("/", "div").Replace("<", "lt").Replace(">", "gt").Replace("=", "eq")
            .Replace("'", "").Replace("&", "arg_").Replace("#", "hash__");
        var sb = new StringBuilder();
        foreach (var r in s.EnumerateRunes()) {
            if (IdentifierChar(r)) {
                sb.Append(r.ToString());
            } else {
                sb.Append($"_u{r.Value:X}_");
            }
        }
        var result = sb.ToString();
        return result.Length > 0 && char.IsDigit(result[0]) ? "_" + result : result;
    }

    private static bool IdentifierChar(Rune r) {
        if (Rune.IsLetterOrDigit(r) || r.Value == '_') return true;
        return Rune.GetUnicodeCategory(r) switch {
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.Format
                or UnicodeCategory.LetterNumber => true,
            _ => false,
        };
    }

    /// The context of one load: the program's assemblies first, then the
    /// DLLs of the plugin's directory, then the assemblies its build records
    /// name, each by assembly name. A module's DLL is named after its source
    /// file, not its assembly.
    [NonUserCode]
    private sealed class PluginContext : AssemblyLoadContext {
        private readonly string dir;
        private Dictionary<string, string>? byName;

        public PluginContext(string path, int number) : base($"plugin {number}: {path}") {
            dir = System.IO.Path.GetDirectoryName(path) ?? ".";
        }

        protected override Assembly? Load(AssemblyName name) {
            try {
                return Default.LoadFromAssemblyName(name);
            } catch (FileNotFoundException) {
            } catch (FileLoadException) {
            }
            byName ??= Linked(dir);
            return name.Name is not null && byName.TryGetValue(name.Name, out var path)
                ? LoadFresh(this, path)
                : null;
        }

        /// Loads the assembly at `path` into `context` from a copy of its
        /// bytes, and its .pdb beside it when there is one. Raises
        /// BadImageFormatException for a file that is not an assembly.
        public static Assembly LoadFresh(AssemblyLoadContext context, string path) {
            using var image = new MemoryStream(File.ReadAllBytes(path));
            var pdbPath = System.IO.Path.ChangeExtension(path, ".pdb");
            if (!File.Exists(pdbPath)) {
                return context.LoadFromStream(image);
            }
            using var pdb = new MemoryStream(File.ReadAllBytes(pdbPath));
            return context.LoadFromStream(image, pdb);
        }

        /// The assemblies a plugin in `dir` can use, by assembly name:
        /// - the DLLs of `dir`;
        /// - the `dep PATH` and `link NAME PATH` lines of the build records
        ///   (`*.bjobuild`) of `dir`. A relative path is relative to the
        ///   record's directory.
        /// The first of a name wins. A file that is not an assembly, or is
        /// gone, is left out.
        private static Dictionary<string, string> Linked(string dir) {
            var table = new Dictionary<string, string>();
            void AddFile(string file) {
                try {
                    var assemblyName = AssemblyName.GetAssemblyName(file).Name;
                    if (assemblyName is not null) table.TryAdd(assemblyName, file);
                } catch (Exception e) when (e is BadImageFormatException or FileLoadException
                                                or FileNotFoundException or IOException) {
                }
            }
            foreach (var file in Directory.EnumerateFiles(dir, "*.dll")) {
                AddFile(file);
            }
            foreach (var record in Directory.EnumerateFiles(dir, "*.bjobuild")) {
                string[] lines;
                try {
                    lines = File.ReadAllLines(record);
                } catch (IOException) {
                    continue;
                }
                foreach (var line in lines) {
                    if (line.StartsWith("dep ", StringComparison.Ordinal)) {
                        AddFile(System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, line[4..])));
                    } else if (line.StartsWith("link ", StringComparison.Ordinal)) {
                        var rest = line[5..];
                        int space = rest.IndexOf(' ');
                        if (space > 0) {
                            var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, rest[(space + 1)..]));
                            if (File.Exists(path)) table.TryAdd(rest[..space], path);
                        }
                    }
                }
            }
            return table;
        }
    }
}
