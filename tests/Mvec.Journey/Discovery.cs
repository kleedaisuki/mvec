using Mvec;

internal sealed partial class Journey
{
    private async Task DiscoveryAsync(string root)
    {
        await InitAsync(root, "openrouter", "exact", reconcileSeconds: 86400);
        var project = new Project(root);
        var previousConfig = File.ReadAllText(project.ConfigPath);
        File.AppendAllText(project.ConfigPath, "\nrespect_ignore_files = true\nexclude = [\"restricted\"]\n");
        Put(".git/info/exclude", "local.cache\n");
        Put(".gitignore", """
            built/
            *.log
            /root.tmp
            src/**/generated?.cs
            literal\ space.txt
            \#literal.txt
            \!literal.txt
            scan[0-9].txt
            """);
        Put(".ignore", "!general.log\nreincluded.md\n");
        Put(".rgignore", "!reincluded.md\n!restricted/\n!built/manual.md\n");
        Put("nested/.gitignore", "subtree/\n!keep.log\n");
        Put("nested/stay.md", "Rule fixture stays and survives directory move");
        Put("nested/keep.log", "Lower priority Git negation reinstates this log");
        Put("nested/subtree/hidden.md", "Excluded by a nested Git ignore rule");
        Put("built/generated.cs", "Excluded via a directory marker");
        Put("built/manual.md", "A child whitelist does not re-open the pruned parent");
        Put("general.log", "Common ignore negation overrides Git's rule");
        Put("discard.log", "Excluded by Git");
        Put("reincluded.md", "Ripgrep's whitelist overrides the common ignore file");
        Put("restricted/keep.md", "A workspace exclude cannot be reopened");
        Put("root.tmp", "Git's rooted glob hides only the top level");
        Put("src/root.tmp", "The nested use of the rooted glob is allowed");
        Put("src/generated1.cs", "Globstar matches zero intermediate levels");
        Put("src/under/generated2.cs", "Globstar matches a nested path");
        Put("src/under/generate2.cs", "A near miss remains discoverable");
        Put("literal space.txt", "Escaped spaces are literal");
        Put("#literal.txt", "Escaped comment markers are literal");
        Put("!literal.txt", "Escaped negations are literal");
        Put("scan5.txt", "Bracket character range matches this name");
        Put("scana.txt", "Bracket character range leaves this name");
        Put("local.cache", "Git info exclude is the lowest-priority repository rule");

        string[] initial = ["general.log", "nested/keep.log", "nested/stay.md", "reincluded.md", "scana.txt",
            "src/root.tmp", "src/under/generate2.cs"];
        await using (var daemon = await StartDaemonAsync(root))
        {
            await WaitPathsAsync(root, "ignore layers prune before embedding", initial);
            Check(!indexed.ContainsKey("Excluded via a directory marker")
                && !indexed.ContainsKey("A workspace exclude cannot be reopened")
                && !indexed.ContainsKey("Globstar matches zero intermediate levels"),
                "pruned documents stay out of provider calls");
            Put("built/added.md", "A new file under an excluded directory");
            Put("nested/added.md", "A new watched and included document");
            await WaitPathsAsync(root, "watcher applies the same path filter", [.. initial, "nested/added.md"]);
            Check(!indexed.ContainsKey("A new file under an excluded directory"), "incremental exclusion happens before embedding");

            var moved = Path.Join(root, "renamed");
            Directory.Move(Path.Join(root, "nested"), moved);
            string[] renamed = [.. initial.Select(path => path.Replace("nested/", "renamed/", StringComparison.Ordinal)),
                "renamed/added.md"];
            await WaitPathsAsync(root, "moving a directory moves its scoped ignore policy", renamed);

            // No content event accompanies an ignore-only edit. The watcher invalidates the discovery snapshot.
            Put(".rgignore", "reincluded.md\n");
            await WaitPathsAsync(root, "ignore-only edit drops a former hit", renamed.Where(path => path != "reincluded.md").ToArray());
            Put(".git/info/exclude", "");
            await WaitPathsAsync(root, "Git info exclude edit exposes its old document",
                [.. renamed.Where(path => path != "reincluded.md"), "local.cache"]);
        }

        File.WriteAllText(project.ConfigPath, previousConfig);
        await using (var daemon = await StartDaemonAsync(root))
        {
            var results = Hits(await SearchAsync(root, "Search with older unconfigured ignore policy", 100));
            Check(results.Any(hit => Text(hit, "path") == "built/generated.cs")
                && results.Any(hit => Text(hit, "path") == ".gitignore"),
                "omitting respect_ignore_files preserves legacy search coverage");
        }

        void Put(string path, string value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Join(root, path))!);
            Write(root, path, value);
        }

    }
}
