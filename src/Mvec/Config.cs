using System.Buffers;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using Tomlyn;
using Tomlyn.Serialization;

namespace Mvec;

internal sealed class Config
{
    [TomlPropertyName("daemon")] public DaemonConfig Daemon { get; set; } = new();
    [TomlPropertyName("http")] public HttpConfig Http { get; set; } = new();
    [TomlPropertyName("embedding")] public EmbeddingConfig Embedding { get; set; } = new();
    [TomlPropertyName("search")] public SearchConfig Search { get; set; } = new();
    [TomlPropertyName("index")] public IndexConfig Index { get; set; } = new();

    public static Config Load(Project project)
    {
        Config config;
        try
        {
            config = TomlSerializer.Deserialize(File.ReadAllText(project.ConfigPath), ConfigToml.Default.Config)
                ?? throw new InvalidDataException("The project configuration is empty.");
        }
        catch (TomlException ex)
        {
            // Parser messages can quote source text, including an inline credential.
            var location = ex.Line is { } line ? $" at line {line}, column {ex.Column}" : "";
            throw new InvalidDataException($"Invalid TOML in {project.ConfigPath}{location}.");
        }
        var e = config.Embedding;
        if (e.Provider is not ("openrouter" or "voyage") || string.IsNullOrWhiteSpace(e.Model)
            || e.Dimensions is < 1 or > 16384 || e.BatchSize is < 1 or > 128
            || e.QueryCacheEntries is < 0 or > 4096 || e.DocumentParallelism is < 1 or > 8
            || e.QueryCacheBytes is < 0 or > 268_435_456 || e.QueryCacheSeconds is < 0 or > 86400)
            throw new InvalidDataException("Invalid [embedding] provider, model, dimensions, batch size, parallelism or query cache settings.");
        if (e.Url.Scheme is not ("http" or "https") || (e.Url.Scheme == "http" && !e.Url.IsLoopback)
            || (e.Provider == "openrouter" && string.IsNullOrWhiteSpace(e.Route)))
            throw new InvalidDataException("Use an HTTPS embedding endpoint (HTTP is allowed on loopback); OpenRouter requires a route.");
        if (e.QueryModel is not null &&
            (string.IsNullOrWhiteSpace(e.QueryModel) || (e.QueryModel != e.Model &&
                !(e.Dimensions is 256 or 512 or 1024 or 2048 && e.IsVoyage4(e.Model) && e.IsVoyage4(e.QueryModel)))))
            throw new InvalidDataException("Distinct [embedding].query_model is supported only within the Voyage 4 space.");
        var s = config.Search;
        if (!SearchPolicies.IsAlgorithm(s.Mode) || !SearchPolicies.IsStorage(s.Consistency) || s.TrainMinVectors is < 16 or > 100_000
            || !(s.Probe > 0 && s.Probe <= 1) || s.Candidates is < 1 or > 32 || s.MmapBytes is < 0 or > 268_435_456
            || s.TopK is < 1 or > 100 || s.ReaderParallelism is < 0 or > 32 || s.HnswEf is < 16 or > 4096)
            throw new InvalidDataException("Invalid [search] mode, consistency, top_k, train_min_vectors, probe, candidates, hnsw_ef, reader_parallelism or mmap_bytes.");
        var i = config.Index;
        if (i.ChunkChars is < 128 or > 16000 || i.MaxFileBytes is < 128 or > 134_217_728
            || i.ReconcileSeconds is < 1 or > 86400 || i.RetiredCacheBytes is < 0 or > 1_073_741_824
            || i.Chunking is not ("line" or "stable"))
            throw new InvalidDataException("Invalid [index] chunk_chars, chunking, max_file_bytes, reconcile_seconds or retired_cache_bytes.");
        if (config.Daemon.IdleSeconds is < 0 or > 86400)
            throw new InvalidDataException("[daemon].idle_seconds must be between 0 and 86400 (0 keeps the daemon running).");
        e.LoadCredential(project, i);
        return config;
    }

    public const string Template = """
        # [daemon]
        # idle_seconds = 900 # 0 keeps the background daemon running.

        # [http]
        # listen = "127.0.0.1:8765"

        [embedding]
        provider = "openrouter"
        model = "mongodb/voyage-code-4"
        dimensions = 1024
        route = "voyageai"
        # api_key_file = ".mvec/embedding.key" # Or api_key = "..."; otherwise use the provider's environment variable.
        batch_size = 32
        document_parallelism = 4
        query_cache_entries = 128
        query_cache_bytes = 2097152
        query_cache_seconds = 300

        [search]
        mode = "exact" # exact, ann, hnsw, auto
        consistency = "fresh" # fresh, snapshot, auto
        top_k = 10
        reader_parallelism = 0 # Automatic, capped at four readers.
        train_min_vectors = 5000
        probe = 0.10
        candidates = 4
        hnsw_ef = 128

        [index]
        respect_ignore_files = true
        chunk_chars = 1800
        max_file_bytes = 2097152
        reconcile_seconds = 300
        exclude = []
        """;
}

internal sealed class DaemonConfig
{
    [TomlPropertyName("idle_seconds")] public int IdleSeconds { get; set; } = 15 * 60;
}

internal sealed class HttpConfig
{
    [TomlPropertyName("listen")] public string? Listen { get; set; }
    [TomlPropertyName("token_env")] public string? TokenEnv { get; set; }
}

internal sealed class EmbeddingConfig
{
    [TomlPropertyName("provider")] public string Provider { get; set; } = "openrouter";
    [TomlPropertyName("model")] public string Model { get; set; } = "mongodb/voyage-code-4";
    [TomlPropertyName("query_model")] public string? QueryModel { get; set; }
    [TomlPropertyName("dimensions")] public int Dimensions { get; set; } = 1024;
    [TomlPropertyName("route")] public string? ConfiguredRoute { get; set; }
    public string Route => ConfiguredRoute ?? (IsMongoDbModel(Model) ? "voyageai"
        : Model.StartsWith("openai/", StringComparison.Ordinal) ? "openai" : "");
    [TomlPropertyName("batch_size")] public int BatchSize { get; set; } = 32;
    [TomlPropertyName("document_parallelism")] public int DocumentParallelism { get; set; } = 4;
    [TomlPropertyName("query_cache_entries")] public int QueryCacheEntries { get; set; } = 128;
    [TomlPropertyName("query_cache_bytes")] public int QueryCacheBytes { get; set; } = 2 * 1024 * 1024;
    [TomlPropertyName("query_cache_seconds")] public int QueryCacheSeconds { get; set; } = 300;
    [TomlPropertyName("endpoint")] public string? Endpoint { get; set; }
    [TomlPropertyName("api_key")] public string? ApiKey { get; set; }
    [TomlPropertyName("api_key_file")] public string? ApiKeyFile { get; set; }
    [TomlPropertyName("key_env")] public string? KeyEnv { get; set; }

    internal EmbeddingCredential Credential { get; private set; }

    internal void LoadCredential(Project project, IndexConfig index)
    {
        Credential = EmbeddingCredential.Load(project, ApiKey, ApiKeyFile);
        index.CredentialPaths = Credential.IndexExclusions;
    }

    public Uri Url => new(Endpoint ?? (Provider == "voyage"
        ? "https://api.voyageai.com/v1/embeddings" : "https://openrouter.ai/api/v1/embeddings"));
    public string KeyVariable => KeyEnv ?? (Provider == "voyage" ? "VOYAGE_API_KEY" : "OPENROUTER_API_KEY");
    public bool IsVoyage4(string model)
    {
        var name = Provider == "voyage" ? model
            : Route == "voyageai" && IsMongoDbModel(model) ? model[(model.IndexOf('/') + 1)..] : "";
        return name is "voyage-4" or "voyage-4-lite" or "voyage-4-large";
    }

    private static bool IsMongoDbModel(string model) => model.StartsWith("mongodb/", StringComparison.Ordinal)
        || model.StartsWith("voyageai/", StringComparison.Ordinal);

    public bool UsesVoyageInputType => Provider == "voyage" || (Route == "voyageai" && IsMongoDbModel(Model));

    public string Space => Hash.OfText(FormattableString.Invariant(
        $"v2\n{Provider}\n{Url.AbsoluteUri}\n{Model}\n{Dimensions}\n{(Provider == "openrouter" ? Route : "")}"));
}

internal sealed class SearchConfig
{
    [TomlPropertyName("mode")] public string Mode { get; set; } = "exact";
    [TomlPropertyName("consistency")] public string Consistency { get; set; } = "fresh";
    [TomlPropertyName("top_k")] public int TopK { get; set; } = 10;
    [TomlPropertyName("reader_parallelism")] public int ReaderParallelism { get; set; }
    [TomlPropertyName("train_min_vectors")] public int TrainMinVectors { get; set; } = 5000;
    [TomlPropertyName("probe")] public double Probe { get; set; } = .10;
    [TomlPropertyName("candidates")] public int Candidates { get; set; } = 4;
    [TomlPropertyName("hnsw_ef")] public int HnswEf { get; set; } = 128;
    [TomlPropertyName("overlap_query")] public bool OverlapQuery { get; set; } = true;
    [TomlPropertyName("mmap_bytes")] public int MmapBytes { get; set; }
}

internal sealed class IndexConfig
{
    [TomlPropertyName("respect_ignore_files")] public bool RespectIgnoreFiles { get; set; }
    [TomlPropertyName("chunk_chars")] public int ChunkChars { get; set; } = 1800;
    [TomlPropertyName("chunking")] public string Chunking { get; set; } = "line";
    [TomlPropertyName("max_file_bytes")] public int MaxFileBytes { get; set; } = 2 * 1024 * 1024;
    [TomlPropertyName("reconcile_seconds")] public int ReconcileSeconds { get; set; } = 300;
    [TomlPropertyName("retired_cache_bytes")] public long RetiredCacheBytes { get; set; } = 8 * 1024 * 1024;
    [TomlPropertyName("exclude")] public string[] Exclude { get; set; } = [];

    internal HashSet<string>? CredentialPaths { get; set; }
}

[TomlSerializable(typeof(Config))]
internal partial class ConfigToml : TomlSerializerContext;

internal static class Hash
{
    public static string OfBytes(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash);
    }

    public static string OfText(string text)
    {
        var length = Encoding.UTF8.GetByteCount(text);
        byte[]? rented = null;
        Span<byte> bytes = length <= 4096 ? stackalloc byte[length]
            : length <= 1024 * 1024 ? (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length)
            : GC.AllocateUninitializedArray<byte>(length);
        try
        {
            Encoding.UTF8.GetBytes(text, bytes);
            return OfBytes(bytes);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }
}

internal sealed class Project
{
    private static readonly string[] Excluded = [".mvec", ".git", ".hg", ".svn", ".temp", "node_modules", "bin", "obj", ".env", ".env.*", "*.env"];
    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public string Root { get; }
    public string State => Path.Join(Root, ".mvec");
    public string ConfigPath => Path.Join(State, "config.toml");
    public string Socket => Path.Join(State, "mvec.sock");
    public string DaemonLog => Path.Join(State, "daemon.log");
    public string Pipe => "mvec-" + Hash.OfText(Root.ToUpperInvariant());

    public Project(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(Root))
            throw new DirectoryNotFoundException(Root);
        // A direct alias to the project root must address the same daemon.
        if (Directory.ResolveLinkTarget(Root, true) is { } target)
            Root = Path.TrimEndingDirectorySeparator(target.FullName);
    }

    public string Relative(string fullPath) => Path.GetRelativePath(Root, fullPath)
        .Replace(Path.DirectorySeparatorChar, '/');

    public string Resolve(string path)
    {
        var absolute = Path.GetFullPath(path, Root);
        var relative = Relative(absolute);
        if (relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new ArgumentException("Pass a file path inside the project.");
        return absolute;
    }

    public bool Includes(string path, IndexConfig config)
    {
        if (config.CredentialPaths?.Contains(path) == true)
            return false;
        var names = path.AsSpan();
        foreach (var range in names.Split('/'))
            if (!IncludesComponent(names[range], config))
                return false;
        return true;
    }

    internal static bool IncludesComponent(ReadOnlySpan<char> name, IndexConfig config)
    {
        foreach (var pattern in Excluded)
            if (FileSystemName.MatchesSimpleExpression(pattern, name, OperatingSystem.IsWindows()))
                return false;
        foreach (var pattern in config.Exclude)
            if (FileSystemName.MatchesSimpleExpression(pattern, name, OperatingSystem.IsWindows()))
                return false;
        return true;
    }

    public bool IsLink(string relative)
    {
        var path = Root;
        foreach (var part in relative.Split('/'))
        {
            path = Path.Join(path, part);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return true;
        }
        return false;
    }
}
