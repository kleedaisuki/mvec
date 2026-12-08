using System.Net.Http.Headers;

namespace Mvec;

internal readonly struct EmbeddingCredential(AuthenticationHeaderValue? configured, HashSet<string>? indexExclusions = null)
{
    public HashSet<string>? IndexExclusions { get; } = indexExclusions;

    public static EmbeddingCredential Load(Project project, string? inline, string? file)
    {
        if (inline is not null && file is not null)
            throw new InvalidDataException("Set one of [embedding].api_key and [embedding].api_key_file.");
        if (inline is not null)
            return new(Bearer(inline, "[embedding].api_key"),
                ExcludeProjectFiles(project, project.ConfigPath, ResolveLinks(new FileInfo(project.ConfigPath))));
        if (file is null)
            return default;

        const string setting = "[embedding].api_key_file";
        if (string.IsNullOrWhiteSpace(file))
            throw new InvalidDataException($"{setting} requires a file path.");

        string path, target, value;
        try
        {
            path = Path.GetFullPath(file, project.Root);
            target = ResolveLinks(new FileInfo(path));
            value = File.ReadAllText(target);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException($"The file configured by {setting} was not found.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Access to the file configured by {setting} was denied.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException($"Could not read the file configured by {setting}.");
        }

        return new(Bearer(value, setting), ExcludeProjectFiles(project, path, target));
    }

    private static HashSet<string>? ExcludeProjectFiles(Project project, string path, string target)
    {
        var root = ResolveLinks(new DirectoryInfo(project.Root));
        HashSet<string>? excluded = null;
        Exclude(project.Root, path);
        // The configured alias might live outside the project while the actual file is inside it.
        Exclude(root, target);
        return excluded;

        void Exclude(string baseDirectory, string fullPath)
        {
            var relative = Path.GetRelativePath(baseDirectory, fullPath).Replace(Path.DirectorySeparatorChar, '/');
            if (relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal)
                || Path.IsPathRooted(relative) || relative.StartsWith(".mvec/", OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return;
            (excluded ??= new(OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : Project.PathComparer)).Add(relative);
        }
    }

    public AuthenticationHeaderValue? Authorization(string variable) => configured ??
        (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } key ? new("Bearer", key) : null);

    private static AuthenticationHeaderValue Bearer(string value, string source)
    {
        var key = value.Trim();
        foreach (var c in key)
            if (c is < '!' or > '~')
                throw InvalidKey(source);
        return key.Length == 0 ? throw InvalidKey(source) : new("Bearer", key);
    }

    private static InvalidDataException InvalidKey(string source) =>
        new($"{source} requires a nonempty API key without embedded whitespace or control characters.");

    private static string ResolveLinks(FileSystemInfo entry, int remaining = 40)
    {
        var parent = Path.GetDirectoryName(entry.FullName);
        if (parent is null)
            return entry.FullName;
        var canonical = ResolveLinks(new DirectoryInfo(parent), remaining);
        if (!Project.PathComparer.Equals(canonical, parent))
        {
            canonical = Path.Join(canonical, entry.Name);
            entry = entry is DirectoryInfo ? new DirectoryInfo(canonical) : new FileInfo(canonical);
        }
        if (entry.ResolveLinkTarget(returnFinalTarget: false) is not { } target)
            return entry.FullName;
        if (remaining == 0)
            throw new IOException("Too many symbolic links in the credential path.");
        return ResolveLinks(target, remaining - 1);
    }
}
