using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private readonly long retiredCacheBytes;
    private bool historyDirty = true;
    private bool incrementalVacuum;

    private void ConfigureVacuum(bool newDatabase)
    {
        if (newDatabase)
        {
            using var enable = Sql(writer, "PRAGMA auto_vacuum=INCREMENTAL");
            enable.ExecuteNonQuery();
        }
        using var mode = Sql(writer, "PRAGMA auto_vacuum");
        incrementalVacuum = Equals(mode.ExecuteScalar(), 2L);
    }

    private void InitializeEmbeddingHistory(SqliteTransaction tx)
    {
        using var schema = Sql(writer, """
            CREATE TABLE IF NOT EXISTS retired_embeddings (
                sequence INTEGER PRIMARY KEY,
                embedding INTEGER NOT NULL UNIQUE REFERENCES embeddings(id) ON DELETE CASCADE,
                bytes INTEGER NOT NULL
            );
            CREATE TRIGGER IF NOT EXISTS embedding_start_retired AFTER INSERT ON embeddings
            BEGIN
                INSERT INTO retired_embeddings(embedding, bytes)
                VALUES(new.id, length(CAST(new.text AS BLOB)) + length(new.vector));
            END;
            """, tx);
        schema.ExecuteNonQuery();
        if (Meta(writer, "embedding_history", tx) is null)
        {
            using var backfill = Sql(writer, """
                INSERT OR IGNORE INTO retired_embeddings(embedding, bytes)
                SELECT id, length(CAST(text AS BLOB)) + length(vector) FROM embeddings AS e
                WHERE NOT EXISTS (SELECT 1 FROM chunks WHERE embedding=e.id)
                ORDER BY id
                """, tx);
            backfill.ExecuteNonQuery();
            SetMeta("embedding_history", "1", tx);
        }
        // An older binary can still open this database and activate an embedding.
        using var clean = Sql(writer, """
            DELETE FROM retired_embeddings AS r
            WHERE EXISTS (SELECT 1 FROM chunks WHERE embedding=r.embedding)
            """, tx);
        clean.ExecuteNonQuery();
    }

    private void UpdateEmbeddingHistory(SqliteTransaction tx, HashSet<long> activated, HashSet<long> previous)
    {
        using var use = Sql(writer, "DELETE FROM retired_embeddings WHERE embedding=$id", tx, ("$id", 0L));
        foreach (var id in activated)
        {
            use.Parameters[0].Value = id;
            use.ExecuteNonQuery();
        }

        using var retire = Sql(writer, """
            INSERT OR IGNORE INTO retired_embeddings(embedding, bytes)
            SELECT id, length(CAST(text AS BLOB)) + length(vector) FROM embeddings
            WHERE id=$id AND NOT EXISTS (SELECT 1 FROM chunks WHERE embedding=$id)
            """, tx, ("$id", 0L));
        foreach (var id in previous)
        {
            if (activated.Contains(id))
                continue;
            retire.Parameters[0].Value = id;
            retire.ExecuteNonQuery();
        }
    }

    public void TrimEmbeddingCache()
    {
        if (!historyDirty)
            return;

        using var size = Sql(writer, "SELECT coalesce(sum(bytes),0) FROM retired_embeddings");
        if ((long)size.ExecuteScalar()! > retiredCacheBytes)
        {
            using var trim = Sql(writer, """
                DELETE FROM embeddings
                WHERE id IN (
                    SELECT embedding FROM (
                        SELECT embedding, sum(bytes) OVER (ORDER BY sequence DESC) AS kept
                        FROM retired_embeddings
                    ) WHERE kept>$limit
                ) AND NOT EXISTS (SELECT 1 FROM chunks WHERE embedding=embeddings.id)
                """, null, ("$limit", retiredCacheBytes));
            if (trim.ExecuteNonQuery() > 0 && incrementalVacuum)
            {
                using var vacuum = Sql(writer, "PRAGMA incremental_vacuum(256)");
                vacuum.ExecuteNonQuery();
            }
        }
        historyDirty = false;
    }
}
