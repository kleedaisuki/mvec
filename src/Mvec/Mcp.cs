using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Mvec;

internal static class Mcp
{
    private const string Version = "2025-11-25";
    private const int MaxToolCalls = 8;
    // The stdio transport requires one physical line per JSON-RPC response.
    private const string Tools = """{"tools":["""
        + """{"name":"mvec_search","description":"Find project files by semantic relevance.","inputSchema":{"type":"object","properties":{"query":{"type":"string"},"top_k":{"type":"integer","minimum":1,"maximum":100},"mode":{"enum":["exact","ann","hnsw","auto"],"description":"Choose the retrieval algorithm or let mvec plan it."},"consistency":{"enum":["fresh","snapshot","auto"],"description":"Fresh waits for pending indexing; snapshot reads committed data without waiting after initialization; auto selects the storage policy at runtime."},"paths":{"type":"array","items":{"type":"string"},"description":"Return paths matching any project-relative literal file, subtree, or regex. Prefix with path: or re: to force interpretation."}},"required":["query"]}},"""
        + """{"name":"mvec_status","description":"Get the project indexing status.","inputSchema":{"type":"object","properties":{}}}]}""";

    public static async Task RunAsync(Project project, bool compact, CancellationToken ct)
    {
        var pending = new List<Task>(MaxToolCalls);
        while (await Console.In.ReadLineAsync(ct) is { } line)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { Write(default, "error", Error(-32700, "Parse error")); continue; }

            using (doc)
            {
                var message = doc.RootElement;
                if (!TryProperty(message, "method", out var method) || method.ValueKind != JsonValueKind.String
                    || !TryProperty(message, "jsonrpc", out var jsonrpc) || jsonrpc.ValueKind != JsonValueKind.String
                    || jsonrpc.GetString() != "2.0")
                {
                    Write(default, "error", Error(-32600, "Invalid request"));
                    continue;
                }
                if (!message.TryGetProperty("id", out var id))
                    continue;
                TryProperty(message, "params", out var parameters);
                var name = method.GetString();
                if (name == "tools/call")
                {
                    pending.RemoveAll(static task => task.IsCompletedSuccessfully);
                    if (pending.Count == MaxToolCalls)
                    {
                        var completed = await Task.WhenAny(pending);
                        await completed;
                        pending.Remove(completed);
                    }
                    var args = parameters.ValueKind == JsonValueKind.Undefined ? default : parameters.Clone();
                    pending.Add(ReplyToToolAsync(project, id.Clone(), args, compact, ct));
                    continue;
                }

                try
                {
                    var result = name switch
                    {
                        "initialize" => Initialize(parameters),
                        "ping" => "{}",
                        "tools/list" => Tools,
                        _ => null
                    };
                    if (result is null)
                        Write(id, "error", Error(-32601, "Method not found"));
                    else
                        Write(id, "result", result);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
                {
                    Write(id, "error", Error(-32602, "Invalid params"));
                }
            }
        }
        await Task.WhenAll(pending);
    }

    private static async Task ReplyToToolAsync(Project project, JsonElement id, JsonElement parameters,
        bool compact, CancellationToken ct)
    {
        try { await CallAsync(project, id, parameters, compact, ct); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            Write(id, "error", Error(-32602, "Invalid params"));
        }
    }

    private static string Initialize(JsonElement parameters)
    {
        var offered = TryProperty(parameters, "protocolVersion", out var version) ? version.GetString() : null;
        var selected = offered is "2024-11-05" or "2025-03-26" or "2025-06-18" ? offered : Version;
        return $$$"""{"protocolVersion":"{{{selected}}}","capabilities":{"tools":{}},"serverInfo":{"name":"mvec","version":"{{{BuildInfo.Version}}}"}}""";
    }

    private static async Task CallAsync(Project project, JsonElement id, JsonElement parameters, bool compact, CancellationToken ct)
    {
        if (!TryProperty(parameters, "name", out var tool) || tool.ValueKind != JsonValueKind.String)
            throw new ArgumentException("Expected a tool name.");
        var name = tool.GetString();
        TryProperty(parameters, "arguments", out var args);
        var method = name switch
        {
            "mvec_search" => "search",
            "mvec_status" => "status",
            _ => throw new ArgumentException("Unknown tool.")
        };

        var request = args.ValueKind == JsonValueKind.Undefined
            ? new Request(method)
            : args.Deserialize(Wire.Default.Request) ?? throw new JsonException();
        request = request with
        {
            Method = method == "search" ? Request.SearchMethod(request.Paths) : method,
            LocationsOnly = compact && method == "search" ? true : null,
            RequestId = null,
            Client = null
        };
        using var trace = TelemetryTrace.Start("client", request.Method, "mcp");
        Reply response;
        try { response = await Ipc.CallAsync(project, request, ct, trace); }
        catch (IOException ex) { response = Reply.Fail("daemon_unavailable", ex.Message); }
        var rendering = trace?.Stamp() ?? 0;
        var text = FormatContent(method, response, compact);
        var content = MakeJson(writer =>
        {
            writer.WriteStartObject();
            if (!response.Ok)
                writer.WriteBoolean("isError", true);
            writer.WriteStartArray("content");
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", text);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
        Write(id, "result", content);
        trace?.Phase("render", rendering);
        trace?.Complete(response);
    }

    private static string FormatContent(string method, Reply response, bool compact)
    {
        if (!response.Ok)
            return $"{response.Error!.Code}: {response.Error.Message}";
        if (!compact)
            return response.Result!.Value.GetRawText();
        using var content = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        new Output(content, compact: true, color: false).Write(method, response);
        return content.ToString().TrimEnd('\n');
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement property)
    {
        property = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out property);
    }

    private static string Error(int code, string message) => MakeJson(writer =>
    {
        writer.WriteStartObject();
        writer.WriteNumber("code", code);
        writer.WriteString("message", message);
        writer.WriteEndObject();
    });

    private static void Write(JsonElement id, string key, string value) => Console.WriteLine(MakeJson(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WritePropertyName("id");
        if (id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            id.WriteTo(writer);
        else
            writer.WriteNullValue();
        writer.WritePropertyName(key);
        writer.WriteRawValue(value);
        writer.WriteEndObject();
    }));

    private static string MakeJson(Action<Utf8JsonWriter> emit)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        emit(writer);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
