internal sealed partial class Journey
{
    private async Task CliNavigationAsync(string root)
    {
        Directory.CreateDirectory(root);
        var help = await RunAsync(root);
        Check(help.Exit == 0 && help.Out.Contains("Usage: mvec QUERY", StringComparison.Ordinal),
            "bare executable prints help outside an initialized project");

        const string file = "file with spaces.md";
        const string body = "Navigation guide\r\n\rThird line\n\tLast line without a final newline.";
        Write(root, file, body);
        var live = await RunAsync(root, "read", file + ":2-4", "--project", root);
        Check(live.Exit == 0 && live.Out == "\rThird line\n\tLast line without a final newline."
            && !Directory.Exists(Path.Join(root, ".mvec")), "read preserves exact current line endings without a daemon");
        var path = await RunAsync(root, "read", Path.Join(root, file), "1", "2", "--project", root);
        Check(path.Exit == 0 && path.Out == "Navigation guide\r\n\r", "read accepts a separate absolute path and bounds");
        var reversed = await RunAsync(root, "read", file + ":3-2", "--project", root);
        var pastEnd = await RunAsync(root, "read", file + ":5", "--project", root);
        Check(reversed.Exit != 0 && pastEnd.Exit != 0 && pastEnd.Out == "", "invalid line ranges report an error");

        const string edgeFile = "block boundary.txt";
        var firstLine = new string('a', 4095) + "\r\n";
        Write(root, edgeFile, firstLine + "second\r\n");
        var first = await RunAsync(root, "read", edgeFile, "1", "--project", root);
        var second = await RunAsync(root, "read", edgeFile, "2", "--project", root);
        Check(first.Exit == 0 && first.Out == firstLine && second.Exit == 0 && second.Out == "second\r\n",
            "read counts a CRLF split across read buffers as one line break");
        File.Delete(Path.Join(root, edgeFile));

        await InitAsync(root, "openrouter", "exact");
        var config = Path.Join(root, ".mvec", "config.toml");
        File.WriteAllText(config, File.ReadAllText(config).Replace("chunk_chars = 128", "chunk_chars = 512",
            StringComparison.Ordinal));
        var chunk = "Document navigation for parser startup.\n\n    " + new string('x', 175) + "\nOriginal ending.";
        Write(root, file, chunk);
        var child = Path.Join(root, "nested");
        Directory.CreateDirectory(child);
        await using var daemon = await StartDaemonAsync(root);

        var explicitSearch = await SearchAsync(root, chunk, 1);
        var implicitSearch = await CallAsync(child, true, "--project", root, chunk, "--top-k", "1");
        Check(ChunkAt(implicitSearch, file) == chunk && ChunkAt(explicitSearch, file) == chunk,
            "implicit search matches explicit search and accepts leading project options");
        var reserved = await CallAsync(root, true, "--top-k", "1", "--", "status");
        Check(Hits(reserved).Length == 1, "an escaped reserved word is treated as an implicit query");

        var preview = await RunAsync(root, chunk, "--top-k", "1", "--format", "text");
        var complete = await RunAsync(root, chunk, "--top-k", "1", "--chunk");
        var structured = await CallAsync(root, true, chunk, "--top-k", "1", "--chunk", "--format", "json");
        Check(preview.Exit == 0 && !preview.Out.Contains("Original ending.", StringComparison.Ordinal)
            && complete.Exit == 0 && complete.Out.Contains(chunk, StringComparison.Ordinal)
            && ChunkAt(structured, file) == chunk, "chunk output preserves complete multiline content and the JSON contract");
        var relative = await RunAsync(child, "read", file + ":2-3");
        Check(relative.Exit == 0 && relative.Out == "\n    " + new string('x', 175) + "\n",
            "mvec locations resolve from the discovered project root");
    }
}
