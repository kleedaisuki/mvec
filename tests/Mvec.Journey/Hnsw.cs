using System.Text.Json;

internal sealed partial class Journey
{
    private async Task HnswAsync(string root)
    {
        await InitAsync(root, "openrouter", "hnsw", retiredCacheBytes: 0);
        const string initial = "HNSW ORIGINAL: the compiler indexes a lowered graph.";
        const string revised = "HNSW REVISED: the compiler removes a lowered graph.";
        const string copied = "HNSW COPIED: the compiler clones a lowered graph.";
        Write(root, "active.md", initial);
        for (var i = 0; i < 80; i++)
            Write(root, $"source-{i:D2}.md", $"Compiler documentation chapter {i:D2} covers a graph.");

        await using (var daemon = await StartDaemonAsync(root))
        {
            var old = await GraphResultsAsync(initial);
            Check(ChunkAt(old, "active.md") == initial, "HNSW bootstrap returns the expected indexed file");
            var checkpoint = Path.Join(root, ".mvec", "hnsw.graph.stamp");
            for (var attempt = 0; attempt < 160 && !File.Exists(checkpoint); attempt++)
                await Task.Delay(20);
            Check(File.Exists(checkpoint), "a usable graph is checkpointed");
        }

        await using (var daemon = await StartDaemonAsync(root))
        {
            var reopened = await GraphResultsAsync(initial);
            Check(ChunkAt(reopened, "active.md") == initial, "HNSW checkpoint reopens on the same committed data");
            Write(root, "active.md", revised);
            await WaitAsync(root, "HNSW edit queued", HasPending);
            var updated = await GraphResultsAsync(revised);
            Check(ChunkAt(updated, "active.md") == revised, "HNSW resolves additions and deletions at the published revision");
            var exact = await SearchAsync(root, revised, 1, "exact");
            Check(Text(exact, "mode") == "exact" && ChunkAt(exact, "active.md") == revised,
                "explicit exact mode keeps the exact result contract after building HNSW");

            File.Delete(Path.Join(root, "active.md"));
            Write(root, "copied.md", copied);
            await WaitAsync(root, "HNSW remove and add observed", s => Count(s, "pending_paths") >= 2);
            var moved = await GraphResultsAsync(copied);
            Check(ChunkAt(moved, "copied.md") == copied && Hits(moved).All(hit => Text(hit, "path") != "active.md"),
                "HNSW publishes new paths and removes retired row IDs");

            for (var i = 0; i < 288; i++)
                Write(root, $"new-{i:D3}.md", $"Compiler documentation increment {i:D3} explains graph expansion.");
            await WaitAsync(root, "HNSW growth queued", s => Count(s, "pending_paths") >= 288);
            var grown = await GraphResultsAsync("Compiler documentation increment 287 explains graph expansion.");
            Check(Hits(grown).Any(hit => Text(hit, "path") == "new-287.md"), "HNSW grows past its initial allocation");
        }

        async Task<JsonElement> GraphResultsAsync(string query)
        {
            for (var attempt = 0; attempt < 160; attempt++)
            {
                var result = await SearchAsync(root, query, 10, "hnsw");
                if (Text(result, "mode") == "hnsw")
                    return result;
                await Task.Delay(20);
            }
            throw new InvalidOperationException("The graph did not catch up to the committed index.");
        }
    }
}
