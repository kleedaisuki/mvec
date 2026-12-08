using Mvec;
using System.Text.Json;

internal sealed partial class Journey
{
    private const string CredentialEnvironment = "API_KEY";
    private const string EnvironmentCredential = "fixture-env-token";
    private const string InlineCredential = "fixture-inline-token";
    private const string FirstFileCredential = "fixture-file-token";
    private const string RotatedFileCredential = "fixture-rotated-token";
    private string? credentialProject;
    private string expectedCredential = "";
    private int authenticatedEmbeddings;
    private int rejectedEmbeddings;

    private async Task CredentialEmbeddingAsync(HttpContext context)
    {
        if (context.Request.Headers.Authorization != $"Bearer {Volatile.Read(ref expectedCredential)}")
        {
            Interlocked.Increment(ref rejectedEmbeddings);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        Interlocked.Increment(ref authenticatedEmbeddings);
        await EmbedAsync(context);
    }

    private async Task EmbeddingCredentialsAsync(string root)
    {
        const string document = "Credential journey document about compiler diagnostics.";
        const string pending = "Pending edit should only embed with the rotated credential.";
        const string credentialFile = "private-token.txt";
        await InitAsync(root, "voyage", "exact");
        var project = new Project(root);
        var baseline = File.ReadAllText(project.ConfigPath)
            .Replace("MVEC_TEST_KEY_NOT_SET", CredentialEnvironment, StringComparison.Ordinal)
            .Replace("/embeddings", "/credentials/embeddings", StringComparison.Ordinal);
        var fileSetting = $"api_key_file = \"{credentialFile}\"";
        credentialProject = root;
        Write(root, "notes.md", document);
        try
        {
            SetConfig($"api_key = \"{InlineCredential}\"");
            Volatile.Write(ref expectedCredential, InlineCredential);
            await ControlAsync("start");
            Check(ChunkAt(await SearchAsync(root, document, 1), "notes.md") == document
                && authenticatedEmbeddings == 2, "inline API key overrides key_env for queries and documents");

            Write(root, credentialFile, FirstFileCredential + "\r\n");
            SetConfig(fileSetting);
            Volatile.Write(ref expectedCredential, FirstFileCredential);
            await ControlAsync("restart");
            var fileResult = await SearchAsync(root, "credential file search", 5);
            Check(Hits(fileResult).Length == 1 && ChunkAt(fileResult, "notes.md") == document
                && authenticatedEmbeddings == 3 && !indexed.ContainsKey(FirstFileCredential),
                "file API key overrides key_env and is excluded from discovery");

            Write(root, "waiting.md", pending);
            await WaitAsync(root, "credential rotation edit queued", HasPending);
            Write(root, credentialFile, RotatedFileCredential + "\n");
            Volatile.Write(ref expectedCredential, RotatedFileCredential);
            await ControlAsync("restart");
            Check(!indexed.ContainsKey(pending) && rejectedEmbeddings == 0,
                "restart leaves queued work to the replacement rather than flushing under a stale credential");
            var rotated = await SearchAsync(root, "rotated key search", 5);
            Check(ChunkAt(rotated, "notes.md") == document && ChunkAt(rotated, "waiting.md") == pending
                && authenticatedEmbeddings == 5 && indexed[document] == 1
                && !indexed.ContainsKey(RotatedFileCredential) && rejectedEmbeddings == 0,
                "the replacement embeds queued changes with the rotated key, reusing unchanged vectors");

            await ControlAsync("stop");
            SetConfig(fileSetting + $"\napi_key = \"{InlineCredential}\"");
            var ambiguous = await RunAsync(root, "daemon", "start");
            Check(ambiguous.Exit != 0 && ambiguous.Err.Contains("api_key", StringComparison.Ordinal)
                && !ambiguous.Err.Contains(InlineCredential, StringComparison.Ordinal),
                "ambiguous credentials fail with a setting-specific diagnostic");

            SetConfig("api_key_file = \"absent-token.txt\"");
            var missing = await RunAsync(root, "daemon", "start");
            Check(missing.Exit != 0 && missing.Err.Contains("api_key_file", StringComparison.Ordinal),
                "a missing configured key file gives a startup error");

            SetConfig($"api_key = \"{InlineCredential}");
            var malformed = await RunAsync(root, "daemon", "start");
            Check(malformed.Exit != 0 && !malformed.Err.Contains(InlineCredential, StringComparison.Ordinal),
                "malformed TOML reports failure without printing credential text");

            var absoluteFile = Path.Join(project.State, "key with spaces.txt");
            File.Move(Path.Join(root, credentialFile), absoluteFile);
            SetConfig($"api_key_file = {JsonSerializer.Serialize(absoluteFile)}");
            await ControlAsync("start");
            Check(ChunkAt(await SearchAsync(root, "absolute key path search", 5), "notes.md") == document
                && authenticatedEmbeddings == 6, "absolute key-file paths can include spaces");

            await ControlAsync("stop");
            SetConfig("");
            Volatile.Write(ref expectedCredential, EnvironmentCredential);
            await ControlAsync("start");
            Check(ChunkAt(await SearchAsync(root, "environment key search", 5), "notes.md") == document
                && authenticatedEmbeddings == 7, "key_env still supplies API_KEY when no explicit key is configured");
        }
        finally
        {
            await ControlAsync("stop");
            credentialProject = null;
        }

        void SetConfig(string settings) => File.WriteAllText(project.ConfigPath,
            baseline.Replace("[search]", settings + "\n\n[search]", StringComparison.Ordinal));

        async Task ControlAsync(string operation)
        {
            var result = await RunAsync(root, "daemon", operation);
            Check(result.Exit == 0, $"credential daemon {operation}: {result.Err}");
        }
    }
}
