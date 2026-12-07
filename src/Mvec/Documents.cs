using System.Buffers;
using System.Text;

namespace Mvec;

internal sealed record Document(string Path, string Hash, string Text)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16Le = new(false, false, true);
    private static readonly UnicodeEncoding Utf16Be = new(true, false, true);
    // Unicode category Cc, excluding the whitespace accepted in source files.
    private static readonly SearchValues<char> Controls = SearchValues.Create(
        "\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u000b\u000e\u000f" +
        "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001a\u001b\u001c\u001d\u001e\u001f" +
        "\u007f\u0080\u0081\u0082\u0083\u0084\u0085\u0086\u0087\u0088\u0089\u008a\u008b\u008c\u008d\u008e\u008f" +
        "\u0090\u0091\u0092\u0093\u0094\u0095\u0096\u0097\u0098\u0099\u009a\u009b\u009c\u009d\u009e\u009f");

    public static Document? Read(Project project, string relative, int maxBytes) =>
        Read(project, relative, maxBytes, expectedHash: null, out _);

    public static bool Matches(Project project, string relative, int maxBytes, string? hash)
    {
        if (hash is null)
            return Read(project, relative, maxBytes) is null;
        Read(project, relative, maxBytes, hash, out var matches, hashOnly: true);
        return matches;
    }

    public static Document? Read(Project project, string relative, int maxBytes, string? expectedHash,
        out bool unchanged) => Read(project, relative, maxBytes, expectedHash, out unchanged, hashOnly: false);

    private static Document? Read(Project project, string relative, int maxBytes, string? expectedHash,
        out bool unchanged, bool hashOnly)
    {
        unchanged = false;
        var fullPath = project.Resolve(relative);
        try
        {
            var parent = relative.LastIndexOf('/');
            if ((parent >= 0 && project.IsLink(relative[..parent]))
                || (File.GetAttributes(fullPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return null;
            using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            var length = file.Length;
            return length > maxBytes ? null : Read(file, relative, (int)length, expectedHash, out unchanged, hashOnly);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static Document? Read(FileStream file, string relative, int length, string? expectedHash,
        out bool unchanged, bool hashOnly)
    {
        byte[]? rented = null;
        // Keep the shared pool from retaining large one-off files.
        Span<byte> bytes = length <= 4096 ? stackalloc byte[length]
            : length <= 1024 * 1024 ? (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length)
            : GC.AllocateUninitializedArray<byte>(length);
        try
        {
            if (file.ReadAtLeast(bytes, length, throwOnEndOfStream: false) != length || file.ReadByte() != -1)
                throw new IOException($"File changed while reading: {relative}");
            var hash = expectedHash is null ? null : Mvec.Hash.OfBytes(bytes);
            unchanged = hash is not null && hash == expectedHash;
            if (hashOnly || unchanged)
                return null;
            var text = Decode(bytes);
            return text is null ? null : new(relative, hash ?? Mvec.Hash.OfBytes(bytes), text);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string? Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var text = bytes switch
            {
                [0xef, 0xbb, 0xbf, ..] => Utf8.GetString(bytes[3..]),
                [0xff, 0xfe, ..] => Utf16Le.GetString(bytes[2..]),
                [0xfe, 0xff, ..] => Utf16Be.GetString(bytes[2..]),
                _ => Utf8.GetString(bytes)
            };
            return text.AsSpan().ContainsAny(Controls) ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }

    public IEnumerable<Chunk> Chunks(int size)
    {
        var line = 1;
        for (var start = 0; start < Text.Length;)
        {
            var end = start + Math.Min(size, Text.Length - start);
            if (end < Text.Length)
            {
                var newline = Text.AsSpan(start, end - start).LastIndexOfAny('\r', '\n');
                if (newline >= size / 2)
                    end = start + newline + 1;
                if (end < Text.Length && (char.IsLowSurrogate(Text[end]) || (Text[end - 1] == '\r' && Text[end] == '\n')))
                    end++;
            }
            var startLine = line;
            var length = end - start;
            line += CountLineBreaks(Text.AsSpan(start, length));
            var endLine = line - (Text[end - 1] is '\r' or '\n' ? 1 : 0);
            if (!Text.AsSpan(start, length).IsWhiteSpace())
            {
                var text = Text.Substring(start, length);
                yield return new(Mvec.Hash.OfText(text), text, start, end, startLine, endLine);
            }
            start = end;
        }
    }

    private static int CountLineBreaks(ReadOnlySpan<char> text)
    {
        var count = 0;
        for (var newline = text.IndexOfAny('\r', '\n'); newline >= 0; newline = text.IndexOfAny('\r', '\n'))
        {
            var width = text[newline] == '\r' && newline + 1 < text.Length && text[newline + 1] == '\n' ? 2 : 1;
            text = text[(newline + width)..];
            count++;
        }
        return count;
    }
}

internal sealed record Chunk(string Hash, string Text, int StartOffset, int EndOffset, int StartLine, int EndLine);
