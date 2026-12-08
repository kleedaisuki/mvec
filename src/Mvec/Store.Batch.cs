using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private bool batchReady;
    private bool batchPositionsReady;

    private void ReplaceFilesSet(string recipe, IReadOnlyList<(string Path, string? Hash, Chunk[] Chunks)> files,
        TelemetryTrace? trace)
    {
        if (!batchReady)
        {
            using var setup = Sql(writer, """
                CREATE TEMP TABLE IF NOT EXISTS mvec_files(path TEXT NOT NULL PRIMARY KEY, hash TEXT);
                CREATE TEMP TABLE IF NOT EXISTS mvec_input(path TEXT NOT NULL, hash TEXT NOT NULL,
                    start_offset INTEGER NOT NULL, end_offset INTEGER NOT NULL,
                    start_line INTEGER NOT NULL, end_line INTEGER NOT NULL);
                CREATE TEMP TABLE IF NOT EXISTS mvec_refs(path TEXT NOT NULL, embedding INTEGER NOT NULL,
                    start_offset INTEGER NOT NULL, end_offset INTEGER NOT NULL,
                    start_line INTEGER NOT NULL, end_line INTEGER NOT NULL);
                CREATE TEMP TABLE IF NOT EXISTS mvec_old(embedding INTEGER NOT NULL PRIMARY KEY);
                """);
            setup.ExecuteNonQuery();
            batchReady = true;
        }

        using var tx = writer.BeginTransaction();
        using var stage = Sql(writer, "INSERT INTO mvec_files VALUES($path,$hash)", tx,
            ("$path", ""), ("$hash", DBNull.Value));
        using var chunk = Sql(writer, "INSERT INTO mvec_input VALUES($path,$hash,$start,$end,$first,$last)", tx,
            ("$path", ""), ("$hash", ""), ("$start", 0), ("$end", 0), ("$first", 0), ("$last", 0));

        foreach (var (path, hash, chunks) in files)
        {
            stage.Parameters[0].Value = path;
            stage.Parameters[1].Value = (object?)hash ?? DBNull.Value;
            stage.ExecuteNonQuery();
            if (hash is null)
                continue;
            chunk.Parameters[0].Value = path;
            foreach (var item in chunks)
            {
                chunk.Parameters[1].Value = item.Hash;
                chunk.Parameters[2].Value = item.StartOffset;
                chunk.Parameters[3].Value = item.EndOffset;
                chunk.Parameters[4].Value = item.StartLine;
                chunk.Parameters[5].Value = item.EndLine;
                chunk.ExecuteNonQuery();
            }
        }

        var splice = CanSpliceBatch(tx);
        if (splice && !batchPositionsReady)
        {
            using var index = Sql(writer, "CREATE UNIQUE INDEX mvec_ref_position ON mvec_refs(path,start_offset)", tx);
            index.ExecuteNonQuery();
        }

        using var apply = Sql(writer, $$"""
            DELETE FROM mvec_refs;
            DELETE FROM mvec_old;

            INSERT INTO mvec_refs
            SELECT c.path,e.id,c.start_offset,c.end_offset,c.start_line,c.end_line
            FROM mvec_input c LEFT JOIN embeddings e ON e.hash=c.hash;

            INSERT INTO mvec_old
            SELECT DISTINCT c.embedding FROM mvec_files f CROSS JOIN chunks c ON c.path=f.path
            {{(splice ? ExistingReferenceChanged : "")}};

            -- Before replacing chunks, their ordinary SQLite index identifies active vectors.
            INSERT INTO vectors(rowid,vector)
            SELECT e.id,e.vector
            FROM (SELECT DISTINCT embedding FROM mvec_refs) n
            CROSS JOIN embeddings e ON e.id=n.embedding
            WHERE NOT EXISTS (SELECT 1 FROM chunks c WHERE c.embedding=n.embedding)
            ORDER BY e.id;

            DELETE FROM chunks WHERE path IN (SELECT path FROM mvec_files)
            {{(splice ? ReferenceRemoved : "")}};
            DELETE FROM files WHERE path IN (SELECT path FROM mvec_files WHERE hash IS NULL);
            INSERT INTO files(path,hash,recipe)
            SELECT path,hash,$recipe FROM mvec_files WHERE hash IS NOT NULL
            ON CONFLICT(path) DO UPDATE SET hash=excluded.hash,recipe=excluded.recipe;
            {{(splice ? SpliceReferences : ReplaceReferences)}};

            DELETE FROM vectors WHERE rowid IN (
                SELECT embedding FROM mvec_old o WHERE NOT EXISTS (
                    SELECT 1 FROM chunks c WHERE c.embedding=o.embedding
                )
            );
            DELETE FROM retired_embeddings WHERE embedding IN (SELECT embedding FROM mvec_refs);
            INSERT OR IGNORE INTO retired_embeddings(embedding,bytes)
            SELECT e.id, length(CAST(e.text AS BLOB)) + length(e.vector)
            FROM mvec_old o CROSS JOIN embeddings e ON e.id=o.embedding
            WHERE NOT EXISTS (SELECT 1 FROM chunks c WHERE c.embedding=o.embedding);

            DELETE FROM mvec_input;
            DELETE FROM mvec_files;
            """, tx, ("$recipe", recipe));
        apply.ExecuteNonQuery();
        CommitIndex(tx, batchHnsw: true);
        if (splice)
        {
            batchPositionsReady = true;
            trace?.Count("chunk_delta_batches", 1);
        }
        historyDirty = true;
    }

    private bool CanSpliceBatch(SqliteTransaction tx)
    {
        using var probe = Sql(writer, """
            SELECT EXISTS (
                SELECT 1 FROM mvec_files AS staged CROSS JOIN files AS existing ON existing.path=staged.path
                WHERE staged.hash IS NOT NULL
            )
            """, tx);
        return (long)probe.ExecuteScalar()! != 0;
    }

    private const string ExistingReferenceChanged = """
        WHERE NOT EXISTS (
            SELECT 1 FROM mvec_refs r WHERE r.path=c.path AND r.start_offset=c.start_offset AND r.embedding=c.embedding
        )
        """;

    private const string ReferenceRemoved = """
        AND NOT EXISTS (
            SELECT 1 FROM mvec_refs r WHERE r.path=chunks.path AND r.start_offset=chunks.start_offset
        )
        """;

    private const string ReplaceReferences = """
        INSERT INTO chunks(path,embedding,start_offset,end_offset,start_line,end_line)
        SELECT path,embedding,start_offset,end_offset,start_line,end_line FROM mvec_refs
        """;

    private const string SpliceReferences = """
        INSERT INTO chunks(path,embedding,start_offset,end_offset,start_line,end_line)
        SELECT r.path,r.embedding,r.start_offset,r.end_offset,r.start_line,r.end_line
        FROM mvec_refs r LEFT JOIN chunks c ON c.path=r.path AND c.start_offset=r.start_offset
        WHERE c.path IS NULL OR c.embedding<>r.embedding OR c.end_offset<>r.end_offset
            OR c.start_line<>r.start_line OR c.end_line<>r.end_line
        ON CONFLICT(path,start_offset) DO UPDATE SET embedding=excluded.embedding,end_offset=excluded.end_offset,
            start_line=excluded.start_line,end_line=excluded.end_line
        """;
}
