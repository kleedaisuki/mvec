using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    public IReadOnlyList<Chunk> FileChunks(string path, string recipe, string legacyRecipe, string? contentHash = null)
    {
        using var cmd = Sql(writer, """
            WITH source(path) AS MATERIALIZED (
                SELECT path FROM files WHERE path=$path AND recipe IN ($recipe,$legacy)
                UNION ALL
                SELECT f.path FROM files f WHERE $hash IS NOT NULL AND f.hash=$hash
                    AND f.recipe IN ($recipe,$legacy)
                    AND NOT EXISTS (SELECT 1 FROM files WHERE path=$path)
                LIMIT 1
            )
            SELECT e.hash,e.text,c.start_offset,c.end_offset,c.start_line,c.end_line
            FROM source f CROSS JOIN chunks c ON c.path=f.path
            CROSS JOIN embeddings e ON e.id=c.embedding
            ORDER BY c.start_offset
            """, null, ("$path", path), ("$recipe", recipe), ("$legacy", legacyRecipe),
            ("$hash", (object?)contentHash ?? DBNull.Value));
        using var rows = cmd.ExecuteReader();
        var result = new List<Chunk>();
        while (rows.Read())
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2), rows.GetInt32(3),
                rows.GetInt32(4), rows.GetInt32(5)));
        return result;
    }

    private void ReplaceFileDelta(string recipe, string path, string hash, Chunk[] chunks, TelemetryTrace? trace)
    {
        using var tx = writer.BeginTransaction();
        using var read = Sql(writer, """
            SELECT e.hash,c.embedding,c.start_offset,c.end_offset,c.start_line,c.end_line
            FROM chunks c CROSS JOIN embeddings e ON e.id=c.embedding
            WHERE c.path=$path ORDER BY c.start_offset
            """, tx, ("$path", path));
        var old = new List<IndexedChunk>();
        using (var rows = read.ExecuteReader())
            while (rows.Read())
                old.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt32(2), rows.GetInt32(3),
                    rows.GetInt32(4), rows.GetInt32(5)));

        using var file = Sql(writer, """
            INSERT INTO files(path,hash,recipe) VALUES($path,$hash,$recipe)
            ON CONFLICT(path) DO UPDATE SET hash=excluded.hash,recipe=excluded.recipe
            """, tx, ("$path", path), ("$hash", hash), ("$recipe", recipe));
        file.ExecuteNonQuery();

        using var drop = Sql(writer, "DELETE FROM chunks WHERE path=$path AND start_offset=$start",
            tx, ("$path", path), ("$start", 0));
        using var upsert = Sql(writer, """
            INSERT INTO chunks(path,embedding,start_offset,end_offset,start_line,end_line)
            SELECT $path,id,$start,$end,$first,$last FROM embeddings WHERE hash=$hash
            ON CONFLICT(path,start_offset) DO UPDATE SET embedding=excluded.embedding,end_offset=excluded.end_offset,
                start_line=excluded.start_line,end_line=excluded.end_line
            RETURNING embedding
            """, tx, ("$path", path), ("$start", 0), ("$end", 0), ("$first", 0), ("$last", 0), ("$hash", ""));
        using var locations = Sql(writer, """
            UPDATE chunks SET end_offset=$end,start_line=$first,end_line=$last
            WHERE path=$path AND start_offset=$start
            """, tx, ("$path", path), ("$start", 0), ("$end", 0), ("$first", 0), ("$last", 0));

        var previous = new HashSet<long>();
        var activated = new HashSet<long>();
        var prior = 0;
        var changes = 0;
        foreach (var chunk in chunks)
        {
            while (prior < old.Count && old[prior].StartOffset < chunk.StartOffset)
                Remove(old[prior++]);
            if (prior == old.Count || old[prior].StartOffset != chunk.StartOffset)
            {
                ApplyChunk(chunk);
                continue;
            }

            var existing = old[prior++];
            if (existing.Hash != chunk.Hash)
            {
                previous.Add(existing.Id);
                ApplyChunk(chunk);
                continue;
            }
            if (existing.HasSameLocation(chunk))
                continue;
            BindLocation(locations, chunk);
            locations.ExecuteNonQuery();
            changes++;
        }
        while (prior < old.Count)
            Remove(old[prior++]);

        ApplyDeltaMembership(tx, activated, previous, trace);
        CommitIndex(tx, activated, previous);
        historyDirty |= previous.Count != 0;
        trace?.Count("chunk_rows_inspected", old.Count);
        trace?.Count("chunk_rows_changed", changes);

        void ApplyChunk(Chunk chunk)
        {
            BindLocation(upsert, chunk);
            upsert.Parameters[5].Value = chunk.Hash;
            var id = (long?)upsert.ExecuteScalar()
                ?? throw new InvalidOperationException($"Missing cached embedding for {path}:{chunk.StartLine}.");
            activated.Add(id);
            changes++;
        }

        void Remove(IndexedChunk chunk)
        {
            drop.Parameters[1].Value = chunk.StartOffset;
            drop.ExecuteNonQuery();
            previous.Add(chunk.Id);
            changes++;
        }
    }

    private void ApplyDeltaMembership(SqliteTransaction tx, HashSet<long> activated, HashSet<long> previous,
        TelemetryTrace? trace)
    {
        if (activated.Count == 0 && previous.Count == 0)
            return;

        using var activate = Sql(writer, """
            INSERT INTO vectors(rowid,vector)
            SELECT id,vector FROM embeddings
            WHERE id=$id AND NOT EXISTS (SELECT 1 FROM vectors WHERE rowid=$id)
            """, tx, ("$id", 0L));
        foreach (var id in activated)
        {
            // A vector belonging to a replaced reference stays live until pruning.
            if (previous.Contains(id))
                continue;
            activate.Parameters[0].Value = id;
            var inserted = activate.ExecuteNonQuery();
            if (inserted > 0)
                trace?.Count("vector_rows_activated", inserted);
        }

        previous.ExceptWith(activated);
        using var prune = Sql(writer, """
            DELETE FROM vectors WHERE rowid=$id AND NOT EXISTS (SELECT 1 FROM chunks WHERE embedding=$id)
            """, tx, ("$id", 0L));
        foreach (var id in previous)
        {
            prune.Parameters[0].Value = id;
            var removed = prune.ExecuteNonQuery();
            if (removed > 0)
                trace?.Count("vector_rows_pruned", removed);
        }
        UpdateEmbeddingHistory(tx, activated, previous);
    }

    private static void BindLocation(SqliteCommand stmt, Chunk chunk)
    {
        stmt.Parameters[1].Value = chunk.StartOffset;
        stmt.Parameters[2].Value = chunk.EndOffset;
        stmt.Parameters[3].Value = chunk.StartLine;
        stmt.Parameters[4].Value = chunk.EndLine;
    }

    private readonly record struct IndexedChunk(string Hash, long Id, int StartOffset, int EndOffset, int StartLine, int EndLine)
    {
        public bool HasSameLocation(Chunk other) => EndOffset == other.EndOffset &&
            StartLine == other.StartLine && EndLine == other.EndLine;
    }
}
