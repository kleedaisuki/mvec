using System.Text.Json;

namespace Mvec;

internal sealed partial class Store
{
    public (string? Hash, string? Recipe) IndexedFile(string path)
    {
        using var cmd = Sql(writer, "SELECT hash,recipe FROM files WHERE path=$path", null, ("$path", path));
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? (rows.GetString(0), rows.GetString(1)) : default;
    }

    public IEnumerable<Chunk> MissingChunks(IEnumerable<Chunk> chunks)
    {
        foreach (var group in chunks.Chunk(256))
        {
            if (group.Length <= 8)
            {
                foreach (var chunk in group)
                    if (!HasEmbedding(chunk.Hash))
                        yield return chunk;
                continue;
            }

            var hashes = JsonSerializer.Serialize(Array.ConvertAll(group, static chunk => chunk.Hash),
                Wire.Default.StringArray);
            using var cmd = Sql(writer, """
                SELECT input.key FROM json_each($hashes) AS input
                WHERE NOT EXISTS (SELECT 1 FROM embeddings WHERE hash=input.value)
                ORDER BY input.key
                """, null, ("$hashes", hashes));
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
                yield return group[rows.GetInt32(0)];
        }
    }
}
