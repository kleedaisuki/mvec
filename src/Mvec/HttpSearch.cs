using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Mvec;

internal static class HttpSearch
{
    internal sealed record Binding(IPEndPoint Endpoint, byte[]? Token);

    public static Binding? ReadBinding(HttpConfig config)
    {
        if (config.Listen is not { } address)
            return null;
        const string localhost = "localhost:";
        if (address.StartsWith(localhost, StringComparison.OrdinalIgnoreCase))
            address = "127.0.0.1:" + address[localhost.Length..];
        if (!IPEndPoint.TryParse(address, out var endpoint) || endpoint.Port == 0)
            throw new InvalidDataException("[http].listen must be an IP and port, such as 127.0.0.1:8765 or [::1]:8765.");
        return new(endpoint, GetToken(config.TokenEnv, endpoint.Address));
    }

    public static async Task<KestrelServer> StartAsync(Binding binding,
        Func<Request, TelemetryTrace?, CancellationToken, Task<Reply>> dispatch, IdleDeadline idle, CancellationToken stop)
    {
        // The daemon already owns configuration, signals and shutdown, so use Kestrel without a second host.
        var options = new KestrelServerOptions { AddServerHeader = false };
        options.Limits.MaxRequestBodySize = 128 * 1024;
        options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
        options.Listen(binding.Endpoint, listen => listen.Protocols = HttpProtocols.Http1);
        var logs = NullLoggerFactory.Instance;
        var transport = new SocketTransportFactory(Options.Create(new SocketTransportOptions()), logs);
        var server = new KestrelServer(Options.Create(options), transport, logs);
        try
        {
            await server.StartAsync(new Application(binding.Token, dispatch, idle, stop), stop);
            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public static async Task DrainAsync(KestrelServer server, CancellationToken accepting, CancellationToken requests)
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan, accepting); }
        catch (OperationCanceledException) when (accepting.IsCancellationRequested) { }
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(requests);
        drain.CancelAfter(TimeSpan.FromSeconds(30));
        await server.StopAsync(drain.Token);
    }

    private static byte[]? GetToken(string? variable, IPAddress address)
    {
        if (variable is null)
        {
            if (!Loopback(address))
                throw new InvalidDataException("[http].token_env is required for a non-loopback HTTP listener.");
            return null;
        }
        if (string.IsNullOrWhiteSpace(variable) || variable.Contains('='))
            throw new InvalidDataException("[http].token_env must name an environment variable.");
        var secret = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(secret) || !secret.All(static c => c is > ' ' and <= '~'))
            throw new InvalidDataException($"[http].token_env variable {variable} must contain a non-empty ASCII token without whitespace.");
        return Encoding.ASCII.GetBytes(secret);
    }

    private static bool Loopback(IPAddress address) => IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static bool LocalHost(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host.Trim('[', ']'), out var address) && Loopback(address);

    private static bool Authorized(IHeaderDictionary headers, byte[] token) =>
        headers.Authorization.Count == 1
        && AuthenticationHeaderValue.TryParse(headers.Authorization[0], out var header)
        && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
        && header.Parameter is { } parameter
        && CryptographicOperations.FixedTimeEquals(token, Encoding.UTF8.GetBytes(parameter));

    private sealed class Application(byte[]? token, Func<Request, TelemetryTrace?, CancellationToken, Task<Reply>> dispatch,
        IdleDeadline idle, CancellationToken stop) : IHttpApplication<IFeatureCollection>
    {
        public IFeatureCollection CreateContext(IFeatureCollection features) => features;
        public void DisposeContext(IFeatureCollection context, Exception? exception) { }

        public async Task ProcessRequestAsync(IFeatureCollection context)
        {
            idle.Enter();
            var connection = context.Get<IHttpRequestLifetimeFeature>()!;
            var disconnected = connection.RequestAborted;
            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, disconnected);
                var ct = lifetime.Token;
                var request = context.Get<IHttpRequestFeature>()!;
                var response = new Response(context.Get<IHttpResponseFeature>()!,
                    context.Get<IHttpResponseBodyFeature>()!.Stream);

                if (token is not null && !Authorized(request.Headers, token))
                {
                    response.Headers.WWWAuthenticate = "Bearer";
                    await response.ErrorAsync(401, "unauthorized", "Supply the configured Bearer token.", ct);
                    return;
                }
                if (token is null && !LocalHost(new HostString(request.Headers.Host.ToString()).Host))
                {
                    await response.ErrorAsync(400, "invalid_host", "Use a loopback Host or configure a Bearer token.", ct);
                    return;
                }

                switch (request.Path)
                {
                    case "/status" when HttpMethods.IsGet(request.Method):
                        await DispatchAsync(response, new("status"), ct);
                        break;
                    case "/status":
                        await MethodAsync(response, HttpMethods.Get, ct);
                        break;
                    case "/search" when HttpMethods.IsPost(request.Method):
                        await SearchAsync(request, response, ct);
                        break;
                    case "/search":
                        await MethodAsync(response, HttpMethods.Post, ct);
                        break;
                    default:
                        await response.ErrorAsync(404, "not_found", "Use GET /status or POST /search.", ct);
                        break;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested || disconnected.IsCancellationRequested)
            {
                if (!disconnected.IsCancellationRequested)
                    connection.Abort();
            }
            finally { idle.Leave(); }
        }

        private async Task SearchAsync(IHttpRequestFeature request, Response response, CancellationToken ct)
        {
            if (!MediaTypeHeaderValue.TryParse(request.Headers.ContentType.ToString(), out var contentType)
                || contentType.MediaType is not { } mediaType
                || !mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
                || !(mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                    || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
            {
                await response.ErrorAsync(415, "invalid_content_type", "Send an application/json search request.", ct);
                return;
            }

            HttpSearchInput input;
            try
            {
                input = await JsonSerializer.DeserializeAsync(request.Body, HttpWire.Default.HttpSearchInput, ct)
                    ?? throw new JsonException("Expected a search request object.");
            }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (ex.StatusCode == 413)
            {
                await response.ErrorAsync(413, "request_too_large", "Search requests are limited to 128 KiB.", ct);
                return;
            }
            catch (JsonException)
            {
                await response.ErrorAsync(400, "invalid_json", "Expected a JSON search object.", ct);
                return;
            }

            await DispatchAsync(response, new(Request.SearchMethod(input.Paths), input.Query, input.TopK, input.Mode,
                LocationsOnly: input.LocationsOnly, Consistency: input.Consistency, Paths: input.Paths), ct);
        }

        private async Task DispatchAsync(Response response, Request request, CancellationToken ct)
        {
            using var trace = TelemetryTrace.Start("daemon", request.Method, "http");
            var reply = await dispatch(request, trace, ct);
            var started = trace?.Stamp() ?? 0;
            try
            {
                var status = reply.Error?.Code switch
                {
                    null => 200,
                    "invalid_request" => 400,
                    "not_found" => 404,
                    "embedding_failed" => 502,
                    Ipc.Reloading or DaemonControl.Stopping => 503,
                    "timeout" => 504,
                    _ => 500
                };
                await response.WriteAsync(status, reply, ct);
                trace?.Complete(reply);
            }
            finally { trace?.Phase("response_write", started); }
        }

        private static Task MethodAsync(Response response, string method, CancellationToken ct)
        {
            response.Headers.Allow = method;
            return response.ErrorAsync(405, "method_not_allowed", $"Use {method} for this endpoint.", ct);
        }
    }

    private readonly record struct Response(IHttpResponseFeature Feature, Stream Body)
    {
        public IHeaderDictionary Headers => Feature.Headers;

        public Task ErrorAsync(int status, string code, string message, CancellationToken ct) =>
            WriteAsync(status, Reply.Fail(code, message), ct);

        public Task WriteAsync(int status, Reply reply, CancellationToken ct)
        {
            Feature.StatusCode = status;
            Headers.ContentType = "application/json; charset=utf-8";
            Headers.CacheControl = "no-store";
            return JsonSerializer.SerializeAsync(Body, reply, Wire.Default.Reply, ct);
        }
    }
}

internal sealed record HttpSearchInput(string? Query, int? TopK, string? Mode, bool? LocationsOnly, string? Consistency,
    string[]? Paths);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(HttpSearchInput))]
internal partial class HttpWire : JsonSerializerContext;
