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
    private readonly string connection;
    private readonly SqliteConnection writer;
    private readonly object readGate = new();
    private readonly SqliteConnection reader;
    private readonly SearchConfig search;

    public Store(Project project, Config config)
    {
        var databasePath = Path.Join(project.State, "index.db");
        var newDatabase = !File.Exists(databasePath);
        connection = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
            ForeignKeys = true
        }.ToString();
        search = config.Search;
        retiredCacheBytes = config.Index.RetiredCacheBytes;
        writer = Open();
        try
        {
            ConfigureVacuum(newDatabase);
            using var wal = Sql(writer, "PRAGMA journal_mode=WAL");
            if (!Equals(wal.ExecuteScalar(), "wal"))
                throw new InvalidOperationException("The index database requires SQLite WAL mode.");
            Initialize(config);
            reader = OpenQueryReader(overflow: false);
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private SqliteConnection Open(bool vectors = true)
    {
        var db = new SqliteConnection(connection);
        try
        {
            db.Open();
            if (vectors)
            {
                var name = OperatingSystem.IsWindows() ? "vec1.dll" : OperatingSystem.IsMacOS() ? "vec1.dylib" : "vec1.so";
                db.LoadExtension(Path.Join(AppContext.BaseDirectory, name));
            }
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

            CREATE TABLE IF NOT EXISTS summaries(
                profile TEXT NOT NULL, hash TEXT NOT NULL, source TEXT NOT NULL, summary TEXT NOT NULL,
                PRIMARY KEY(profile, hash)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS summary_paths(
                profile TEXT NOT NULL, path TEXT NOT NULL, hash TEXT NOT NULL,
                PRIMARY KEY(profile, path),
                FOREIGN KEY(profile, hash) REFERENCES summaries(profile, hash)
            ) WITHOUT ROWID;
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
        else if (search.Mode == "exact" && Meta(writer, "mode", tx) == "ann")
        {
            RebuildFlat(tx);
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

    public bool IsIndexed(Document doc, string recipe)
    {
        using var cmd = Sql(writer, "SELECT 1 FROM files WHERE path=$path AND hash=$hash AND recipe=$recipe",
            null, ("$path", doc.Path), ("$hash", doc.Hash), ("$recipe", recipe));
        return cmd.ExecuteScalar() is not null;
    }

    public bool HasPath(string path)
    {
        using var cmd = Sql(writer, "SELECT 1 FROM files WHERE path=$path", null, ("$path", path));
        return cmd.ExecuteScalar() is not null;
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

    public void ReplaceFiles(string recipe, IReadOnlyList<(string Path, string? Hash, Chunk[] Chunks)> files)
    {
        if (files.Count == 0)
            return;
        if (files.Count >= 4 && files.Sum(file => file.Chunks.Length) >= 16)
        {
            ReplaceFilesSet(recipe, files);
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
        CommitIndex(tx);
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
        Console.Error.WriteLine($"mvec: trained Vec1 ANN ({size} live vectors; {buckets} buckets, {sample} training vectors)");
    }

    private SearchReply SearchSnapshot(SqliteConnection db, byte[] vector, int k, string? requestedMode, bool includeText)
    {
        using var tx = db.BeginTransaction(deferred: true);
        var trained = Meta(db, "mode", tx) == "ann";
        var ann = trained && requestedMode != "exact";
        var mode = ann ? "ann" : "exact";
        var budget = ann ? k * search.Candidates : k;
        // The unquantized IVF index is exact when searched across all its buckets.
        var probe = ann && search.Probe < 1 ? search.Probe : MaxBuckets;
        using var cmd = Sql(db, includeText ? ReadHits : LocateHits, tx,
            ("$vector", vector), ("$opts", 0), ("$k", k));
        var hits = new List<SearchHit>(k);
        long? available = null;
        while (true)
        {
            cmd.Parameters[1].Value = trained
                ? FormattableString.Invariant($$"""{"K":{{budget}},"nprobe":{{probe}}}""")
                : budget;
            using var rows = cmd.ExecuteReader();
            hits.Clear();
            while (rows.Read())
                hits.Add(new(rows.GetString(0), Math.Clamp(1 - rows.GetDouble(6), -1, 1),
                    rows.GetString(1), rows.GetInt32(2), rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5)));

            if (hits.Count == k || ann || budget == MaxCandidates)
                return new(mode, hits.ToArray());
            rows.Close();
            if (available is null)
            {
                using var count = Sql(db, "SELECT count(*) FROM vectors", tx);
                available = (long)count.ExecuteScalar()!;
            }
            if (available <= budget)
                return new(mode, hits.ToArray());
            budget = (int)Math.Min(Math.Min(available.Value, budget * 2L), MaxCandidates);
        }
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

    public CachedSummary? FindSummary(string profile, string hash, string path)
    {
        lock (readGate)
        {
            using var cmd = Sql(reader, """
                SELECT hash, CASE WHEN hash<>$hash THEN source END, summary,
                    EXISTS(SELECT 1 FROM summary_paths WHERE path=$path AND profile=$profile AND hash=summaries.hash)
                FROM summaries
                WHERE profile=$profile AND hash IN ($hash, (SELECT hash FROM summary_paths WHERE profile=$profile AND path=$path))
                ORDER BY hash=$hash DESC LIMIT 1
                """, null, ("$profile", profile), ("$hash", hash), ("$path", path));
            using var rows = cmd.ExecuteReader();
            return rows.Read() ? new(rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1),
                rows.GetString(2), rows.GetBoolean(3)) : null;
        }
    }

    public void LinkSummary(string profile, string path, string hash)
    {
        using (var existing = Open(vectors: false))
        using (var cmd = Sql(existing, """
            INSERT INTO summary_paths(profile,path,hash) VALUES($profile,$path,$hash)
            ON CONFLICT(profile,path) DO UPDATE SET hash=excluded.hash WHERE hash<>excluded.hash
            """, null, ("$profile", profile), ("$path", path), ("$hash", hash)))
            cmd.ExecuteNonQuery();
    }

    public void SaveSummary(string profile, string path, SavedSummary summary)
    {
        using var db = Open(vectors: false);
        using var cmd = Sql(db, """
            INSERT OR IGNORE INTO summaries(profile,hash,source,summary) VALUES($profile,$hash,$source,$summary);
            INSERT INTO summary_paths(profile,path,hash) VALUES($profile,$path,$hash)
                ON CONFLICT(profile,path) DO UPDATE SET hash=excluded.hash;
            """, null, ("$profile", profile), ("$path", path), ("$hash", summary.Hash),
            ("$source", summary.Source), ("$summary", summary.Text));
        cmd.ExecuteNonQuery();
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
        DisposeQueryReaders();
        reader.Dispose();
        writer.Dispose();
    }
}

internal sealed record SavedSummary(string Hash, string Source, string Text);
internal sealed record CachedSummary(string Hash, string? PriorSource, string Text, bool AlreadyLinked);
