using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Mvec;

internal static class Ipc
{
    internal const string Reloading = "daemon_reloading";

    public static async Task<Reply> CallAsync(Project project, Request request, CancellationToken ct, TelemetryTrace? trace = null)
    {
        if (trace is not null)
            request = request with { RequestId = trace.RequestId, Client = trace.Client };
        try
        {
            for (var retries = 0; ; retries++)
            {
                trace?.Count("ipc_attempts", 1);
                var reply = await ExchangeAsync(project, request, trace, ct);
                if (reply.Error?.Code == "unknown_method")
                    return request.Method switch
                    {
                        Request.ScopedSearch => Reply.Fail("unknown_method",
                            "The running daemon does not support path scopes. Restart it with the updated mvec."),
                        Request.Index => Reply.Fail("unknown_method",
                            "The running daemon does not support explicit indexing. Restart it with the updated mvec."),
                        _ => reply
                    };
                // Only retry an explicit rejection before dispatch, never a lost reply.
                if (reply.Error?.Code != Reloading || retries == 3)
                    return reply;
                var started = trace?.Stamp() ?? 0;
                try { await Task.Delay(40, ct); }
                finally { trace?.Phase("reload_delay", started); }
            }
        }
        catch (OperationCanceledException) { trace?.Complete("cancelled"); throw; }
        catch (IOException) { trace?.Complete("daemon_unavailable"); throw; }
    }

    private static async Task<Reply> ExchangeAsync(Project project, Request request, TelemetryTrace? trace, CancellationToken ct)
    {
        var started = trace?.Stamp() ?? 0;
        Stream connected;
        try { connected = await DaemonClient.ConnectAsync(project, ct); }
        finally { trace?.Phase("connect", started); }
        return await ExchangeAsync(connected, request, ct, trace);
    }

    internal static async Task<Reply> ExchangeAsync(Stream connected, Request request, CancellationToken ct,
        TelemetryTrace? trace = null)
    {
        await using var stream = connected;
        using var output = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var input = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var started = trace?.Stamp() ?? 0;
        try
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(request, Wire.Default.Request).AsMemory(), ct);
            var line = await input.ReadLineAsync(ct) ?? throw new IOException("Daemon disconnected without a reply.");
            return JsonSerializer.Deserialize(line, Wire.Default.Reply) ?? throw new IOException("Daemon sent an empty reply.");
        }
        finally { trace?.Phase("ipc_roundtrip", started); }
    }

    internal static async Task<Stream?> TryConnectAsync(Project project, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", project.Pipe, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { pipe.Connect(1); return pipe; }
            catch (TimeoutException) { pipe.Dispose(); return null; }
            catch { pipe.Dispose(); throw; }
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(project.Socket), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.ConnectionRefused)
        {
            socket.Dispose();
            return null;
        }
        catch (SocketException ex)
        {
            socket.Dispose();
            throw new IOException($"Cannot connect to {project.Socket}: {ex.Message}", ex);
        }
        catch { socket.Dispose(); throw; }
    }

    public static async Task ServeAsync(Project project, Func<Request, TelemetryTrace?, CancellationToken, Task<Reply>> dispatch,
        IdleDeadline idle, CancellationToken ct, CancellationToken accepting, Action<bool> acknowledgeStop)
    {
        var clients = new ConcurrentDictionary<Task, byte>();
        try
        {
            if (OperatingSystem.IsWindows())
                await AcceptPipesAsync();
            else
                await AcceptSocketsAsync();
        }
        catch (OperationCanceledException) when (accepting.IsCancellationRequested) { }
        finally { await Task.WhenAll(clients.Keys); }

        async Task AcceptPipesAsync()
        {
            while (!accepting.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(project.Pipe, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(accepting); }
                catch { pipe.Dispose(); throw; }
                Add(pipe);
            }
        }

        async Task AcceptSocketsAsync()
        {
            var endpoint = new UnixDomainSocketEndPoint(project.Socket);
            File.Delete(project.Socket);
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(endpoint);
            try
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(project.Socket, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                socket.Listen(128);
                while (!accepting.IsCancellationRequested)
                    Add(new NetworkStream(await socket.AcceptAsync(accepting), ownsSocket: true));
            }
            catch (OperationCanceledException) when (accepting.IsCancellationRequested) { }
            finally { File.Delete(project.Socket); }

            // Unlink before draining the backlog so clients already connected can finish.
            while (!ct.IsCancellationRequested && socket.Poll(0, SelectMode.SelectRead))
                Add(new NetworkStream(socket.Accept(), ownsSocket: true));
        }

        void Add(Stream stream)
        {
            idle.Enter();
            var handler = Task.Run(() => HandleAsync(stream, dispatch, idle, ct, acknowledgeStop));
            clients.TryAdd(handler, 0);
            _ = RemoveAsync(handler);
        }

        async Task RemoveAsync(Task task)
        {
            try { await task; }
            finally { clients.TryRemove(task, out _); }
        }
    }

    private static async Task HandleAsync(Stream stream, Func<Request, TelemetryTrace?, CancellationToken, Task<Reply>> dispatch,
        IdleDeadline idle, CancellationToken ct, Action<bool> acknowledgeStop)
    {
        var renewIdle = true;
        await using (stream)
        {
            try
            {
                using var input = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                using var output = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var line = await input.ReadLineAsync(deadline.Token);
                if (line is null)
                    return;
                Request request;
                try
                {
                    request = JsonSerializer.Deserialize(line, Wire.Default.Request)
                        ?? throw new JsonException("Expected a request object.");
                }
                catch (JsonException ex)
                {
                    var invalid = Reply.Fail("invalid_json", ex.Message);
                    await output.WriteLineAsync(JsonSerializer.Serialize(invalid, Wire.Default.Reply).AsMemory(), ct);
                    return;
                }
                renewIdle = request.Method != DaemonControl.Info;
                using var trace = TelemetryTrace.Start("daemon", request.Method, TelemetryTrace.ClientName(request.Client) ?? "ipc",
                    request.RequestId);
                try
                {
                    var reply = await dispatch(request, trace, ct);
                    var started = trace?.Stamp() ?? 0;
                    try { await output.WriteLineAsync(JsonSerializer.Serialize(reply, Wire.Default.Reply).AsMemory(), ct); }
                    finally { trace?.Phase("response_write", started); }
                    trace?.Complete(reply);
                    if (reply.Ok && request.Method is DaemonControl.Stop or DaemonControl.Restart)
                        acknowledgeStop(request.Method == DaemonControl.Restart);
                }
                catch (IOException) { trace?.Complete("transport_error"); }
                catch (OperationCanceledException) { trace?.Complete("cancelled"); }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            finally { idle.Leave(renewIdle); }
        }
    }
}
