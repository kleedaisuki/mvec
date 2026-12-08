using System.Buffers;
using System.Text.RegularExpressions;

namespace Mvec;

internal sealed class PathScope(string[] literals, Regex[] regexes)
{
    private static readonly bool Windows = OperatingSystem.IsWindows();
    private static readonly StringComparison LiteralComparison = Windows
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly SearchValues<char> RegexSyntax = SearchValues.Create(Windows
        ? "^$[]()|*+?{}" : "^$[]()|*+?{}\\");
    private static readonly TimeSpan MatchBudget = TimeSpan.FromMilliseconds(50);

    public bool IsUnrestricted => literals is [""];
    public IReadOnlyList<string>? BinaryLiteralPaths => !Windows && regexes.Length == 0 ? literals : null;

    public static PathScope? Compile(string[]? patterns)
    {
        if (patterns is not { Length: > 0 })
            return null;

        var literals = new HashSet<string>(Project.PathComparer);
        var regexes = new Dictionary<string, Regex>(StringComparer.Ordinal);
        foreach (var pattern in patterns)
        {
            if (string.IsNullOrEmpty(pattern) || pattern.Contains('\0'))
                throw new ArgumentException("Expected a nonempty path or path regex.");
            var value = pattern.AsSpan();
            if (value.StartsWith("path:", StringComparison.Ordinal))
                literals.Add(Normalize(value[5..]));
            else if (value.StartsWith("re:", StringComparison.Ordinal))
                AddRegex(value[3..].ToString());
            else if (value.ContainsAny(RegexSyntax))
                AddRegex(pattern);
            else
                literals.Add(Normalize(value));
        }

        if (literals.Contains(""))
            return new([""], []);
        var prefixes = new List<string>(literals.Count);
        foreach (var path in literals.OrderBy(static path => path.Length))
            if (!prefixes.Exists(prefix => Contains(prefix, path)))
                prefixes.Add(path);
        return new(prefixes.ToArray(), regexes.Values.ToArray());

        void AddRegex(string pattern)
        {
            if (pattern.Length == 0)
                throw new ArgumentException("Expected a regular expression after re:.");
            if (regexes.ContainsKey(pattern))
                return;
            try { regexes.Add(pattern, new Regex(pattern, RegexOptions.CultureInvariant, MatchBudget)); }
            catch (RegexParseException ex)
            {
                throw new ArgumentException($"Invalid path regex: {ex.Message} Use path: for a literal path.", ex);
            }
        }
    }

    public bool Matches(string path)
    {
        if (IsUnrestricted)
            return true;
        foreach (var prefix in literals)
            if (Contains(prefix, path))
                return true;
        try
        {
            foreach (var regex in regexes)
                if (regex.IsMatch(path))
                    return true;
        }
        catch (RegexMatchTimeoutException ex)
        {
            throw new ArgumentException("A path regex exceeded its matching deadline. Simplify it or use path: for a literal.", ex);
        }
        return false;
    }

    private static bool Contains(string prefix, string path) =>
        path.StartsWith(prefix, LiteralComparison)
        && (path.Length == prefix.Length || path[prefix.Length] == '/');

    private static string Normalize(ReadOnlySpan<char> path)
    {
        if (path.IsEmpty || Path.IsPathRooted(path))
            throw new ArgumentException("Path scopes must be relative to the project root.");
        var normalized = path.ToString();
        if (Windows)
            normalized = normalized.Replace('\\', '/');
        var parts = new List<string>();
        foreach (var part in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;
            if (part != "..")
            {
                parts.Add(part);
                continue;
            }
            if (parts.Count == 0)
                throw new ArgumentException("A path scope cannot go above the project root.");
            parts.RemoveAt(parts.Count - 1);
        }
        return string.Join('/', parts);
    }
}
