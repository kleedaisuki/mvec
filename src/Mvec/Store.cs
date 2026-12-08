using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store : IDisposable
{
    private const int MaxBuckets = 128;
    private const int MaxCandidates = 33_554_432;
    private const string Flat = """{"index":"flat","distance":"cos"}""";
    private const string RankHits = """
        WITH nearest AS MATERIALIZED (
            SELECT rowid, distance AS d FROM vectors($vector,$opts)
        ),
        ranked AS (
            SELECT c.path,n.rowid,c.start_offset,c.end_offset,c.start_line,c.end_line,n.d,
                row_number() OVER (PARTITION BY c.path ORDER BY n.d,c.start_offset) AS rank
            FROM nearest n CROSS JOIN chunks c ON c.embedding=n.rowid
        )
        """;
    private const string LocateHits = RankHits + """

        SELECT path,'',start_offset,end_offset,start_line,end_line,d
        FROM ranked WHERE rank=1 ORDER BY d,path LIMIT $k
        """;
    private const string ReadHits = RankHits + """
        , hits AS MATERIALIZED (
            SELECT path,rowid,start_offset,end_offset,start_line,end_line,d
            FROM ranked WHERE rank=1 ORDER BY d,path LIMIT $k
        )
        SELECT h.path,e.text,h.start_offset,h.end_offset,h.start_line,h.end_line,h.d
        FROM hits h JOIN embeddings e ON e.id=h.rowid ORDER BY h.d,h.path
        """;
    private const string LocateAnnHits = RankHits + """

        SELECT path,'',start_offset,end_offset,start_line,end_line,d,(SELECT count(*) FROM nearest)
        FROM ranked WHERE rank=1 ORDER BY d,path LIMIT $k
        """;
    private const string ReadAnnHits = RankHits + """
        , hits AS MATERIALIZED (
            SELECT path,rowid,start_offset,end_offset,start_line,end_line,d
            FROM ranked WHERE rank=1 ORDER BY d,path LIMIT $k
        )
        SELECT h.path,e.text,h.start_offset,h.end_offset,h.start_line,h.end_line,h.d,(SELECT count(*) FROM nearest)
        FROM hits h JOIN embeddings e ON e.id=h.rowid ORDER BY h.d,h.path
        """;
    private readonly string connection;
    private readonly SqliteConnection writer;
    private readonly object readGate = new();
    private readonly SqliteConnection reader;
    private readonly SearchConfig search;
    private readonly int embeddingDimensions;

    public Store(Project project, Config config)
    {
        var databasePath = Path.Join(project.State, "index.db");
        hnswCheckpoint = Path.Join(project.State, "hnsw.graph");
        readerDatabasePath = databasePath;
        var newDatabase = !File.Exists(databasePath);
        connection = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
            ForeignKeys = true
        }.ToString();
        search = config.Search;
        embeddingDimensions = config.Embedding.Dimensions;
        retiredCacheBytes = config.Index.RetiredCacheBytes;
        writer = Open();
        var readers = search.ReaderParallelism == 0 ? Math.Min(4, Environment.ProcessorCount) : search.ReaderParallelism;
        fixedReaderLimit = readers;
        automaticReaderLimit = Math.Min(32, Environment.ProcessorCount);
        queryReaders = new SqliteConnection?[readers + automaticReaderLimit];
        querySlots = new SemaphoreSlim(readers);
        try
        {
            ConfigureVacuum(newDatabase);
            using var wal = Sql(writer, "PRAGMA journal_mode=WAL");
            if (!Equals(wal.ExecuteScalar(), "wal"))
                throw new InvalidOperationException("The index database requires SQLite WAL mode.");
            Initialize(config);
            var view = ReadRankView(writer);
            ivfAvailable = view.Trained;
            indexRevision = view.Revision;
            reader = OpenQueryReader(overflow: false);
        }
        catch
        {
            writer.Dispose();
            querySlots.Dispose();
            throw;
        }
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        try
        {
            db.Open();
            var name = OperatingSystem.IsWindows() ? "vec1.dll" : OperatingSystem.IsMacOS() ? "vec1.dylib" : "vec1.so";
            db.LoadExtension(Path.Join(AppContext.BaseDirectory, name));
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private void Initialize(Config config)
    {
        using var tx = writer.BeginTransaction();
        using var schema = Sql(writer, """
            CREATE TABLE IF NOT EXISTS metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS files(
                path TEXT PRIMARY KEY, hash TEXT NOT NULL, recipe TEXT NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS embeddings(
                id INTEGER PRIMARY KEY, hash TEXT NOT NULL UNIQUE, text TEXT NOT NULL, vector BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS chunks(
                path TEXT NOT NULL REFERENCES files(path) ON DELETE CASCADE,
                embedding INTEGER NOT NULL REFERENCES embeddings(id),
                start_offset INTEGER NOT NULL, end_offset INTEGER NOT NULL,
                start_line INTEGER NOT NULL, end_line INTEGER NOT NULL,
                PRIMARY KEY(path, start_offset)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS chunks_embedding ON chunks(embedding);
            CREATE VIRTUAL TABLE IF NOT EXISTS vectors USING vec1(vector);
            """, tx);
        schema.ExecuteNonQuery();
        var space = Meta(writer, "space", tx);
        if (space != config.Embedding.Space)
        {
            using var clear = Sql(writer, "DELETE FROM files; DELETE FROM vectors; DELETE FROM embeddings;", tx);
            clear.ExecuteNonQuery();
            RebuildFlat(tx);
            SetMeta("space", config.Embedding.Space, tx);
        }
        InitializeEmbeddingHistory(tx);
        tx.Commit();
    }

    private void RebuildFlat(SqliteTransaction tx)
    {
        using var rebuild = Sql(writer, "INSERT INTO vectors(cmd,arg) VALUES('rebuild',$flat)", tx, ("$flat", Flat));
        rebuild.ExecuteNonQuery();
        SetMeta("mode", "exact", tx);
    }

    public string[] Descendants(string path)
    {
        // The binary range contains exactly paths with this directory prefix.
        using var cmd = Sql(writer, "SELECT path FROM files WHERE path >= $start AND path < $end", null,
            ("$start", path + "/"), ("$end", path + "0"));
        return ReadPaths(cmd);
    }

    public Dictionary<string, (string Hash, string Recipe)> IndexedFiles()
    {
        using var cmd = Sql(writer, "SELECT path,hash,recipe FROM files");
        using var rows = cmd.ExecuteReader();
        var files = new Dictionary<string, (string Hash, string Recipe)>(StringComparer.Ordinal);
        while (rows.Read())
            files.Add(rows.GetString(0), (rows.GetString(1), rows.GetString(2)));
        return files;
    }

    private static string[] ReadPaths(SqliteCommand cmd)
    {
        using var rows = cmd.ExecuteReader();
        var paths = new List<string>();
        while (rows.Read())
            paths.Add(rows.GetString(0));
        return paths.ToArray();
    }

    public bool HasEmbedding(string hash)
    {
        using var cmd = Sql(writer, "SELECT id FROM embeddings WHERE hash=$hash", null, ("$hash", hash));
        return cmd.ExecuteScalar() is not null;
    }

    public void SaveEmbeddings(IReadOnlyList<Chunk> chunks, byte[][] vectors)
    {
        using var tx = writer.BeginTransaction();
        using var cmd = Sql(writer, "INSERT INTO embeddings(hash,text,vector) VALUES($hash,$text,$vector)", tx,
            ("$hash", ""), ("$text", ""), ("$vector", Array.Empty<byte>()));
        for (var i = 0; i < chunks.Count; i++)
        {
            cmd.Parameters[0].Value = chunks[i].Hash;
            cmd.Parameters[1].Value = chunks[i].Text;
            cmd.Parameters[2].Value = vectors[i];
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        historyDirty = true;
    }

    public void ReplaceFiles(string recipe, IReadOnlyList<(string Path, string? Hash, Chunk[] Chunks)> files, TelemetryTrace? trace = null)
    {
        if (files.Count == 0)
            return;
        if (files.Count >= 2 && files.Sum(static file => file.Chunks.Length) >= 16)
        {
            ReplaceFilesSet(recipe, files, trace);
            return;
        }
        if (files.Count == 1 && files[0] is var (deltaPath, deltaHash, deltaChunks) &&
            deltaHash is not null && deltaChunks.Length >= 4)
        {
            ReplaceFileDelta(recipe, deltaPath, deltaHash, deltaChunks, trace);
            return;
        }
        using var tx = writer.BeginTransaction();
        using var old = Sql(writer, "SELECT embedding FROM chunks WHERE path=$path", tx, ("$path", ""));
        using var remove = Sql(writer, "DELETE FROM files WHERE path=$path", tx, ("$path", ""));
        using var upsert = Sql(writer, """
            INSERT INTO files(path,hash,recipe) VALUES($path,$hash,$recipe)
            ON CONFLICT(path) DO UPDATE SET hash=excluded.hash, recipe=excluded.recipe;
            DELETE FROM chunks WHERE path=$path;
            """, tx, ("$path", ""), ("$hash", ""), ("$recipe", recipe));
        using var add = Sql(writer, """
            INSERT INTO chunks
            SELECT $path, id, $start, $end, $first, $last FROM embeddings WHERE hash=$hash
            RETURNING embedding;
            """, tx, ("$path", ""), ("$start", 0), ("$end", 0), ("$first", 0), ("$last", 0), ("$hash", ""));
        using var activate = Sql(writer, """
            INSERT INTO vectors(rowid,vector)
            SELECT id,vector FROM embeddings
            WHERE id=$id AND NOT EXISTS (SELECT 1 FROM vectors WHERE rowid=$id)
            """, tx, ("$id", 0L));
        using var prune = Sql(writer, """
            DELETE FROM vectors WHERE rowid=$id AND NOT EXISTS (SELECT 1 FROM chunks WHERE embedding=$id)
            """, tx, ("$id", 0L));

        var previous = new HashSet<long>();
        var activated = new HashSet<long>();
        foreach (var (path, hash, chunks) in files)
        {
            old.Parameters[0].Value = path;
            using (var rows = old.ExecuteReader())
                while (rows.Read())
                    previous.Add(rows.GetInt64(0));

            if (hash is null)
            {
                remove.Parameters[0].Value = path;
                remove.ExecuteNonQuery();
                continue;
            }

            upsert.Parameters[0].Value = path;
            upsert.Parameters[1].Value = hash;
            upsert.ExecuteNonQuery();
            add.Parameters[0].Value = path;
            foreach (var chunk in chunks)
            {
                add.Parameters[1].Value = chunk.StartOffset;
                add.Parameters[2].Value = chunk.EndOffset;
                add.Parameters[3].Value = chunk.StartLine;
                add.Parameters[4].Value = chunk.EndLine;
                add.Parameters[5].Value = chunk.Hash;
                var id = (long?)add.ExecuteScalar()
                    ?? throw new InvalidOperationException($"Missing cached embedding for {path}:{chunk.StartLine}.");
                if (!activated.Add(id))
                    continue;
                activate.Parameters[0].Value = id;
                activate.ExecuteNonQuery();
            }
        }

        foreach (var id in previous)
        {
            prune.Parameters[0].Value = id;
            prune.ExecuteNonQuery();
        }
        UpdateEmbeddingHistory(tx, activated, previous);
        CommitIndex(tx, activated, previous);
        historyDirty |= previous.Count != 0;
    }

    public void TrainIfReady()
    {
        if (search.Mode != "ann" || Meta(writer, "mode") == "ann")
            return;
        using var count = Sql(writer, "SELECT count(*) FROM vectors");
        var size = (long)count.ExecuteScalar()!;
        if (size < search.TrainMinVectors)
            return;

        var buckets = Math.Clamp((int)Math.Sqrt(size), 2, MaxBuckets);
        var sample = (int)Math.Min(size, 100L * buckets);
        var options = FormattableString.Invariant($$"""{"nbucket":{{buckets}},"distance":"cos","quantizer":"none"}""");
        using var tx = writer.BeginTransaction();
        using var train = Sql(writer, """
            WITH sample AS MATERIALIZED (
                SELECT rowid AS id FROM vectors ORDER BY random() LIMIT $sample
            )
            INSERT INTO vectors(cmd,arg)
            SELECT 'rebuild', vec1_train(e.vector,$options)
            FROM sample CROSS JOIN embeddings e ON e.id=sample.id
            """, tx, ("$options", options), ("$sample", sample));
        train.ExecuteNonQuery();
        SetMeta("mode", "ann", tx);
        CommitIndex(tx);
        PublishIvfLayout();
        Console.Error.WriteLine($"mvec: trained Vec1 ANN ({size} live vectors; {buckets} buckets, {sample} training vectors)");
    }

    private SearchReply SearchSnapshot(SqliteConnection db, byte[] vector, int k, SearchPlan plan, bool includeText,
        out long graphTicks, out RankFallback fallback, out long revision, TelemetryTrace? trace = null,
        bool measureGraph = false)
    {
        using var tx = db.BeginTransaction(deferred: true);
        return RankSnapshot(db, tx, null, vector, k, plan, includeText, out graphTicks, out fallback, out revision,
            trace, measureGraph);
    }

    private SearchReply RankSnapshot(SqliteConnection db, SqliteTransaction tx, RankView? view,
        byte[] vector, int k, SearchPlan plan, bool includeText, out long graphTicks, out RankFallback fallback,
        out long revision, TelemetryTrace? trace = null, bool measureGraph = false)
    {
        graphTicks = 0;
        fallback = RankFallback.None;
        if (plan.Algorithm == SearchAlgorithm.Hnsw)
        {
            fallback = RankFallback.Unavailable;
            var index = Volatile.Read(ref hnsw);
            SearchReply? graph = null;
            var leaseStarted = trace?.Stamp() ?? 0;
            var leased = index?.EnterRead() == true;
            trace?.Phase("hnsw_lease_wait", leaseStarted);
            if (leased)
            {
                try
                {
                    // Pin the graph before the first SQLite read anchors this WAL view.
                    view ??= ReadRankView(db, tx);
                    graph = TrySearchHnsw(index!, db, tx, view.Value.Revision, vector, k, includeText, plan.Effort,
                        ref leased, ref graphTicks, measureGraph, trace);
                }
                finally { if (leased) index!.ExitRead(); }
            }
            if (graph is not null)
            {
                trace?.Count("hnsw_ef", plan.Effort);
                if (graph.Hits.Length == k || !HasMoreFiles(db, tx, graph.Hits.Length))
                {
                    revision = view!.Value.Revision;
                    fallback = RankFallback.None;
                    return graph;
                }
                fallback = RankFallback.Underfilled;
            }
            trace?.Count(fallback == RankFallback.Unavailable ? "hnsw_unavailable" : "hnsw_fallback_exact", 1);
        }

        var state = view ?? ReadRankView(db, tx);
        revision = state.Revision;
        var trained = state.Trained;
        var ann = trained && plan.Algorithm == SearchAlgorithm.Ivf;
        if (plan.Algorithm == SearchAlgorithm.Ivf && !ann)
            fallback = RankFallback.Unavailable;
        var mode = ann ? "ann" : "exact";
        var budget = ann ? k * plan.Candidates : k;
        // The unquantized IVF index is exact when searched across all its buckets.
        var probe = ann && plan.Probe < 1 ? plan.Probe : MaxBuckets;
        var sql = ann ? (includeText ? ReadAnnHits : LocateAnnHits) : (includeText ? ReadHits : LocateHits);
        using var cmd = Sql(db, sql, tx,
            ("$vector", vector), ("$opts", 0), ("$k", k));
        var hits = new List<SearchHit>(k);
        long? available = null;
        var target = k;
        while (true)
        {
            trace?.Count("search_attempts", 1);
            if (ann)
            {
                trace?.Count("ivf_candidate_budget", budget);
                trace?.Count("ivf_probe_basis_points", probe >= 1 ? 10_000 : (long)(10_000 * probe));
            }
            cmd.Parameters[1].Value = trained
                ? FormattableString.Invariant($$"""{"K":{{budget}},"nprobe":{{probe}}}""")
                : budget;
            using var rows = cmd.ExecuteReader();
            hits.Clear();
            var nearest = 0;
            while (rows.Read())
            {
                hits.Add(new(rows.GetString(0), Math.Clamp(1 - rows.GetDouble(6), -1, 1),
                    rows.GetString(1), rows.GetInt32(2), rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5)));
                if (ann && nearest == 0)
                    nearest = rows.GetInt32(7);
            }

            if (hits.Count == target)
                return new(mode, hits.ToArray());
            rows.Close();
            if (available is null)
            {
                using var count = Sql(db, """
                    SELECT (SELECT count(*) FROM vectors),
                        (SELECT count(*) FROM (SELECT 1 FROM files LIMIT $k))
                    """, tx, ("$k", k));
                using var counts = count.ExecuteReader();
                counts.Read();
                available = Math.Min(counts.GetInt64(0), MaxCandidates);
                target = (int)Math.Min(target, counts.GetInt64(1));
                if (hits.Count >= target || available == 0)
                    return new(mode, hits.ToArray());
            }

            if (available > budget && (!ann || nearest == budget))
            {
                budget = (int)Math.Min(available.Value, budget * 2L);
                continue;
            }
            if (!ann || probe >= 1)
                return new(mode, hits.ToArray());
            // Exhausted the selected partitions; extra candidates from those same partitions cannot help.
            probe = probe < .5 ? 2 * probe : MaxBuckets;
        }
    }

    private static bool HasMoreFiles(SqliteConnection db, SqliteTransaction tx, int returned)
    {
        using var more = Sql(db, "SELECT EXISTS(SELECT 1 FROM files LIMIT 1 OFFSET $returned)", tx,
            ("$returned", returned));
        return (long)more.ExecuteScalar()! != 0;
    }

    public (long Files, long Chunks, long Vectors, string Mode, string Vec1) Statistics()
    {
        lock (readGate)
        {
            using var cmd = Sql(reader, """
                SELECT (SELECT count(*) FROM files), (SELECT count(*) FROM chunks),
                    (SELECT count(*) FROM vectors), (SELECT value FROM metadata WHERE key='mode'), vec1_info()
                """);
            using var rows = cmd.ExecuteReader();
            rows.Read();
            return (rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetString(3), rows.GetString(4));
        }
    }

    private static string? Meta(SqliteConnection db, string key, SqliteTransaction? tx = null)
    {
        using var cmd = Sql(db, "SELECT value FROM metadata WHERE key=$key", tx, ("$key", key));
        return cmd.ExecuteScalar() as string;
    }

    private void SetMeta(string key, string value, SqliteTransaction tx)
    {
        using var cmd = Sql(writer, "INSERT OR REPLACE INTO metadata VALUES($key,$value)", tx,
            ("$key", key), ("$value", value));
        cmd.ExecuteNonQuery();
    }

    private static SqliteCommand Sql(SqliteConnection db, string sql, SqliteTransaction? tx = null,
        params (string Name, object Value)[] parameters)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    public void Dispose()
    {
        StopAlgorithmMaintenance();
        Volatile.Read(ref hnsw)?.Dispose();
        DisposeQueryReaders();
        reader.Dispose();
        writer.Dispose();
    }
}
