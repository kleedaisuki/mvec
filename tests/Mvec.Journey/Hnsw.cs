using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Mvec;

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

    private static async Task HnswOverlayAsync(string root)
    {
        Directory.CreateDirectory(root);
        var project = new Project(root);
        Directory.CreateDirectory(project.State);
        var config = new Config { Embedding = { Dimensions = 4 } };
        using var store = new Store(project, config);
        var removed = Entry("removed");
        var before = Entry("before");
        var after = Entry("after");
        var stable = Entry("stable");
        var newest = Entry("newest");
        var query = Vector(1, 0);
        store.SaveEmbeddings([removed, before, stable, after, newest],
            [query, Vector(0.9f, 0.1f), Vector(0, 1), Vector(0.4f, 0.6f), query]);
        store.ReplaceFiles("overlay", [("removed.md", removed.Hash, [removed]), ("changed.md", before.Hash, [before]),
            ("stable.md", stable.Hash, [stable])]);

        SearchReply? warm = null;
        for (var attempt = 0; attempt < 160; attempt++)
        {
            warm = await store.SearchAsync(query, 3, "hnsw", true, false, null, CancellationToken.None);
            if (warm.Mode == "hnsw")
                break;
            await Task.Delay(20);
        }
        Check(warm?.Mode == "hnsw" && warm.Hits[0].Path == "removed.md", "the original graph is warmed");

        // Hold only the journal monitor to delay the background applier. The
        // same thread can commit and query, while SQLite and HNSW stay real.
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var graph = typeof(Store).GetField("hnsw", fields)!.GetValue(store)!;
        var journal = (Lock)graph.GetType().GetField("pending", fields)!.GetValue(graph)!;
        lock (journal)
            CheckOverlay();

        void CheckOverlay()
        {
            store.ReplaceFiles("overlay", [("removed.md", null, []), ("changed.md", after.Hash, [after])]);
            store.ReplaceFiles("overlay", [("newest.md", newest.Hash, [newest])]);
            var overlaid = store.SearchAsync(query, 3, "hnsw", true, false, null, CancellationToken.None)
                .GetAwaiter().GetResult();
            var exact = store.SearchAsync(query, 3, "exact", true, false, null, CancellationToken.None)
                .GetAwaiter().GetResult();
            Check(overlaid.Mode == "hnsw" && overlaid.Hits[0].Path == "newest.md"
                && overlaid.Hits.Select(h => (h.Path, h.Chunk)).SequenceEqual(exact.Hits.Select(h => (h.Path, h.Chunk))),
                "the graph overlay scores both pending commits and returns the current files and text in one WAL view");
        }

        static Chunk Entry(string text) => new(Hash.OfText(text), text, 0, text.Length, 1, 1);
        static byte[] Vector(float x, float y) => MemoryMarshal.AsBytes<float>(new float[] { x, y, 0, 0 }).ToArray();
    }
}
