using System.Text.Json;

namespace Mvec;

internal sealed record DaemonLifecycle(string State, int? Pid = null, bool? Background = null, bool AutoStart = true);

internal static class DaemonControl
{
    internal const string LaunchLock = "launch.lock";
    internal const string Info = "daemon_info";
    internal const string Stop = "daemon_stop";
    internal const string Restart = "daemon_restart";
    internal const string Stopping = "daemon_stopping";

    private const string HoldFile = "daemon.hold";
    private const string StopFile = "daemon.stopping";
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(25);

    public static async Task<DaemonLifecycle> StartAsync(Project project, CancellationToken ct)
    {
        if (!Directory.Exists(project.State))
            throw new IOException("No mvec project configuration. Run mvec init in the project first.");
        using var launch = await AcquireLaunchAsync(project, ct);
        return await StartLockedAsync(project, ct);
    }

    public static async Task<DaemonLifecycle> StopAsync(Project project, CancellationToken ct, bool hold = false)
    {
        if (!Directory.Exists(project.State))
        {
            if (hold)
                throw new IOException("No mvec project state. Run mvec init before setting an auto-start hold.");
            return new("stopped");
        }
        using var launch = await AcquireLaunchAsync(project, ct);
        if (hold)
            Touch(project, HoldFile);
        await StopLockedAsync(project, Stop, ct);
        return new("stopped", AutoStart: !IsHeld(project));
    }

    public static async Task<DaemonLifecycle> RestartAsync(Project project, CancellationToken ct)
    {
        if (!Directory.Exists(project.State))
            throw new IOException("No mvec project configuration. Run mvec init in the project first.");
        using var launch = await AcquireLaunchAsync(project, ct);
        await StopLockedAsync(project, Restart, ct);
        return await StartLockedAsync(project, ct);
    }

    public static async Task<DaemonLifecycle> StatusAsync(Project project, CancellationToken ct)
    {
        if (!Directory.Exists(project.State))
            return new("stopped");
        if (await ProbeAsync(project, Info, ct) is { } live)
            return Describe(live, project);
        if (!DaemonLock.IsHeld(project))
            return new(DaemonLock.IsHeld(project, LaunchLock) ? "starting" : "stopped", AutoStart: !IsHeld(project));
        return new(File.Exists(Path.Join(project.State, StopFile)) ? "stopping" : "starting", AutoStart: !IsHeld(project));
    }

    internal static async Task<FileStream> AcquireLaunchAsync(Project project, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (DaemonLock.TryAcquire(project, LaunchLock) is { } launch)
                    return launch;
                await Task.Delay(20, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"Timed out waiting for another daemon lifecycle operation for {project.Root}.");
        }
    }

    internal static bool IsHeld(Project project) => File.Exists(Path.Join(project.State, HoldFile));

    internal static IOException HeldError(Project project) =>
        new($"Automatic daemon start is held for {project.Root}. Run mvec daemon start or restart.");

    internal static void ClearHold(Project project) => File.Delete(Path.Join(project.State, HoldFile));
    internal static void MarkStopping(Project project) => Touch(project, StopFile);
    internal static void ClearStopping(Project project) => File.Delete(Path.Join(project.State, StopFile));

    private static void Touch(Project project, string name)
    {
        using var marker = new FileStream(Path.Join(project.State, name), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
    }

    private static async Task<DaemonLifecycle> StartLockedAsync(Project project, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                var connection = await DaemonClient.StartLockedAsync(project, deadline.Token);
                var info = await ProbeAsync(project, Info, deadline.Token, connection);
                if (info is not null && Describe(info, project) is { State: "running" } live)
                {
                    ClearHold(project);
                    return live with { AutoStart = true };
                }
                await Task.Delay(20, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"Timed out waiting for the daemon to become ready for {project.Root}. See {project.DaemonLog}.");
        }
    }

    private static async Task StopLockedAsync(Project project, string method, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(StopBudget);
        var acknowledged = false;
        try
        {
            while (DaemonLock.IsHeld(project))
            {
                if (!acknowledged && await ProbeAsync(project, method, deadline.Token) is { } reply)
                {
                    if (!reply.Ok && reply.Error?.Code != Ipc.Reloading)
                        throw new IOException(reply.Error?.Code == "unknown_method"
                            ? "The running daemon predates lifecycle control. Stop it through its service manager, "
                                + "foreground Ctrl+C, or SIGTERM to its verified process; then start with the upgraded mvec."
                            : reply.Error?.Message ?? "The daemon rejected the shutdown request.");
                    acknowledged = true;
                }
                await Task.Delay(20, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"Timed out waiting for the daemon to release the index for {project.Root}. See {project.DaemonLog}.");
        }
    }

    private static async Task<Reply?> ProbeAsync(Project project, string method, CancellationToken ct, Stream? connection = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ProbeBudget);
        try
        {
            var stream = connection ?? await Ipc.TryConnectAsync(project, deadline.Token);
            return stream is null ? null : await Ipc.ExchangeAsync(stream, new(method), deadline.Token);
        }
        catch (IOException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    private static DaemonLifecycle Describe(Reply reply, Project project)
    {
        var state = reply.Result is { } result ? result.Deserialize(Wire.Default.DaemonLifecycle) : null;
        return (state ?? new(reply.Error?.Code == Ipc.Reloading ? "stopping" : "running")) with { AutoStart = !IsHeld(project) };
    }
}
