using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mvec;

internal sealed partial class Journey
{
    private async Task ScopedSearchAsync(string root)
    {
        const string query = "Scoped compiler search puts the nearest exact document outside the allowed directories.";
        const string shared = "A repeated compiler paragraph shares its vector across different paths.";
        const string ignored = "This generated scoped compiler source must never reach the provider.";
        var port = await InitHttpAsync(root, 0, null);
        var project = new Project(root);
        var config = File.ReadAllText(project.ConfigPath).Replace("[index]",
            "[index]\nrespect_ignore_files = true", StringComparison.Ordinal);
        File.WriteAllText(project.ConfigPath, config);
        Put("docs/.gitignore", "generated/\n*.draft.md\n!keep.draft.md\n");
        Put("docs/manual.txt", shared);
        Put("docs/keep.draft.md", "Document reinstated by a nested negation rule.");
        Put("docs/private.draft.md", ignored);
        Put("docs/generated/skip.md", ignored);
        Put("docs-extra/outside.md", query);
        Put("src/compiler.cs", "Compiler implementation has structured input and a native backend.");
        Put("src/nested/reused.cs", shared);
        Put("other/duplicate.txt", shared);
        Put("src/nested/literal[1].cs", "A filename that contains bracket characters.");

        await using var daemon = await StartDaemonAsync(root);
        Check(ChunkAt(await SearchAsync(root, query, 1), "docs-extra/outside.md") == query,
            "fixture puts the global top result outside the selected prefix");
        var scoped = await CallAsync(root, true, query, "docs", "src", "--top-k", "10");
        Check(Paths(scoped).SequenceEqual(new[]
            {
                "docs/keep.draft.md", "docs/manual.txt", "src/compiler.cs",
                "src/nested/literal[1].cs", "src/nested/reused.cs"
            }) && !indexed.ContainsKey(ignored), "directory union and nested ignore rules select paths before ranking");
        Check(ChunkAt(scoped, "docs/manual.txt") == shared && ChunkAt(scoped, "src/nested/reused.cs") == shared,
            "one shared vector can rank two selected files and never pulls in an outside reference");

        var onlySource = await CallAsync(root, true, "search", query, @"^src/.*\.cs$", "--top-k", "10");
        Check(Paths(onlySource).SequenceEqual(new[] { "src/compiler.cs", "src/nested/literal[1].cs", "src/nested/reused.cs" }),
            "raw regular expressions match normalized project-relative paths");
        var file = await CallAsync(root, true, "search", query, "path:src/nested/literal[1].cs", "--top-k", "1");
        Check(Paths(file).SequenceEqual(new[] { "src/nested/literal[1].cs" }), "path: preserves a literal regex metacharacter");
        var top = await CallAsync(root, true, "search", query, "docs", "--top-k", "1", "--mode", "auto");
        Check(Hits(top).Length == 1 && Text(Hits(top)[0], "path").StartsWith("docs/", StringComparison.Ordinal)
            && Text(top, "mode") == "exact", "scoped top-k is filled independently of the global winner");
        Check(Hits(await CallAsync(root, true, query, "missing-directory")).Length == 0,
            "a scope that matches no paths returns a successful empty result");
        var manyPaths = Enumerable.Range(0, 1100).Select(i => $"missing-{i}").ToArray();
        var many = await CallAsync(root, true, [query, ..manyPaths, "docs/manual.txt", "docs/manual.txt"]);
        Check(Paths(many).SequenceEqual(new[] { "docs/manual.txt" }),
            "large shell-expanded path lists and duplicate scopes retain correct results");
        var invalid = await RunAsync(root, "search", query, "re:[");
        Check(invalid.Exit != 0, "an invalid scope regex fails explicitly");

        using var web = CreateWebClient(port);
        using var http = await web.PostAsJsonAsync("/search", new
        {
            query, paths = new[] { "docs" }, top_k = 1, mode = "auto", locations_only = true
        });
        Check(http.StatusCode == HttpStatusCode.OK, "HTTP accepts the shared paths argument");
        var locations = Result(await http.Content.ReadAsStringAsync());
        Check(Paths(top).SequenceEqual(Paths(locations)) && Text(Hits(locations)[0], "chunk") == "",
            "HTTP location projection ranks the same scoped file");

        await TestScopedMcpAsync(root, query);

        Put("docs/.gitignore", "generated/\n*.draft.md\n");
        await WaitPathsAsync(root, "ignore-rule reconciliation", "docs/manual.txt", "docs-extra/outside.md",
            "other/duplicate.txt", "src/compiler.cs", "src/nested/literal[1].cs", "src/nested/reused.cs");
        var after = await CallAsync(root, true, query, "docs", "--top-k", "10", "--consistency", "fresh");
        Check(Paths(after).SequenceEqual(new[] { "docs/manual.txt" }),
            "an ignore-rule edit removes a previously visible file from scoped search");

        void Put(string relative, string body)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Join(root, relative))!);
            Write(root, relative, body);
        }

        static IEnumerable<string> Paths(JsonElement result) => Hits(result).Select(h => Text(h, "path")).Order(StringComparer.Ordinal);
    }

    private async Task GeneratedDefaultsAsync(string root)
    {
        Directory.CreateDirectory(root);
        var initialized = await RunAsync(root, "init");
        Check(initialized.Exit == 0, "init writes a new workspace configuration");
        var config = Config.Load(new Project(root));
        Check(config.Search.Mode == "auto" && config.Search.Consistency == "auto"
            && config.Index.RespectIgnoreFiles, "generated workspaces default to independent auto policies and ignore discovery");
    }

    private async Task TestScopedMcpAsync(string root, string query)
    {
        using var adapter = Start(root, "mcp");
        try
        {
            await adapter.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            var schemaLine = await adapter.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var search = Parse(schemaLine!).GetProperty("result").GetProperty("tools")[0];
            Check(search.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("paths", out _),
                "MCP advertises the path scope");
            var request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "mvec_search", arguments = new { query, paths = new[] { "docs/manual.txt" } } }
            });
            await adapter.StandardInput.WriteLineAsync(request);
            var line = await adapter.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var outer = Parse(line!).GetProperty("result");
            var result = Parse(Text(outer.GetProperty("content")[0], "text"));
            Check(Hits(result).Length == 1 && Text(Hits(result)[0], "path") == "docs/manual.txt",
                "MCP scopes its ranking to a single literal file");
        }
        finally
        {
            adapter.StandardInput.Close();
            await adapter.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
