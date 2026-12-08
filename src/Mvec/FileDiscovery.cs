using System.IO.Enumeration;

namespace Mvec;

internal sealed class FileDiscovery(Project project, IndexConfig config, Action<string, Exception> report)
{
    private static readonly EnumerationOptions ScanOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };
    private readonly Dictionary<string, DirectoryState> directories = new(Project.PathComparer);

    public static bool RulePath(ReadOnlySpan<char> path)
    {
        var slash = path.LastIndexOf('/');
        return RuleName(path[(slash + 1)..]) || path[(slash + 1)..].SequenceEqual(".git")
            || path.SequenceEqual(".git/info/exclude") || path.EndsWith("/.git/info/exclude", StringComparison.Ordinal)
            || path.SequenceEqual(".git/commondir") || path.EndsWith("/.git/commondir", StringComparison.Ordinal);
    }

    private static bool RuleName(ReadOnlySpan<char> name) =>
        name.SequenceEqual(".gitignore") || name.SequenceEqual(".ignore") || name.SequenceEqual(".rgignore");

    internal bool Includes(string relative, bool isDirectory)
    {
        if (!config.RespectIgnoreFiles)
            return true;
        var slash = relative.LastIndexOf('/');
        var directory = slash < 0 ? project.Root : Path.Join(project.Root, relative.AsSpan(0, slash));
        var state = Selection(directory);
        return state.Included && Accepts(state.Scope, state.Prefix, relative.AsSpan(slash + 1), isDirectory);
    }

    public IEnumerable<string> Files(string directory, CancellationToken ct)
    {
        var dirs = new Stack<string>();
        dirs.Push(directory);
        while (dirs.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            using var entries = Open(dir);
            while (entries is not null && Read(entries, dir))
            {
                var (path, isDirectory) = entries.Current;
                if (isDirectory)
                    dirs.Push(path);
                else
                    yield return Relative(path);
            }
        }
    }

    // OpenDirectory yields only lexical descendants of the selected project root.
    private string Relative(string path)
    {
        var relative = path[(Path.EndsInDirectorySeparator(project.Root) ? project.Root.Length : project.Root.Length + 1)..];
        return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private IEnumerator<(string Path, bool IsDirectory)>? Open(string path)
    {
        try
        {
            var state = config.RespectIgnoreFiles ? Selection(path) : default;
            if (config.RespectIgnoreFiles && !state.Included)
                return null;
            return new FileSystemEnumerable<(string Path, bool IsDirectory)>(path,
                static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory), ScanOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    Project.IncludesComponent(entry.FileName, config)
                    && (!config.RespectIgnoreFiles || Accepts(state.Scope, state.Prefix, entry.FileName, entry.IsDirectory))
                    && (entry.Attributes & FileAttributes.ReparsePoint) == 0
            }.GetEnumerator();
        }
        catch (DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException ex) { report(project.Relative(path), ex); return null; }
    }

    private bool Read(IEnumerator<(string Path, bool IsDirectory)> entries, string directory)
    {
        try { return entries.MoveNext(); }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException ex) { report(project.Relative(directory), ex); return false; }
    }

    private DirectoryState Selection(string directory)
    {
        if (directories.TryGetValue(directory, out var state))
            return state;
        var missing = new Stack<string>();
        var current = directory;
        while (!directories.TryGetValue(current, out state))
        {
            if (Project.PathComparer.Equals(current, project.Root))
            {
                state = Root(current);
                directories.Add(current, state);
                break;
            }
            missing.Push(current);
            current = Path.GetDirectoryName(current)!;
        }
        while (missing.TryPop(out var next))
        {
            var included = state.Included && Accepts(state.Scope, state.Prefix, Path.GetFileName(next), true);
            state = included ? Load(next, state) : default;
            directories.Add(next, state);
        }
        return state;
    }

    private DirectoryState Root(string directory)
    {
        var parents = new Stack<string>();
        var state = new DirectoryState(null, "", true);
        var parent = Path.GetDirectoryName(directory);
        while (parent is not null)
        {
            parents.Push(parent);
            if (GitDirectory(parent) is not null)
            {
                // Inherit only from the enclosing working tree; a standalone project
                // starts applying Git-style rules at its own root.
                while (parents.TryPop(out var ancestor))
                    state = Load(ancestor, state, projectLocal: false);
                break;
            }
            parent = Path.GetDirectoryName(parent);
        }
        return Load(directory, state);
    }

    private DirectoryState Load(string directory, DirectoryState parent, bool projectLocal = true)
    {
        var root = GitDirectory(directory);
        var git = ReadRules(Path.Join(directory, ".gitignore"));
        var ignore = projectLocal ? ReadRules(Path.Join(directory, ".ignore")) : [];
        var rg = projectLocal ? ReadRules(Path.Join(directory, ".rgignore")) : [];
        var exclude = root is not null ? ReadRules(Path.Join(root, "info", "exclude")) : [];
        var prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        if (Path.DirectorySeparatorChar != '/')
            prefix = prefix.Replace(Path.DirectorySeparatorChar, '/');
        var scope = parent.Scope;
        if (root is not null || git.Length + ignore.Length + rg.Length + exclude.Length != 0)
            scope = new(prefix.Length, root is not null, git, ignore, rg, exclude, parent.Scope,
                parent.Scope?.HasAnchored == true || Array.Exists(git, Anchored) || Array.Exists(ignore, Anchored)
                    || Array.Exists(rg, Anchored) || Array.Exists(exclude, Anchored));
        return new(scope, prefix, true);
    }

    private static bool Anchored(IgnoreRule rule) => rule.Anchored;

    private IgnoreRule[] ReadRules(string path)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return [];
            var rules = new List<IgnoreRule>();
            foreach (var line in File.ReadLines(path))
                if (IgnoreRule.Parse(line) is { } rule)
                    rules.Add(rule);
            return rules.ToArray();
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report(project.Relative(path), ex);
            return [];
        }
    }

    private string? GitDirectory(string directory)
    {
        var marker = Path.Join(directory, ".git");
        if (!Directory.Exists(marker) && !File.Exists(marker))
            return null;
        try
        {
            var attrs = File.GetAttributes(marker);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return null;
            if ((attrs & FileAttributes.Directory) != 0)
                return marker;
            var target = ReadFirstLine(marker);
            if (target is null || !target.StartsWith("gitdir:", StringComparison.Ordinal))
                return null;
            var path = target.AsSpan("gitdir:".Length).Trim();
            if (path.IsEmpty)
                return null;
            var gitDir = Path.GetFullPath(path.ToString(), directory);
            string? common;
            try { common = ReadFirstLine(Path.Join(gitDir, "commondir")); }
            catch (FileNotFoundException) { common = null; }
            catch (DirectoryNotFoundException) { common = null; }
            return string.IsNullOrWhiteSpace(common) ? gitDir : Path.GetFullPath(common.Trim(), gitDir);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            report(project.Relative(marker), ex);
            return null;
        }
    }

    private static string? ReadFirstLine(string path)
    {
        using var reader = File.OpenText(path);
        return reader.ReadLine();
    }

    private static bool Accepts(Scope? scope, string prefix, ReadOnlySpan<char> name, bool directory)
    {
        // Discovery control files do not become searchable documents.
        if (RuleName(name))
            return false;
        if (scope is null)
            return true;

        var length = scope.HasAnchored ? prefix.Length + name.Length : 0;
        Span<char> full = length <= 1024 ? stackalloc char[length] : new char[length];
        var materialized = false;
        bool? ignore = null, git = null, exclude = null;
        var inGit = true;
        for (; scope is not null; scope = scope.Parent)
        {
            bool? candidate = null;
            if (scope.Rg.Length != 0)
                candidate = Evaluate(scope.Rg, scope.PrefixLength, prefix, name, directory, full, ref materialized);
            if (candidate.HasValue)
                return !candidate.Value;
            if (ignore is null && scope.Ignore.Length != 0)
                ignore = Evaluate(scope.Ignore, scope.PrefixLength, prefix, name, directory, full, ref materialized);
            if (inGit)
            {
                if (git is null && scope.Git.Length != 0)
                    git = Evaluate(scope.Git, scope.PrefixLength, prefix, name, directory, full, ref materialized);
                if (scope.GitBoundary)
                {
                    if (scope.Exclude.Length != 0)
                        exclude = Evaluate(scope.Exclude, scope.PrefixLength, prefix, name, directory, full, ref materialized);
                    inGit = false;
                }
            }
        }
        return !(ignore ?? git ?? exclude ?? false);
    }

    private static bool? Evaluate(IgnoreRule[] rules, int offset, string prefix, ReadOnlySpan<char> name,
        bool isDirectory, Span<char> full, ref bool materialized)
    {
        for (var index = rules.Length - 1; index >= 0; index--)
        {
            var rule = rules[index];
            if (rule.Directory && !isDirectory)
                continue;
            if (!rule.Anchored || offset == prefix.Length)
            {
                if (rule.Matches(name))
                    return !rule.Negated;
                continue;
            }
            if (!materialized)
            {
                prefix.AsSpan().CopyTo(full);
                name.CopyTo(full[prefix.Length..]);
                materialized = true;
            }
            if (rule.Matches(full[offset..]))
                return !rule.Negated;
        }
        return null;
    }

    private readonly record struct DirectoryState(Scope? Scope, string Prefix, bool Included);

    private sealed record Scope(int PrefixLength, bool GitBoundary, IgnoreRule[] Git, IgnoreRule[] Ignore,
        IgnoreRule[] Rg, IgnoreRule[] Exclude, Scope? Parent, bool HasAnchored);
}
