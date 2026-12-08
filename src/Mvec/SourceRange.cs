using System.Buffers;
using System.Globalization;
using System.Text;

namespace Mvec;

internal readonly record struct SourceRange(string Path, int Start, int End)
{
    public static SourceRange Parse(IReadOnlyList<string> args)
    {
        return args switch
        {
            [var location] when location.LastIndexOf(':') is > 0 and var split =>
                Parse(location[..split], location.AsSpan(split + 1)),
            [var path, var range] => Parse(path, range),
            [var path, var first, var last] => new SourceRange(path, Line(first), Line(last)).Validate(),
            _ => throw new ArgumentException("Expected read PATH:START[-END] or read PATH START [END].")
        };
    }

    private static SourceRange Parse(string path, ReadOnlySpan<char> range)
    {
        var dash = range.IndexOf('-');
        if (dash < 0)
        {
            var line = Line(range);
            return new(path, line, line);
        }
        return new SourceRange(path, Line(range[..dash]), Line(range[(dash + 1)..])).Validate();
    }

    private static int Line(ReadOnlySpan<char> text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var line) && line > 0
            ? line : throw new ArgumentException("Line numbers must be positive integers.");

    private SourceRange Validate() => End >= Start ? this
        : throw new ArgumentException("End line must be at or after the start line.");

    public void Write(Project project, TextWriter output, CancellationToken ct)
    {
        var fullPath = project.Resolve(Path);
        if (project.IsLink(project.Relative(fullPath)))
            throw new ArgumentException("Pass a source file inside the project, without symbolic links.");
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: true, bufferSize: 4096);
        var buffer = ArrayPool<char>.Shared.Rent(4096);
        try { Copy(reader, output, buffer, ct); }
        finally { ArrayPool<char>.Shared.Return(buffer); }
    }

    private void Copy(TextReader reader, TextWriter output, Span<char> buffer, CancellationToken ct)
    {
        long line = 1;
        var pendingCr = false;
        var wrote = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var count = reader.Read(buffer);
            if (count == 0)
                break;
            var text = buffer[..count];
            // A CR at the end of one block and LF at the start of the next are one line break.
            if (pendingCr)
            {
                var width = text[0] == '\n' ? 1 : 0;
                if (line++ == End)
                {
                    output.Write(text[..width]);
                    return;
                }
                if (line > Start && width != 0)
                {
                    output.Write(text[..width]);
                    wrote = true;
                }
                text = text[width..];
                pendingCr = false;
            }
            var from = line >= Start ? 0 : -1;
            var cursor = 0;
            while (text[cursor..].IndexOfAny('\r', '\n') is >= 0 and var newline)
            {
                cursor += newline + 1;
                if (text[cursor - 1] == '\r')
                {
                    if (cursor == text.Length)
                    {
                        pendingCr = true;
                        break;
                    }
                    if (text[cursor] == '\n')
                        cursor++;
                }
                if (line++ == End)
                {
                    output.Write(text[from..cursor]);
                    return;
                }
                if (line == Start)
                    from = cursor;
            }
            if (from >= 0 && from < text.Length)
            {
                output.Write(text[from..]);
                wrote = true;
            }
        }
        if (!wrote)
            throw new ArgumentException($"Line {Start} is past the end of {Path}.");
    }
}
