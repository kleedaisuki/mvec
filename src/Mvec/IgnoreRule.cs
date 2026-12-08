using System.Text;
using System.Text.RegularExpressions;

namespace Mvec;

internal sealed class IgnoreRule(bool anchored, bool directory, bool negated, string? literal, string? suffix, Regex? matcher)
{
    public bool Anchored { get; } = anchored;
    public bool Directory { get; } = directory;
    public bool Negated { get; } = negated;

    public bool Matches(ReadOnlySpan<char> path)
    {
        if (literal is not null)
            return path.SequenceEqual(literal);
        if (suffix is not null)
            return path.EndsWith(suffix, StringComparison.Ordinal);
        return matcher!.IsMatch(path);
    }

    public static IgnoreRule? Parse(string line)
    {
        var pattern = Trim(line.AsSpan());
        if (pattern.IsEmpty || pattern[0] == '#')
            return null;
        var negated = pattern[0] == '!';
        if (negated)
            pattern = pattern[1..];
        var directory = pattern.EndsWith("/");
        if (directory)
            pattern = pattern[..^1];
        var anchored = pattern.Contains('/');
        if (pattern.StartsWith("/"))
            pattern = pattern[1..];
        if (pattern.IsEmpty)
            return null;
        if (pattern.IndexOfAny("*?[\\") < 0)
            return new(anchored, directory, negated, pattern.ToString(), null, null);
        if (!anchored && pattern[0] == '*' && pattern[1..].IndexOfAny("*?[\\") < 0)
            return new(anchored, directory, negated, null, pattern[1..].ToString(), null);
        var expression = Glob(pattern);
        if (expression is null)
            return null;
        try
        {
            return new(anchored, directory, negated, null, null,
                new(expression, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private static ReadOnlySpan<char> Trim(ReadOnlySpan<char> pattern)
    {
        while (!pattern.IsEmpty && pattern[^1] == ' ')
        {
            var backslashes = 0;
            for (var i = pattern.Length - 2; i >= 0 && pattern[i] == '\\'; i--)
                backslashes++;
            if ((backslashes & 1) != 0)
                break;
            pattern = pattern[..^1];
        }
        return pattern;
    }

    private static string? Glob(ReadOnlySpan<char> pattern)
    {
        var result = new StringBuilder(pattern.Length + 16).Append(@"\A");
        for (var i = 0; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case '\\':
                    if (++i == pattern.Length)
                        return null;
                    Literal(result, pattern[i]);
                    break;
                case '*':
                    Stars(pattern, result, ref i);
                    break;
                case '?':
                    result.Append("[^/]");
                    break;
                case '[':
                    if (!Class(pattern, result, ref i))
                        result.Append(@"\[");
                    break;
                default:
                    Literal(result, pattern[i]);
                    break;
            }
        }
        return result.Append(@"\z").ToString();
    }

    private static void Stars(ReadOnlySpan<char> pattern, StringBuilder result, ref int i)
    {
        var start = i;
        while (i + 1 < pattern.Length && pattern[i + 1] == '*')
            i++;
        var next = i + 1;
        if (i - start != 1 || (start != 0 && pattern[start - 1] != '/'))
        {
            result.Append("[^/]*");
            return;
        }
        if (next == pattern.Length)
            result.Append(@"[\s\S]*");
        else if (pattern[next] == '/')
        {
            result.Append("(?:[^/]+/)*");
            i++;
        }
        else
            result.Append("[^/]*");
    }

    private static bool Class(ReadOnlySpan<char> pattern, StringBuilder result, ref int i)
    {
        var first = i + 1;
        var inverted = first < pattern.Length && pattern[first] is '!' or '^';
        if (inverted)
            first++;
        var close = first;
        if (close < pattern.Length && pattern[close] == ']')
            close++;
        for (; close < pattern.Length && pattern[close] != ']'; close++)
            if (pattern[close] == '\\')
                close++;
        if (close >= pattern.Length || close == first)
            return false;
        result.Append(inverted ? "[^/" : "[");
        for (var k = first; k < close; k++)
        {
            var value = pattern[k];
            if (value == '\\' && k + 1 < close)
            {
                value = pattern[++k];
                if (value is '[' or ']' or '^' or '\\' or '-')
                    result.Append('\\');
            }
            else if (value is '[' or ']' or '^')
                result.Append('\\');
            result.Append(value);
        }
        if (!inverted)
            result.Append("-[/]");
        result.Append(']');
        i = close;
        return true;
    }

    private static void Literal(StringBuilder result, char value)
    {
        if (".^$[](){}*+?|\\".Contains(value))
            result.Append('\\');
        result.Append(value);
    }
}
