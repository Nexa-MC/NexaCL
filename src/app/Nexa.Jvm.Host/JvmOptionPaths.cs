using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Nexa.Jvm.Host;

/// <summary>
/// Windows VM options reach HotSpot in the runtime's native code page, so a game path that uses
/// characters outside it (for example a Chinese instance name on a UTF-8-unaware runtime) cannot
/// be passed verbatim. Such paths are replaced with their 8.3 short aliases, which name the same
/// files in ASCII. File names that also appear outside a path (Forge's ignoreList matches the
/// version jar by name) follow the alias so name-based matching keeps working.
/// </summary>
internal static partial class JvmOptionPaths
{
    internal static IReadOnlyList<string> Represent(IReadOnlyList<string> options, uint codePage) =>
        Represent(options, value => codePage == 0 ? value.All(char.IsAscii) : JvmOptionEncoding.CanEncode(value, codePage), GetShortPath);

    internal static IReadOnlyList<string> Represent(IReadOnlyList<string> options, Func<string, bool> representable, Func<string, string?> shortPath)
    {
        string[] result = [.. options];
        Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < result.Length; index++)
            if (!representable(result[index])) result[index] = ShortenPaths(result[index], representable, shortPath, names);
        for (int index = 0; index < result.Length; index++)
        {
            if (representable(result[index])) continue;
            string value = result[index];
            foreach ((string name, string alias) in names.OrderByDescending(static pair => pair.Key.Length))
                value = value.Replace(name, alias, StringComparison.OrdinalIgnoreCase);
            if (!representable(value)) throw new EncoderFallbackException("Unsupported JVM native option encoding.");
            result[index] = value;
        }
        return result;
    }

    private static string ShortenPaths(string option, Func<string, bool> representable, Func<string, string?> shortPath, Dictionary<string, string> names)
    {
        StringBuilder output = new(option.Length);
        int copied = 0;
        foreach (Match match in PathStart().Matches(option))
        {
            if (match.Index < copied) continue;
            int extent = option.IndexOfAny([';', '"'], match.Index);
            if (extent < 0) extent = option.Length;
            string segment = option[match.Index..extent];
            if (representable(segment)) continue;
            // Prefer the longest prefix that names an existing file or directory; suffixes such as
            // a Java agent's "=options" are not part of the path.
            for (int end = segment.Length; end > match.Length; end--)
            {
                if (end != segment.Length && segment[end] is not ('\\' or '/' or '=' or ',')) continue;
                string candidate = segment[..end].Replace('/', '\\');
                // Shorter prefixes of a representable prefix are representable too.
                if (representable(candidate)) break;
                if (shortPath(candidate) is not { } alias || !representable(alias)) continue;
                RememberNames(candidate, alias, representable, names);
                output.Append(option, copied, match.Index - copied).Append(alias);
                copied = match.Index + end;
                break;
            }
        }
        return copied == 0 ? option : output.Append(option, copied, option.Length - copied).ToString();
    }

    private static void RememberNames(string path, string alias, Func<string, bool> representable, Dictionary<string, string> names)
    {
        string[] parts = path.Split('\\'), aliases = alias.Split('\\');
        if (parts.Length != aliases.Length) return;
        for (int index = 0; index < parts.Length; index++)
            if (!representable(parts[index]) && representable(aliases[index])) names.TryAdd(parts[index], aliases[index]);
    }

    private static unsafe string? GetShortPath(string path)
    {
        if (!OperatingSystem.IsWindows() || !Path.Exists(path)) return null;
        char* buffer = stackalloc char[1024];
        uint length = GetShortPathNameW(path, buffer, 1024);
        return length is 0 or >= 1024 ? null : new string(buffer, 0, (int)length);
    }

    // Drive-letter and UNC roots that are not the tail of a longer word (e.g. "-javaagent:C:\").
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[A-Za-z]:[\\/]|\\\\)")]
    private static partial Regex PathStart();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern unsafe uint GetShortPathNameW(string longPath, char* shortPath, uint capacity);
}
