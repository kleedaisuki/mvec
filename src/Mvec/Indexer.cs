using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.ExceptionServices;

namespace Mvec;

internal sealed class Indexer : IDisposable
{
    private const int CommitSize = 32;
    private static readonly EnumerationOptions ScanOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };
    private readonly Project project;
    private readonly IndexConfig config;
    private readonly Store store;
    private readonly Embeddings embeddings;
    private readonly FileSystemWatcher watcher;
    private readonly string recipe;
    private readonly string legacyRecipe;
    private readonly bool stableChunks;
    private readonly int groupSize;
    private readonly Lock gate = new();
    private readonly TimeSpan reconcileInterval;
    private HashSet<string> pending = new(StringComparer.Ordinal);
    private Task<string?> refresh = Task.FromResult<string?>(null);
    private string? refreshId;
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
        stableChunks = config.Chunking == "stable";
        legacyRecipe = FormattableString.Invariant($"line-v1/{config.ChunkChars}");
        recipe = stableChunks ? FormattableString.Invariant($"line-stable-v1/{config.ChunkChars}") : legacyRecipe;
        groupSize = Math.Clamp(embeddings.BatchSize * embeddings.DocumentParallelism, 64, 512);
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

    public Task<string?> RefreshAsync(CancellationToken ct, bool train = true, TelemetryTrace? request = null)
    {
        lock (gate)
        {
            if (!scheduled && (ScanDue() || pending.Count != 0))
            {
                // Requests share a queued pass until it takes ownership of the pending set.
                var previous = refresh;
                scheduled = true;
                var trace = TelemetryTrace.Start("refresh", train ? "search" : "shutdown", request?.Client, request?.RequestId);
                refreshId = trace?.RefreshId;
                var queued = trace?.Stamp() ?? 0;
                refresh = Task.Run(() => RefreshAfterAsync(previous, train, trace, queued, ct), CancellationToken.None);
            }
            if (request is not null && !refresh.IsCompleted)
                request.RefreshId = refreshId;
            return refresh;
        }
    }

    public Task<string?> StopAsync(bool flush, CancellationToken ct, TelemetryTrace? trace = null)
    {
        watcher.EnableRaisingEvents = false;
        return flush ? RefreshAsync(ct, train: false, request: trace) : refresh;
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

    private async Task<string?> RefreshAfterAsync(Task<string?> previous, bool train, TelemetryTrace? trace, long queued,
        CancellationToken ct)
    {
        using var telemetry = trace;
        await previous;
        trace?.Phase("queue", queued);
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
            trace?.Count("paths_queued", paths.Count);
            trace?.Count("reconcile_passes", scan ? 1 : 0);
            ct.ThrowIfCancellationRequested();
            var files = scan ? Reconcile(trace, ct) : ProcessEvents(paths, trace, ct);
            await ApplyAsync(files, trace, ct);
            ct.ThrowIfCancellationRequested();
            var started = trace?.Stamp() ?? 0;
            store.TrimEmbeddingCache();
            trace?.Phase("cache_trim", started);
            if (train)
            {
                started = trace?.Stamp() ?? 0;
                store.TrainIfReady();
                trace?.Phase("train_check", started);
            }
            if (scan)
                lock (gate) lastScan = Stopwatch.GetTimestamp();
            trace?.Complete();
            return null;
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                needsScan |= scan;
                pending.UnionWith(paths);
            }
            trace?.Complete(ct.IsCancellationRequested ? "cancelled" : "indexing_failed");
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

    private IEnumerable<PendingFile> Reconcile(TelemetryTrace? trace, CancellationToken ct)
    {
        var start = trace?.Stamp() ?? 0;
        var known = store.IndexedFiles();
        var canReuseLayout = stableChunks && known.Count > 0;
        trace?.Phase("index_snapshot", start);
        var observed = OperatingSystem.IsWindows() ? new HashSet<string>(Project.PathComparer) : null;
        foreach (var path in Files(project.Root, ct))
        {
            var indexed = known.Remove(path, out var version);
            observed?.Add(path);
            if (Stage(path, trace, ct, indexed, AcceptsRecipe(version.Recipe) ? version.Hash : null,
                reuseLayout: canReuseLayout && !indexed) is { } file)
                yield return file;
        }
        foreach (var (path, version) in known)
            if (Stage(path, trace, ct, indexed: true, AcceptsRecipe(version.Recipe) ? version.Hash : null,
                missing: observed?.Contains(path) == true || !project.Includes(path, config)) is { } file)
                yield return file;
    }

    private bool AcceptsRecipe(string? stored) => stored == recipe || (stableChunks && stored == legacyRecipe);

    private IEnumerable<string> Files(string directory, CancellationToken ct)
    {
        var dirs = new Stack<string>();
        dirs.Push(directory);
        while (dirs.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            using var entries = OpenDirectory(dir);
            while (entries is not null && ReadDirectory(entries, dir))
            {
                var (fullPath, isDirectory) = entries.Current;
                if (isDirectory)
                    dirs.Push(fullPath);
                else
                    yield return project.Relative(fullPath);
            }
        }
    }

    private IEnumerator<(string Path, bool IsDirectory)>? OpenDirectory(string directory)
    {
        try
        {
            return new FileSystemEnumerable<(string Path, bool IsDirectory)>(directory,
                static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory), ScanOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => Project.IncludesComponent(entry.FileName, config)
                    && (entry.Attributes & FileAttributes.ReparsePoint) == 0
            }.GetEnumerator();
        }
        catch (DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException ex) { Report(project.Relative(directory), ex); return null; }
    }

    private bool ReadDirectory(IEnumerator<(string Path, bool IsDirectory)> entries, string directory)
    {
        try { return entries.MoveNext(); }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException ex) { Report(project.Relative(directory), ex); return false; }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private IEnumerable<PendingFile> ProcessEvents(HashSet<string> paths, TelemetryTrace? trace, CancellationToken ct)
    {
        var visited = paths.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var path in paths)
        {
            var absolute = project.Resolve(path);
            var attrs = Attributes(absolute);
            if (visited?.Add(path) != false && Stage(path, trace, ct) is { } file)
                yield return file;
            if (attrs is { } present && (present & FileAttributes.Directory) == 0)
                continue;
            var descendants = IsDirectory(path, attrs) ? Files(absolute, ct) : store.Descendants(path);
            foreach (var descendant in descendants)
                if (visited?.Add(descendant) != false && Stage(descendant, trace, ct) is { } child)
                    yield return child;
        }
    }

    private bool IsDirectory(string path, FileAttributes? attrs)
    {
        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
            return false;
        try { return !project.IsLink(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private PendingFile? Stage(string path, TelemetryTrace? trace, CancellationToken ct,
        bool? indexed = null, string? indexedHash = null, bool missing = false, bool reuseLayout = false)
    {
        ct.ThrowIfCancellationRequested();
        trace?.Count("paths_examined", 1);
        var start = trace?.Stamp() ?? 0;
        try
        {
            if (indexed is null)
            {
                var previous = store.IndexedFile(path);
                indexed = previous.Hash is not null;
                indexedHash = AcceptsRecipe(previous.Recipe) ? previous.Hash : null;
                reuseLayout = stableChunks && !indexed.Value;
            }
            var unchanged = false;
            var doc = missing ? null : Document.Read(project, path, config.MaxFileBytes, indexedHash, out unchanged);
            if (unchanged || (doc is null && !indexed.Value))
                return null;
            return new(path, doc?.Hash, doc is null ? [] : ComputeChunks(doc, indexed.Value, reuseLayout), missing,
                doc?.Text.Length ?? 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report(path, ex);
            Queue(path);
            return null;
        }
        finally { trace?.Phase("stage", start); }
    }

    private Chunk[] ComputeChunks(Document doc, bool indexed, bool reuseLayout)
    {
        var size = config.ChunkChars;
        if (!stableChunks || (!indexed && !reuseLayout) || doc.Text.Length <= size)
            return doc.Chunks(size).ToArray();
        var matchingContent = reuseLayout ? doc.Hash : null;
        return doc.Chunks(size, store.FileChunks(doc.Path, recipe, legacyRecipe, matchingContent)).ToArray();
    }

    private IEnumerable<List<PendingFile>> Groups(IEnumerable<PendingFile> files)
    {
        var chars = 0;
        var group = new List<PendingFile>();
        foreach (var file in files)
        {
            group.Add(file);
            chars += file.TextChars;
            if (group.Count >= groupSize || chars >= 4 * 1024 * 1024)
            {
                yield return group;
                group = [];
                chars = 0;
            }
        }
        if (group.Count != 0)
            yield return group;
    }

    private async Task ApplyAsync(IEnumerable<PendingFile> files, TelemetryTrace? trace, CancellationToken ct)
    {
        using var groups = Groups(files).GetEnumerator();
        using var providerLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var current = StartNext();
        try
        {
            while (current is { } ready)
            {
                if (!ready.NeedsEmbedding)
                {
                    // A cached move can publish both paths while a shared vector stays live.
                    current = StartNext();
                    Commit(ready.Files, trace, ct);
                    continue;
                }
                Commit(ready.Files.Where(x => x.Hash is null), trace, ct);
                await SaveAsync(ready, trace, providerLifetime.Token);
                // The next group can now see these cached vectors. Its provider calls
                // make progress while the single writer publishes the previous group.
                current = StartNext();
                Commit(ready.Files.Where(x => x.Hash is not null), trace, ct);
            }
        }
        finally
        {
            if (current is { Active.Count: > 0 })
            {
                await providerLifetime.CancelAsync();
                await current.ObserveAsync();
            }
        }

        DownloadGroup? StartNext()
        {
            ct.ThrowIfCancellationRequested();
            if (!groups.MoveNext())
                return null;
            var groupFiles = groups.Current;
            var chunks = groupFiles.SelectMany(x => x.Chunks).DistinctBy(x => x.Hash);
            var missing = store.MissingChunks(chunks).Chunk(embeddings.BatchSize).ToArray();
            var group = new DownloadGroup(groupFiles, missing);
            FillRequests(group, trace, providerLifetime.Token);
            return group;
        }
    }

    private void FillRequests(DownloadGroup group, TelemetryTrace? trace, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && group.Active.Count < embeddings.DocumentParallelism &&
            group.TryTake(out var chunks))
            group.Active.Add(new(chunks, EmbedAsync(chunks, trace, ct)));
    }

    private async Task SaveAsync(DownloadGroup group, TelemetryTrace? trace, CancellationToken ct)
    {
        ExceptionDispatchInfo? failure = null;
        while (group.Active.Count > 0)
        {
            var completed = group.Active.Count == 1 ? group.Active[0].Result
                : await Task.WhenAny(group.Active.Select(x => x.Result));
            var index = group.Active.FindIndex(x => x.Result == completed);
            var chunks = group.Active[index].Chunks;
            group.Active.RemoveAt(index);
            byte[][] vectors;
            try { vectors = await completed; }
            catch (Exception ex)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
                continue;
            }
            if (failure is null)
                FillRequests(group, trace, ct);
            SaveEmbeddings(chunks, vectors, trace);
        }
        failure?.Throw();
        ct.ThrowIfCancellationRequested();
    }

    private async Task<byte[][]> EmbedAsync(Chunk[] chunks, TelemetryTrace? trace, CancellationToken ct)
    {
        var start = trace?.Stamp() ?? 0;
        try { return await embeddings.GetAsync(chunks.Select(x => x.Text).ToArray(), query: false, ct, provider: trace); }
        finally { trace?.Phase("document_embedding", start); }
    }

    private void SaveEmbeddings(Chunk[] chunks, byte[][] vectors, TelemetryTrace? trace)
    {
        var start = trace?.Stamp() ?? 0;
        try { store.SaveEmbeddings(chunks, vectors); }
        finally { trace?.Phase("index_write", start); }
    }

    private void Commit(IEnumerable<PendingFile> files, TelemetryTrace? trace, CancellationToken ct)
    {
        var rows = new List<(string Path, string? Hash, Chunk[] Chunks)>(CommitSize);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            // An embedding response belongs to its input snapshot, not necessarily the file now at this path.
            if (Matches(file, trace))
                rows.Add((file.Path, file.Hash, file.Chunks));
            if (rows.Count == CommitSize)
                Write();
        }
        if (rows.Count != 0)
            Write();

        void Write()
        {
            var start = trace?.Stamp() ?? 0;
            try { store.ReplaceFiles(recipe, rows, trace); }
            finally { trace?.Phase("index_write", start); }
            trace?.Count("file_commits", rows.Count);
            rows.Clear();
        }
    }

    private bool Matches(PendingFile file, TelemetryTrace? trace)
    {
        var start = trace?.Stamp() ?? 0;
        try
        {
            if (file.Excluded || Document.Matches(project, file.Path, config.MaxFileBytes, file.Hash))
                return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report(file.Path, ex);
        }
        finally { trace?.Phase("verify_file", start); }
        Queue(file.Path);
        return false;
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

    private sealed record PendingFile(string Path, string? Hash, Chunk[] Chunks, bool Excluded, int TextChars);

    private sealed record Download(Chunk[] Chunks, Task<byte[][]> Result);

    private sealed class DownloadGroup(List<PendingFile> files, Chunk[][] missing)
    {
        private int next;
        public readonly List<PendingFile> Files = files;
        public readonly List<Download> Active = [];
        public bool NeedsEmbedding => missing.Length != 0;

        public bool TryTake(out Chunk[] chunks)
        {
            if (next == missing.Length)
            {
                chunks = [];
                return false;
            }
            chunks = missing[next++];
            return true;
        }

        public async Task ObserveAsync()
        {
            // SQLite rejected the previous publication. Observe every prefetched
            // provider task before disposing the refresh trace and daemon state.
            try { await Task.WhenAll(Active.Select(x => x.Result)); }
            catch (Exception) { }
        }
    }
}
