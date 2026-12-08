using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private const string ScopeFunction = "mvec_scope_matches";
    private const string ScopeScores = """
        WITH scores AS MATERIALIZED (
            SELECT c.path,c.embedding,c.start_offset,c.end_offset,c.start_line,c.end_line,
                vec1_cos_distance(e.vector,$vector) AS d
            FROM
        """;
    private const string LiteralFiles = """
        json_each($paths) s CROSS JOIN files p ON p.path=s.value
            OR (p.path>=s.value||'/' AND p.path<s.value||'0')
        """;
    private const string ScopeReferences = """

            CROSS JOIN chunks c ON c.path=p.path
            CROSS JOIN embeddings e ON e.id=c.embedding
        """;
    private const string RankScope = """

        ),
        ranked AS (
            SELECT path,embedding,start_offset,end_offset,start_line,end_line,d,
                row_number() OVER (PARTITION BY path ORDER BY d,start_offset) AS rank
            FROM scores
        ),
        hits AS MATERIALIZED (
            SELECT path,embedding,start_offset,end_offset,start_line,end_line,d
            FROM ranked WHERE rank=1 ORDER BY d,path LIMIT $k
        )
        """;
    private const string LocateScopeHits = """

        SELECT path,'',start_offset,end_offset,start_line,end_line,d FROM hits ORDER BY d,path
        """;
    private const string ReadScopeHits = """

        SELECT h.path,e.text,h.start_offset,h.end_offset,h.start_line,h.end_line,h.d
        FROM hits h CROSS JOIN embeddings e ON e.id=h.embedding ORDER BY h.d,h.path
        """;

    private static SearchReply RankScoped(SqliteConnection db, PathScope scope, byte[] vector,
        int k, bool includeText, TelemetryTrace? trace, CancellationToken ct)
    {
        var literalPaths = scope.BinaryLiteralPaths;
        if (literalPaths is null)
            db.CreateFunction<string, bool>(ScopeFunction, scope.Matches, isDeterministic: true);
        try
        {
            using var interrupt = ct.UnsafeRegister(
                static state => SQLitePCL.raw.sqlite3_interrupt(((SqliteConnection)state!).Handle!), db);
            ct.ThrowIfCancellationRequested();
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = Sql(db, "", tx, ("$vector", vector), ("$k", k));
            var projection = includeText ? ReadScopeHits : LocateScopeHits;
            if (literalPaths is not null)
            {
                // Compile removes overlapping literal prefixes, so each path is visited once.
                // The BINARY range ends at '0', the byte immediately after '/'.
                cmd.Parameters.AddWithValue("$paths",
                    JsonSerializer.Serialize(literalPaths as string[] ?? literalPaths.ToArray(), Wire.Default.StringArray));
                cmd.CommandText = ScopeScores + " " + LiteralFiles + ScopeReferences + RankScope + projection;
            }
            else
                cmd.CommandText = ScopeScores + " files p" + ScopeReferences
                    + "\nWHERE " + ScopeFunction + "(p.path)" + RankScope + projection;
            trace?.Count("search_attempts", 1);
            var hits = new List<SearchHit>(k);
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
                hits.Add(new(rows.GetString(0), Math.Clamp(1 - rows.GetDouble(6), -1, 1),
                    rows.GetString(1), rows.GetInt32(2), rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5)));
            return new("exact", hits.ToArray());
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("Scoped ranking was cancelled.", ex, ct);
        }
        finally
        {
            if (literalPaths is null)
                db.CreateFunction<string, bool>(ScopeFunction, null);
        }
    }
}
