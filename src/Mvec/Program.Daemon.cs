using System.Globalization;
using System.Text.Json;

namespace Mvec;

internal static partial class Program
{
    private static bool IsDaemonCommand(string[] args, int index)
    {
        while (index + 1 < args.Length && args[index] == "--project")
            index += 2;
        return index < args.Length && (args[index] is "--help" or "-h" or "help" || IsDaemonAction(args[index]));
    }

    private static bool IsDaemonAction(string arg) =>
        arg is "start" or "stop" or "restart" or "status" or "logs" or "foreground";

    private static async Task<int> RunDaemonCommandAsync(string[] args, int first, string? root, CancellationToken ct)
    {
        string? command = null;
        var format = OutputFormat.Auto;
        int? lines = null;
        var follow = false;
        var hold = false;
        for (var i = first; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--help" or "-h" or "help":
                    DaemonHelp();
                    return 0;
                case "--project": root = Value(); break;
                case "--format": format = DaemonFormat(Value()); break;
                case "--lines" or "-n": lines = LogLines(Value()); break;
                case "--follow" or "-f": follow = true; break;
                case "--hold": hold = true; break;
                case var action when command is null && IsDaemonAction(action):
                    command = action;
                    break;
                default: throw new ArgumentException($"Unexpected daemon argument: {arg}. Run mvec daemon --help.");
            }
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"Expected a value for {arg}.");
        }

        if (command is null)
        {
            DaemonHelp();
            return 0;
        }
        if (command != "logs" && (lines.HasValue || follow))
            throw new ArgumentException("--lines and --follow apply to daemon logs.");
        if (hold && command != "stop")
            throw new ArgumentException("--hold applies to daemon stop.");
        if (command is ("logs" or "foreground") && format != OutputFormat.Auto)
            throw new ArgumentException("--format applies to daemon start, stop, restart and status.");
        var project = new Project(root ?? Discover()
            ?? throw new InvalidOperationException("No configured mvec project in this directory or its parents. Run mvec init."));
        switch (command)
        {
            case "foreground":
                await Daemon.RunAsync(project, ct);
                return 0;
            case "logs":
                using (var output = Console.OpenStandardOutput())
                    await DaemonLogs.WriteAsync(project.DaemonLog, output, lines ?? 20, follow, ct);
                return 0;
        }
        var state = command switch
        {
            "start" => await DaemonControl.StartAsync(project, ct),
            "stop" => await DaemonControl.StopAsync(project, ct, hold),
            "restart" => await DaemonControl.RestartAsync(project, ct),
            _ => await DaemonControl.StatusAsync(project, ct)
        };
        if (format == OutputFormat.Json || (format == OutputFormat.Auto && Console.IsOutputRedirected))
        {
            var reply = Reply.From(state, Wire.Default.DaemonLifecycle);
            Console.WriteLine(JsonSerializer.Serialize(reply, Wire.Default.Reply));
        }
        else
        {
            var mode = state.Background is { } background ? background ? ", background" : ", foreground" : "";
            var process = state.Pid is { } pid ? FormattableString.Invariant($" (PID {pid}{mode})") : "";
            var autostart = state.AutoStart ? "" : " (auto-start held)";
            Console.WriteLine($"Daemon {state.State}{process}{autostart}");
        }
        return 0;
    }

    private static OutputFormat DaemonFormat(string value) => value switch
    {
        "text" => OutputFormat.Text,
        "json" => OutputFormat.Json,
        _ => throw new ArgumentException("Expected --format text or json.")
    };

    private static int LogLines(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var lines)
            ? lines : throw new ArgumentException("Expected a non-negative integer for --lines.");

    private static void DaemonHelp() => Console.WriteLine("""
        Usage: mvec daemon COMMAND [--project DIR] [options]
          start       Start the background daemon or report the running instance
          stop        Ask the daemon to drain and wait for it to stop [--hold]
          restart     Stop the existing daemon and start a background instance
          status      Inspect the daemon without starting it
          logs        Print background daemon logs [--lines N|-n N] [--follow|-f]
          foreground  Run the daemon in this terminal (also mvec serve)
        start/stop/restart/status: --format text|json (redirected output defaults to JSON).
        stop --hold disables automatic starts until an explicit start, restart or foreground launch.
        logs prints the last 20 lines by default.
        Use mvec -- daemon to search for the literal word.
        """);
}
