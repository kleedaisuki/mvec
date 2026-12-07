using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private bool batchReady;

    private void ReplaceFilesSet(string recipe, IReadOnlyList<(string Path, string? Hash, Chunk[] Chunks)> files)
    {
        if (!batchReady)
        {
            using var setup = Sql(writer, """
                CREATE TEMP TABLE mvec_files(path TEXT NOT NULL PRIMARY KEY, hash TEXT);
                CREATE TEMP TABLE mvec_input(path TEXT NOT NULL, hash TEXT NOT NULL,
                    start_offset INTEGER NOT NULL, end_offset INTEGER NOT NULL,
                    start_line INTEGER NOT NULL, end_line INTEGER NOT NULL);
                CREATE TEMP TABLE mvec_refs(path TEXT NOT NULL, embedding INTEGER NOT NULL,
                    start_offset INTEGER NOT NULL, end_offset INTEGER NOT NULL,
                    start_line INTEGER NOT NULL, end_line INTEGER NOT NULL);
                CREATE TEMP TABLE mvec_old(embedding INTEGER NOT NULL PRIMARY KEY);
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

        using var apply = Sql(writer, """
            INSERT INTO mvec_refs
            SELECT c.path,e.id,c.start_offset,c.end_offset,c.start_line,c.end_line
            FROM mvec_input c LEFT JOIN embeddings e ON e.hash=c.hash;

            INSERT INTO mvec_old
            SELECT DISTINCT c.embedding FROM mvec_files f CROSS JOIN chunks c ON c.path=f.path;

            -- Before replacing chunks, their ordinary SQLite index identifies active vectors.
            INSERT INTO vectors(rowid,vector)
            SELECT e.id,e.vector
            FROM (SELECT DISTINCT embedding FROM mvec_refs) n
            CROSS JOIN embeddings e ON e.id=n.embedding
            WHERE NOT EXISTS (SELECT 1 FROM chunks c WHERE c.embedding=n.embedding)
            ORDER BY e.id;

            DELETE FROM chunks WHERE path IN (SELECT path FROM mvec_files);
            DELETE FROM files WHERE path IN (SELECT path FROM mvec_files WHERE hash IS NULL);
            INSERT INTO files(path,hash,recipe)
            SELECT path,hash,$recipe FROM mvec_files WHERE hash IS NOT NULL
            ON CONFLICT(path) DO UPDATE SET hash=excluded.hash,recipe=excluded.recipe;
            INSERT INTO chunks(path,embedding,start_offset,end_offset,start_line,end_line)
            SELECT path,embedding,start_offset,end_offset,start_line,end_line FROM mvec_refs;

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
            DELETE FROM mvec_refs;
            DELETE FROM mvec_files;
            DELETE FROM mvec_old;
            """, tx, ("$recipe", recipe));
        apply.ExecuteNonQuery();
        CommitIndex(tx);
        historyDirty = true;
    }
}
