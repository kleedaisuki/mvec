using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Mvec;

internal sealed record Request(string Method, string? Query = null, int? TopK = null, string? Mode = null,
    string? RequestId = null, string? Client = null,
    bool? LocationsOnly = null, string? Consistency = null, string[]? Paths = null)
{
    internal const string Index = "index";
    internal const string ScopedSearch = "search_scoped";

    public static string SearchMethod(string[]? paths) => paths is { Length: > 0 } ? ScopedSearch : "search";
}
internal sealed record Reply(bool Ok, JsonElement? Result = null, RpcError? Error = null)
{
    public static Reply From<T>(T value, JsonTypeInfo<T> type) => new(true, JsonSerializer.SerializeToElement(value, type));
    public static Reply Fail(string code, string message) => new(false, null, new(code, message));
}
internal sealed record RpcError(string Code, string Message);
internal sealed record SearchReply(string Mode, SearchHit[] Hits);
internal sealed record SearchHit(string Path, double Score, string Chunk, int StartOffset, int EndOffset, int StartLine, int EndLine);
internal sealed record DaemonStatus(long Files, long Chunks, long Vectors, string Mode, string Vec1, bool InitialScanComplete,
    bool Busy, int PendingPaths, string? LastError);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Reply))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(SearchReply))]
[JsonSerializable(typeof(DaemonStatus))]
[JsonSerializable(typeof(DaemonLifecycle))]
[JsonSerializable(typeof(VoyageRequest))]
[JsonSerializable(typeof(RouterRequest))]
[JsonSerializable(typeof(EmbeddingResponse))]
internal partial class Wire : JsonSerializerContext;
