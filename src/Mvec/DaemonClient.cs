using System.ComponentModel;
using System.Diagnostics;

namespace Mvec;

internal static class DaemonClient
{
    public static async Task<Stream> ConnectAsync(Project project, CancellationToken ct)
    {
        if (await Ipc.TryConnectAsync(project, ct) is { } running)
            return running;
        if (DaemonControl.IsHeld(project))
            throw DaemonControl.HeldError(project);
        RequireConfig(project);
        using var startup = StartupDeadline(ct);
        var delay = 2;
        try
        {
            while (true)
            {
                if (await Ipc.TryConnectAsync(project, startup.Token) is { } connected)
                    return connected;
                using var launch = DaemonLock.TryAcquire(project, DaemonControl.LaunchLock);
                if (launch is not null)
                    return await ConnectLockedAsync(project, explicitStart: false, startup.Token);
                await Task.Delay(delay, startup.Token);
                delay = Math.Min(40, delay * 2);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw StartupTimeout(project);
        }
    }

    // The caller holds launch.lock until the child owns the index and its listener is accepting.
    internal static async Task<Stream> StartLockedAsync(Project project, CancellationToken ct)
    {
        using var startup = StartupDeadline(ct);
        try { return await ConnectLockedAsync(project, explicitStart: true, startup.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw StartupTimeout(project); }
    }

    private static async Task<Stream> ConnectLockedAsync(Project project, bool explicitStart, CancellationToken ct)
    {
        Process? child = null;
        var ready = false;
        var delay = 2;
        try
        {
            while (true)
            {
                if (await Ipc.TryConnectAsync(project, ct) is { } connected)
                {
                    ready = true;
                    return connected;
                }
                if (!explicitStart && DaemonControl.IsHeld(project))
                    throw DaemonControl.HeldError(project);
                if (child is { HasExited: true, ExitCode: not 0 })
                {
                    var error = (await child.StandardError.ReadToEndAsync(ct)).Trim();
                    throw new IOException(error.Length == 0 ? $"mvec daemon exited with code {child.ExitCode}." : error);
                }
                if (child is { HasExited: true })
                {
                    child.Dispose();
                    child = null;
                }
                if (child is null && !DaemonLock.IsHeld(project))
                {
                    RequireConfig(project);
                    child = Start(project);
                    delay = 2;
                }
                await Task.Delay(delay, ct);
                delay = Math.Min(40, delay * 2);
            }
        }
        finally
        {
            if (child is not null)
            {
                using (child)
                    if (!ready && !child.HasExited)
                        await ReapUnpublishedChildAsync(project, child);
            }
        }
    }

    private static async Task ReapUnpublishedChildAsync(Project project, Process child)
    {
        // Only this launcher owns this exact subprocess; no PID from disk or a status reply is signaled.
        // If it has taken ownership, leave the daemon to normal lifecycle control.
        // Acquire the fence before killing so a usable endpoint cannot appear between the check and reap.
        for (var attempt = 0; attempt < 3 && !child.HasExited; attempt++)
        {
            using var fence = DaemonLock.TryAcquire(project);
            if (fence is null)
            {
                await Task.Delay(5);
                continue;
            }
            try { child.Kill(); }
            catch (InvalidOperationException) when (child.HasExited) { }
            await child.WaitForExitAsync();
            return;
        }
    }

    private static CancellationTokenSource StartupDeadline(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        return deadline;
    }

    private static IOException StartupTimeout(Project project) =>
        new($"Timed out connecting to the mvec daemon for {project.Root}. See {project.DaemonLog}.");

    private static void RequireConfig(Project project)
    {
        if (!File.Exists(project.ConfigPath))
            throw new IOException("No mvec project configuration. Run mvec init in the project first.");
    }

    private static Process Start(Project project)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory = project.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // Keep only the daemon's redirected streams, not the caller's pipes.
        if (OperatingSystem.IsWindows())
            info.InheritedHandles = [];
        if (string.Equals(Path.GetFileNameWithoutExtension(info.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Path.Join(AppContext.BaseDirectory, "mvec.dll"));
        info.ArgumentList.Add("__daemon");
        info.ArgumentList.Add(project.Root);
        try { return Process.Start(info) ?? throw new IOException("Could not launch the mvec daemon."); }
        catch (Win32Exception ex) { throw new IOException($"Could not start the mvec daemon: {ex.Message}", ex); }
    }
}

internal static class DaemonLock
{
    public static FileStream? TryAcquire(Project project, string name = "daemon.lock") =>
        TryOpen(ProjectPath(project, name), FileMode.OpenOrCreate);

    public static bool IsHeld(Project project, string name = "daemon.lock")
    {
        try
        {
            using var handle = TryOpen(ProjectPath(project, name), FileMode.Open);
            return handle is null;
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static string ProjectPath(Project project, string name) => Path.Join(project.State, name);

    private static FileStream? TryOpen(string path, FileMode mode)
    {
        try { return new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None, bufferSize: 1); }
        // FileStream reports the Win32 sharing violation or the native EWOULDBLOCK.
        catch (IOException ex) when (ex.HResult == (OperatingSystem.IsWindows() ? unchecked((int)0x80070020)
            : OperatingSystem.IsMacOS() ? 35 : 11))
        {
            return null;
        }
    }
}
