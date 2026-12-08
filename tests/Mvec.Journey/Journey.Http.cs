using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Mvec;

internal sealed partial class Journey
{
    private async Task TestHttpDaemonAsync(string root)
    {
        await CheckResidentAsync(Path.Join(root, "resident"));
        await CheckHttpIdleAsync(Path.Join(root, "idle"));
    }

    private async Task CheckResidentAsync(string root)
    {
        const string key = "MVEC_JOURNEY_HTTP_TOKEN";
        const string token = "local-http-test-token";
        const string source = "The HTTP endpoint searches the same committed index as IPC.";
        var old = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, token);
        try
        {
            var port = await InitHttpAsync(root, 0, key);
            Write(root, "web.md", source);
            Write(root, "other.md", "An unrelated document is another ranking candidate.");
            var project = new Project(root);
            var config = File.ReadAllText(project.ConfigPath);
            File.WriteAllText(project.ConfigPath, config.Replace("[search]", "[search]\ntop_k = 1", StringComparison.Ordinal));
            var process = Start(root, "__daemon", root);
            await using var daemon = new DaemonProcess(process);
            using var client = CreateWebClient(port);
            using var unauthenticated = await WaitHttpAsync(client, process);
            Check(unauthenticated.StatusCode == HttpStatusCode.Unauthorized
                && unauthenticated.Headers.WwwAuthenticate.Any(h => h.Scheme == "Bearer"),
                "HTTP bearer authentication rejects missing credentials");

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var status = await client.GetAsync("/status");
            Check(status.StatusCode == HttpStatusCode.OK && !Complete(Result(await status.Content.ReadAsStringAsync())),
                "HTTP status leaves startup reconciliation pending");
            await Task.Delay(TimeSpan.FromMilliseconds(1600));
            Check(!process.HasExited, "idle_seconds=0 keeps a background daemon resident");
            using var search = await client.PostAsJsonAsync("/search", new { query = source, consistency = "snapshot" });
            Check(search.IsSuccessStatusCode, "HTTP accepts a JSON search without an IPC method or top_k");
            var web = Result(await search.Content.ReadAsStringAsync());
            Check(Hits(web).Length == 1 && ChunkAt(web, "web.md") == source,
                "HTTP initializes the same ranked index and uses the workspace top_k");
            var local = await SearchAsync(root, source, 1);
            Check(web.GetRawText() == local.GetRawText(), "HTTP and IPC return the same ranked result");

            using var location = await client.PostAsJsonAsync("/search", new { query = source, locations_only = true });
            Check(location.IsSuccessStatusCode && ChunkAt(Result(await location.Content.ReadAsStringAsync()), "web.md") == "",
                "HTTP can return ranked locations without fetching chunk text");
            using var malformed = await client.PostAsync("/search", new StringContent("{", Encoding.UTF8, "application/json"));
            Check(malformed.StatusCode == HttpStatusCode.BadRequest
                && Text(Parse(await malformed.Content.ReadAsStringAsync()).GetProperty("error"), "code") == "invalid_json",
                "HTTP malformed JSON is a client error with the normal error envelope");
            using var wrongVerb = await client.GetAsync("/search");
            Check(wrongVerb.StatusCode == HttpStatusCode.MethodNotAllowed && wrongVerb.Content.Headers.Allow.Contains("POST"),
                "HTTP documents the allowed search verb");
            using var largeRequest = new HttpRequestMessage(HttpMethod.Post, "/search")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { query = new string('x', 132 * 1024) }),
                    Encoding.UTF8, "application/json")
            };
            largeRequest.Headers.ExpectContinue = true;
            using var tooLarge = await client.SendAsync(largeRequest);
            Check(tooLarge.StatusCode == HttpStatusCode.RequestEntityTooLarge, "HTTP caps oversized JSON requests");
        }
        finally { Environment.SetEnvironmentVariable(key, old); }
    }

    private async Task CheckHttpIdleAsync(string root)
    {
        const string source = "HTTPACTIVE Hold this query when the HTTP idle deadline elapses.";
        var port = await InitHttpAsync(root, 1, null);
        Write(root, "active.md", source);
        var process = Start(root, "__daemon", root);
        await using var daemon = new DaemonProcess(process);
        using var client = CreateWebClient(port);
        using var status = await WaitHttpAsync(client, process);
        Check(status.IsSuccessStatusCode, "loopback HTTP supports unauthenticated local callers by default");

        await using var hold = Hold("HTTPACTIVE");
        var searching = client.PostAsJsonAsync("/search", new { query = source, top_k = 1 });
        await hold.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(1600));
        Check(!searching.IsCompleted && !process.HasExited, "an in-flight HTTP request keeps the shared daemon alive");
        hold.Release();
        using var response = await searching;
        Check(response.IsSuccessStatusCode && ChunkAt(Result(await response.Content.ReadAsStringAsync()), "active.md") == source,
            "HTTP completes indexing and ranking after the provider resumes");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(process.ExitCode == 0, "HTTP and IPC retire together after the configured idle interval");
    }

    private async Task<int> InitHttpAsync(string root, int idleSeconds, string? tokenVariable)
    {
        await InitAsync(root, "openrouter", "exact");
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        var config = new Project(root).ConfigPath;
        File.AppendAllText(config, FormattableString.Invariant($"""

            [daemon]
            idle_seconds = {idleSeconds}

            [http]
            listen = "127.0.0.1:{port}"

            """));
        if (tokenVariable is not null)
            File.AppendAllText(config, $"token_env = \"{tokenVariable}\"\n");
        return port;
    }

    private static HttpClient CreateWebClient(int port) => new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri(FormattableString.Invariant($"http://127.0.0.1:{port}")),
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static async Task<HttpResponseMessage> WaitHttpAsync(HttpClient client, Process daemon)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!daemon.HasExited)
        {
            try { return await client.GetAsync("/status", deadline.Token); }
            catch (HttpRequestException) when (!deadline.IsCancellationRequested)
            {
                await Task.Delay(20, deadline.Token);
            }
        }
        throw new InvalidOperationException($"HTTP daemon exited with code {daemon.ExitCode}.");
    }

    private static JsonElement Result(string json)
    {
        var reply = Parse(json);
        Check(reply.GetProperty("ok").GetBoolean(), $"HTTP search envelope: {json}");
        return reply.GetProperty("result");
    }
}
