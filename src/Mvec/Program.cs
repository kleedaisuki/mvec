using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Mvec;

internal static partial class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["__daemon", _] && !OperatingSystem.IsWindows()
                && (OperatingSystem.IsMacOS() ? SetMacSession() : SetSession()) < 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not detach the mvec daemon.");
            return await RunWithSignalsAsync(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(args is ["__daemon", _] ? ex.Message : $"mvec: {ex.Message}");
            return 1;
        }
    }

    [LibraryImport("libc", EntryPoint = "setsid", SetLastError = true)]
    private static partial int SetSession();

    [LibraryImport("libSystem.dylib", EntryPoint = "setsid", SetLastError = true)]
    private static partial int SetMacSession();

    private static async Task<int> RunWithSignalsAsync(string[] args)
    {
        using var shutdown = new CancellationTokenSource();
        if (args is not ["__daemon", _])
        {
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; shutdown.Cancel(); };
        }
        using var terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM,
            ctx => { ctx.Cancel = true; shutdown.Cancel(); });

        try
        {
            if (args is ["__daemon", var root])
            {
                await Daemon.RunAsync(new Project(root), shutdown.Token, background: true);
                return 0;
            }
            return await RunAsync(args, shutdown.Token);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return 0; }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args is ["--version"])
        {
            Console.WriteLine($"mvec {BuildInfo.Version}");
            return 0;
        }

        var first = 0;
        string? root = null;
        while (first < args.Length && args[first] == "--project")
        {
            if (++first == args.Length)
                throw new ArgumentException("Expected a value for --project.");
            root = args[first++];
        }
        if (first == args.Length || args[first] is "--help" or "-h" or "help")
        {
            Help();
            return 0;
        }

        if (args[first] == "daemon" && IsDaemonCommand(args, first + 1))
            return await RunDaemonCommandAsync(args, first + 1, root, ct);

        var command = args[first] is "init" or "serve" or "status" or "search" or Request.Index or "read" or "mcp"
            ? args[first++] : "search";
        using var trace = command is "status" or "search" or Request.Index
            ? TelemetryTrace.Start("client", command, "cli") : null;
        var positional = new List<string>();
        string? mode = null;
        string? consistency = null;
        int? k = null;
        var format = OutputFormat.Auto;
        var color = ColorMode.Auto;
        var chunks = false;
        var parseOptions = true;
        for (var i = first; i < args.Length; i++)
        {
            var arg = args[i];
            if (parseOptions && arg == "--") { parseOptions = false; continue; }
            if (parseOptions && arg is ("--help" or "-h"))
            {
                Help();
                return 0;
            }
            if (!parseOptions || !arg.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(arg);
                continue;
            }
            switch (arg)
            {
                case "--project": root = Value(); break;
                case "--top-k" when command == "search": k = int.Parse(Value(), CultureInfo.InvariantCulture); break;
                case "--mode" when command == "search": mode = Value(); break;
                case "--consistency" when command == "search": consistency = Value(); break;
                case "--chunk" when command == "search": chunks = true; break;
                case "--format" when command is "search" or "status" or Request.Index or "mcp":
                    format = Output.ParseFormat(Value());
                    if (command == "mcp" && format == OutputFormat.Text)
                        throw new ArgumentException("mvec mcp expects --format compact or json.");
                    break;
                case "--color" when command is "search" or "status" or Request.Index:
                    color = Output.ParseColor(Value());
                    break;
                default: throw new ArgumentException($"Unknown option for {command}: {arg}");
            }
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"Expected a value for {arg}.");
        }

        if (command == "read")
        {
            var source = SourceRange.Parse(positional);
            source.Write(new Project(root ?? Discover() ?? Environment.CurrentDirectory), Console.Out, ct);
            return 0;
        }
        if (command == "search" ? positional.Count == 0 : positional.Count != 0)
            throw new ArgumentException($"Wrong number of arguments for {command}. Run mvec --help.");
        if (chunks && format == OutputFormat.Compact)
            throw new ArgumentException("--chunk requires text or JSON output.");
        if (chunks && format == OutputFormat.Auto)
            format = OutputFormat.Text;
        var project = new Project(root ?? (command == "init" ? Environment.CurrentDirectory : Discover())
            ?? throw new InvalidOperationException("No configured mvec project in this directory or its parents. Run mvec init."));

        switch (command)
        {
            case "init":
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(project.State);
                else
                    Directory.CreateDirectory(project.State, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                using (var stream = new FileStream(project.ConfigPath, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    writer.WriteLine(Config.Template);
                Console.WriteLine(project.ConfigPath);
                return 0;
            case "serve":
                await Daemon.RunAsync(project, ct);
                return 0;
            case "mcp":
                await Mcp.RunAsync(project, format == OutputFormat.Compact, ct);
                return 0;
            case Request.Index:
            case "status":
            case "search":
                var locationsOnly = command == "search" && (format == OutputFormat.Compact ||
                    format == OutputFormat.Auto && !Console.IsOutputRedirected);
                var paths = positional.Count > 1 ? positional.Skip(1).ToArray() : null;
                var method = command == "search" ? Request.SearchMethod(paths) : command;
                var request = new Request(method, command == "search" ? positional[0] : null, k, mode,
                    LocationsOnly: locationsOnly ? true : null,
                    Consistency: consistency, Paths: paths);
                var response = await Ipc.CallAsync(project, request, ct, trace);
                var rendering = trace?.Stamp() ?? 0;
                Output.WriteCli(command, response, format, color, chunks);
                trace?.Phase("render", rendering);
                trace?.Complete(response);
                return response.Ok ? 0 : 1;
            default:
                throw new ArgumentException($"Unknown command: {command}");
        }
    }

    private static void Help() => Console.WriteLine("""
        Usage: mvec QUERY [PATH_OR_REGEX ...] [options]
               mvec <command> [--project DIR] [options]
               mvec --version
          init                  Write .mvec/config.toml
          daemon COMMAND        Start, stop, restart, inspect or follow the project's daemon
          serve                 Alias for daemon foreground
          status                Show daemon and index status
          index                 Reconcile the project and wait for the index update
          search QUERY [PATH_OR_REGEX ...]  Search files [--top-k N] [--mode exact|ann|hnsw|auto] [--consistency fresh|snapshot|auto]
          read PATH:START[-END] Print the current file's inclusive line range
          read PATH START [END] Same, with the path and lines as separate arguments
          mcp                   Serve MCP over stdio, forwarding to the daemon
        Without --project, use the nearest configured parent project.
        read paths are project-relative, or relative to the current directory outside a project.
        Commands that use the index start its background daemon as needed.
        index/search/status: --format text|compact|json, --color auto|never|always.
        Search scopes match any supplied project-relative path, subtree, or regex.
        Use path: to force a literal path and re: to force a regular expression.
        In a terminal, search shows locations and scores; --format text adds previews.
        Use --chunk to show full indexed chunks, or -- before a reserved word used as a query.
        For daemon subcommands and logs, run mvec daemon --help.
        Redirected output stays JSON by default.
        mcp: --format compact|json (default json), for tool results only.
        """);

    private static string? Discover()
    {
        for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Join(dir.FullName, ".mvec", "config.toml")))
                return dir.FullName;
        return null;
    }
}
