using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mvec;

internal sealed class TelemetryTrace : IDisposable
{
    private static readonly string? DirectoryPath = Environment.GetEnvironmentVariable("MVEC_TELEMETRY_DIR");
    private static readonly Lock SinkGate = new();
    private static FileStream? sink;
    private static ArrayBufferWriter<byte>? output;
    private static bool sinkFailed;

    private readonly string kind;
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly Lock gate = new();
    private Dictionary<string, long>? phases;
    private Dictionary<string, long>? counts;
    private string outcome = "error";
    private bool disposed;

    public string? RequestId { get; }
    public string? RefreshId { get; set; }
    public string? Method { get; }
    public string? Client { get; }
    public string? QueryOrigin { get; set; }
    public string? SearchAlgorithm { get; set; }
    public string? StoragePolicy { get; set; }
    public int? StorageTier { get; set; }
    public static bool Enabled => !string.IsNullOrEmpty(DirectoryPath) && !Volatile.Read(ref sinkFailed);

    private TelemetryTrace(string kind, string? method, string? client, string? requestId)
    {
        this.kind = kind;
        Method = method;
        Client = client;
        RequestId = requestId ?? (kind is "client" or "daemon" ? NewId() : null);
        RefreshId = kind == "refresh" ? NewId() : null;
    }

    public static TelemetryTrace? Start(string kind, string? method = null, string? client = null, string? requestId = null)
        => Enabled ? new(kind, MethodName(method), ClientName(client), ValidId(requestId)) : null;

    public static string? ValidId(string? value) => value is { Length: 32 } && Guid.TryParseExact(value, "N", out _)
        ? value.ToLowerInvariant() : null;
    public static string? ClientName(string? value) => value is "cli" or "mcp" or "ipc" or "http" ? value : null;

    private static string NewId() => Guid.NewGuid().ToString("N");
    private static string? MethodName(string? value) => value is "search" or "status" or "shutdown"
        or Request.Index or Request.ScopedSearch or DaemonControl.Info or DaemonControl.Stop or DaemonControl.Restart
        ? value : null;

    public long Stamp() => Stopwatch.GetTimestamp();

    public void Phase(string name, long from)
    {
        var duration = Microseconds(from);
        lock (gate)
        {
            if (disposed)
                return;
            phases ??= new(StringComparer.Ordinal);
            phases[name] = phases.GetValueOrDefault(name) + duration;
        }
    }

    public void Count(string name, long value)
    {
        lock (gate)
        {
            if (disposed)
                return;
            counts ??= new(StringComparer.Ordinal);
            counts[name] = counts.GetValueOrDefault(name) + value;
        }
    }

    public void Complete(string result = "ok") => outcome = result;

    public void Complete(Reply reply) => Complete(reply.Ok ? "ok" : reply.Error?.Code switch
    {
        "invalid_request" or "invalid_json" or "not_found" or "daemon_reloading" or DaemonControl.Stopping
            or "daemon_unavailable" or "indexing_failed"
            or "embedding_failed" or "timeout" or "operation_failed" or "unknown_method"
            => reply.Error.Code,
        _ => "request_failed"
    });

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
        }
        Write(new(1, kind, Environment.ProcessId, startedAt, RequestId, RefreshId, Method, Client, outcome,
            Microseconds(started), phases, counts, QueryOrigin, SearchAlgorithm, StoragePolicy, StorageTier));
    }

    private static long Microseconds(long from) => Stopwatch.GetElapsedTime(from).Ticks / 10;

    private static void Write(TelemetryEvent entry)
    {
        lock (SinkGate)
        {
            if (sinkFailed)
                return;
            try
            {
                sink ??= Open();
                var buffer = output ??= new(1024);
                buffer.Clear();
                using (var json = new Utf8JsonWriter(buffer))
                    JsonSerializer.Serialize(json, entry, TelemetryJson.Default.TelemetryEvent);
                buffer.GetSpan(1)[0] = (byte)'\n';
                buffer.Advance(1);
                sink.Write(buffer.WrittenSpan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Volatile.Write(ref sinkFailed, true);
                try { sink?.Dispose(); }
                catch (IOException) { }
                try { Console.Error.WriteLine("mvec: local telemetry sink is unavailable; tracing disabled for this process."); }
                catch (IOException) { }
            }
        }
    }

    private static FileStream Open()
    {
        if (!Path.IsPathFullyQualified(DirectoryPath!))
            throw new ArgumentException("Telemetry requires an absolute path.");
        var directory = DirectoryPath!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.Read | FileShare.Delete,
            BufferSize = 1
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Join(directory, $"mvec-{Environment.ProcessId}-{NewId()}.jsonl"), options);
    }
}

internal sealed record TelemetryEvent(
    int SchemaVersion,
    string Event,
    int Pid,
    DateTimeOffset StartedAt,
    string? RequestId,
    string? RefreshId,
    string? Method,
    string? Client,
    string Outcome,
    long DurationUs,
    Dictionary<string, long>? PhasesUs,
    Dictionary<string, long>? Counts,
    string? QueryOrigin,
    string? SearchAlgorithm,
    string? StoragePolicy,
    int? StorageTier);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TelemetryEvent))]
internal partial class TelemetryJson : JsonSerializerContext;
