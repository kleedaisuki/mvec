using System.Diagnostics;

namespace Mvec;

internal sealed class Indexer : IDisposable
{
    private const int GroupSize = 16;
    private readonly Project project;
    private readonly IndexConfig config;
    private readonly Store store;
    private readonly Embeddings embeddings;
    private readonly FileSystemWatcher watcher;
    private readonly string recipe;
    private readonly Lock gate = new();
    private readonly TimeSpan reconcileInterval;
    private HashSet<string> pending = new(StringComparer.Ordinal);
    private Task<string?> refresh = Task.FromResult<string?>(null);
    private bool scheduled;
    private bool needsScan = true;
    private bool scanning;
    private long? lastScan;
    private bool busy;
    private volatile string? error;

    public Indexer(Project project, IndexConfig config, Store store, Embeddings embeddings)
    {
        this.project = project;
        this.config = config;
        this.store = store;
        this.embeddings = embeddings;
        recipe = FormattableString.Invariant($"line-v1/{config.ChunkChars}");
        reconcileInterval = TimeSpan.FromSeconds(config.ReconcileSeconds);
        watcher = new(project.Root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watcher.Created += (_, e) => Signal(e.FullPath);
        watcher.Changed += (_, e) => Signal(e.FullPath);
        watcher.Deleted += (_, e) => Signal(e.FullPath);
        watcher.Renamed += (_, e) =>
        {
            if (OperatingSystem.IsWindows() && Project.PathComparer.Equals(e.FullPath, e.OldFullPath))
                Scan();
            else
            {
                Signal(e.FullPath);
                Signal(e.OldFullPath);
            }
        };
        watcher.Error += (_, e) =>
        {
            Report("watcher", e.GetException());
            Scan();
        };
        watcher.EnableRaisingEvents = true;
    }

    public DaemonStatus Status()
    {
        var s = store.Statistics();
        lock (gate)
            return new(s.Files, s.Chunks, s.Vectors, s.Mode, s.Vec1, lastScan.HasValue, busy, pending.Count, error);
    }

    public Task<string?> RefreshAsync(CancellationToken ct, bool train = true)
    {
        lock (gate)
        {
            if (!scheduled && (ScanDue() || pending.Count != 0))
            {
                // Requests share a queued pass until it takes ownership of the pending set.
                var previous = refresh;
                scheduled = true;
                refresh = Task.Run(() => RefreshAfterAsync(previous, train, ct), CancellationToken.None);
            }
            return refresh;
        }
    }

    public Task<string?> StopAsync(bool flush, CancellationToken ct)
    {
        watcher.EnableRaisingEvents = false;
        return flush ? RefreshAsync(ct, train: false) : refresh;
    }

    private void Signal(string fullPath)
    {
        var path = project.Relative(fullPath);
        if (path != "." && project.Includes(path, config))
            Queue(path);
    }

    private void Queue(string path)
    {
        lock (gate) pending.Add(path);
    }

    private void Scan()
    {
        lock (gate) needsScan = true;
    }

    private bool ScanDue() => needsScan ||
        (!scanning && lastScan is { } time && Stopwatch.GetElapsedTime(time) >= reconcileInterval);

    private async Task<string?> RefreshAfterAsync(Task<string?> previous, bool train, CancellationToken ct)
    {
        await previous;
        HashSet<string> paths;
        bool scan;
        lock (gate)
        {
            scheduled = false;
            scan = ScanDue();
            scanning = scan;
            needsScan = false;
            paths = pending;
            pending = new(StringComparer.Ordinal);
            busy = true;
            error = null;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            if (scan)
                await ReconcileAsync(ct);
            else
                await ProcessEventsAsync(paths, ct);
            ct.ThrowIfCancellationRequested();
            if (train)
                store.TrainIfReady();
            if (scan)
                lock (gate) lastScan = Stopwatch.GetTimestamp();
            return null;
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                needsScan |= scan;
                pending.UnionWith(paths);
            }
            return Report("indexing", ex);
        }
        finally
        {
            lock (gate)
            {
                scanning = false;
                busy = false;
            }
        }
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        var known = store.Paths().ToHashSet(StringComparer.Ordinal);
        var batch = new List<PendingFile>(GroupSize);
        var observed = OperatingSystem.IsWindows() ? new HashSet<string>(Project.PathComparer) : null;
        foreach (var path in Files(project.Root, ct))
        {
            known.Remove(path);
            observed?.Add(path);
            await StageAsync(path, batch, ct);
        }
        foreach (var path in known)
            await StageAsync(path, batch, ct, missing: observed?.Contains(path) == true || !project.Includes(path, config));
        await ApplyAsync(batch, ct);
    }

    private IEnumerable<string> Files(string directory, CancellationToken ct)
    {
        var dirs = new Stack<string>();
        dirs.Push(directory);
        while (dirs.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); }
            catch (DirectoryNotFoundException) { continue; }
            catch (UnauthorizedAccessException ex) { Report(project.Relative(dir), ex); continue; }
            foreach (var entry in entries)
            {
                var path = project.Relative(entry);
                if (!project.Includes(path, config))
                    continue;
                var attrs = Attributes(entry);
                if (attrs is null || (attrs & FileAttributes.ReparsePoint) != 0)
                    continue;
                if ((attrs & FileAttributes.Directory) != 0)
                    dirs.Push(entry);
                else
                    yield return path;
            }
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private async Task ProcessEventsAsync(HashSet<string> paths, CancellationToken ct)
    {
        var batch = new List<PendingFile>(GroupSize);
        foreach (var path in paths)
        {
            var absolute = project.Resolve(path);
            var attrs = Attributes(absolute);
            await StageAsync(path, batch, ct);
            if (attrs is { } present && (present & FileAttributes.Directory) == 0)
                continue;
            var descendants = IsDirectory(path, attrs) ? Files(absolute, ct) : store.Descendants(path);
            foreach (var descendant in descendants)
                await StageAsync(descendant, batch, ct);
        }
        await ApplyAsync(batch, ct);
    }

    private bool IsDirectory(string path, FileAttributes? attrs)
    {
        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
            return false;
        try { return !project.IsLink(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private async Task StageAsync(string path, List<PendingFile> batch, CancellationToken ct, bool missing = false)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var doc = missing ? null : Document.Read(project, path, config.MaxFileBytes);
            if (doc is not null && store.IsIndexed(doc, recipe))
                return;
            if (doc is null && !store.HasPath(path))
                return;
            batch.Add(new(path, doc, doc?.Chunks(config.ChunkChars).ToArray() ?? [], missing));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report(path, ex);
            Queue(path);
        }
        if (batch.Count == GroupSize)
            await ApplyAsync(batch, ct);
    }

    private async Task ApplyAsync(List<PendingFile> batch, CancellationToken ct)
    {
        foreach (var file in batch)
            if (file.Document is null)
                Commit(file, ct);
        var missing = batch.SelectMany(x => x.Chunks).DistinctBy(x => x.Hash).Where(x => !store.HasEmbedding(x.Hash));
        foreach (var chunks in missing.Chunk(embeddings.BatchSize))
        {
            var vectors = await embeddings.GetAsync(chunks.Select(x => x.Text).ToArray(), query: false, ct);
            store.SaveEmbeddings(chunks, vectors);
        }
        foreach (var file in batch)
            if (file.Document is not null)
                Commit(file, ct);
        batch.Clear();
    }

    private void Commit(PendingFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            // An embedding response belongs to its input snapshot, not necessarily the file now at this path.
            var current = file.Excluded ? null : Document.Read(project, file.Path, config.MaxFileBytes);
            if (current?.Hash != file.Document?.Hash)
                Queue(file.Path);
            else
                store.Replace(file.Path, recipe, file.Document, file.Chunks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report(file.Path, ex);
            Queue(file.Path);
        }
    }

    private string Report(string context, Exception ex)
    {
        var message = $"{context}: {ex.Message}";
        error = message;
        try { Console.Error.WriteLine($"mvec: {message}"); }
        catch (IOException) { }
        return message;
    }

    public void Dispose() => watcher.Dispose();

    private sealed record PendingFile(string Path, Document? Document, Chunk[] Chunks, bool Excluded);
}
