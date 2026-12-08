using System.Net;
using System.Net.Http.Json;
using Mvec;

internal sealed partial class Journey
{
    private async Task AdaptiveApiAsync(string root)
    {
        var port = await InitHttpAsync(root, 0, null);
        var project = new Project(root);
        File.WriteAllText(project.ConfigPath, File.ReadAllText(project.ConfigPath)
            .Replace("mode = \"exact\"", "mode = \"auto\"", StringComparison.Ordinal)
            .Replace("[search]", "[search]\nconsistency = \"auto\"", StringComparison.Ordinal));
        const string query = "ADAPTIVE API The parser restores its committed index.";
        Write(root, "parser.md", query);
        Write(root, "lexer.md", "The compiler lexer classifies the current token.");
        await using var daemon = await StartDaemonAsync(root);

        var implicitPlan = await CallAsync(root, true, query, "--top-k", "1");
        var manualPlan = await CallAsync(root, true, "search", query, "--mode", "exact", "--consistency", "fresh", "--top-k", "1");
        Check(ChunkAt(implicitPlan, "parser.md") == query, "project automatic policies return the initialized source");
        Check(Text(manualPlan, "mode") == "exact" && ChunkAt(manualPlan, "parser.md") == query,
            "an exact explicit request overrides the workspace algorithm");

        using var web = CreateWebClient(port);
        using var response = await web.PostAsJsonAsync("/search", new { query, mode = "auto", consistency = "auto", top_k = 1 });
        Check(response.IsSuccessStatusCode
            && ChunkAt(Result(await response.Content.ReadAsStringAsync()), "parser.md") == query,
            "HTTP accepts both automatic policy selections");
        using var invalid = await web.PostAsJsonAsync("/search", new { query, mode = "unknown", consistency = "auto" });
        Check(invalid.StatusCode == HttpStatusCode.BadRequest
            && Text(Parse(await invalid.Content.ReadAsStringAsync()).GetProperty("error"), "code") == "invalid_request",
            "unknown algorithm values still fail explicitly");

        await TestMcpAsync(root, consistency: "auto");
    }
}
