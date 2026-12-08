using Mvec;

internal sealed partial class Journey
{
    private async Task WorkspaceDefaultsAsync(string root)
    {
        await InitAsync(root, "openrouter", "exact");
        var path = new Project(root).ConfigPath;
        var template = File.ReadAllText(path);
        for (var i = 0; i < 4; i++)
            Write(root, $"workspace-{i}.md", $"Workspace defaults fixture, numbered document {i}.");

        const string query = "WORKSPACE-DEFAULTS: locate fixture documents";
        foreach (var (budget, seconds, expectedCalls) in new[] { (1, 300, 2), (1048576, 0, 2), (1048576, 300, 1) })
        {
            File.WriteAllText(path, template
                .Replace("[embedding]", FormattableString.Invariant($"[embedding]\nquery_cache_bytes = {budget}\nquery_cache_seconds = {seconds}"))
                .Replace("[search]", "[search]\ntop_k = 3\nreader_parallelism = 1"));
            int callsBefore = queried.GetValueOrDefault(query);
            await using var daemon = await StartDaemonAsync(root);

            var first = await CallAsync(root, true, "search", query);
            var second = await CallAsync(root, true, "search", query);
            Check(Hits(first).Length == 3 && Hits(second).Length == 3, "project top-k default reaches the CLI");
            Check(queried.GetValueOrDefault(query) - callsBefore == expectedCalls, "project query-cache budget and TTL control reuse");
            Check(Hits(await SearchAsync(root, query, 1)).Length == 1, "an explicit top-k overrides the project default");

            var parallel = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(i => CallAsync(root, true, "search", $"WORKSPACE-DEFAULTS: parallel query {i}")));
            Check(parallel.All(r => Hits(r).Length == 3), "the configured single reader serves concurrent searches");
        }
    }
}
