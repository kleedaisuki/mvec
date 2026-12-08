using System.Buffers;

namespace Mvec;

internal static class DaemonLogs
{
    public static async Task WriteAsync(string path, Stream output, int lines, bool follow, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var anchor = follow ? new byte[64] : [];
        var anchorLength = 0;
        var offset = 0L;
        var initial = true;
        try
        {
            do
            {
                using (var file = Open(path))
                {
                    if (file is null)
                    {
                        if (!follow)
                            throw new FileNotFoundException($"No daemon log at {path}. Start the background daemon to create it.", path);
                        offset = 0;
                        anchorLength = 0;
                    }
                    else
                    {
                        var end = file.Length;
                        if (initial)
                            offset = TailOffset(file, end, lines, buffer, ct);
                        // Opening each poll sees replacements. The anchor also catches a truncate
                        // followed by a rewrite larger than the old offset between polls.
                        else if (end < offset || !Matches(file, offset, anchor.AsSpan(0, anchorLength), buffer))
                        {
                            offset = 0;
                            anchorLength = 0;
                        }
                        var previous = offset;
                        offset = await CopyAsync(file, output, offset, end, buffer, ct);
                        if (follow && (offset != previous || initial))
                        {
                            anchorLength = (int)Math.Min(offset, anchor.Length);
                            file.Position = offset - anchorLength;
                            if (file.ReadAtLeast(anchor.AsSpan(0, anchorLength), anchorLength, throwOnEndOfStream: false) != anchorLength)
                                anchorLength = 0;
                        }
                        await output.FlushAsync(ct);
                    }
                }
                initial = false;
                if (follow)
                    await Task.Delay(150, ct);
            } while (follow);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static FileStream? Open(string path)
    {
        try
        {
            return new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.Asynchronous);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static long TailOffset(FileStream file, long end, int lines, Span<byte> buffer, CancellationToken ct)
    {
        if (lines == 0 || end == 0)
            return end;
        file.Position = end - 1;
        if (file.ReadByte() == '\n')
            end--;
        while (end > 0)
        {
            ct.ThrowIfCancellationRequested();
            var start = Math.Max(0, end - buffer.Length);
            var block = buffer[..(int)(end - start)];
            file.Position = start;
            block = block[..file.ReadAtLeast(block, block.Length, throwOnEndOfStream: false)];
            while (block.LastIndexOf((byte)'\n') is >= 0 and var newline)
            {
                if (--lines == 0)
                    return start + newline + 1;
                block = block[..newline];
            }
            end = start;
        }
        return 0;
    }

    private static bool Matches(FileStream file, long offset, ReadOnlySpan<byte> anchor, Span<byte> buffer)
    {
        if (anchor.IsEmpty)
            return true;
        file.Position = offset - anchor.Length;
        var target = buffer[..anchor.Length];
        return file.ReadAtLeast(target, target.Length, throwOnEndOfStream: false) == target.Length
            && target.SequenceEqual(anchor);
    }

    private static async Task<long> CopyAsync(FileStream file, Stream output, long offset, long end, byte[] buffer,
        CancellationToken ct)
    {
        file.Position = offset;
        while (offset < end)
        {
            var block = buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - offset));
            var read = await file.ReadAsync(block, ct);
            if (read == 0)
                break;
            await output.WriteAsync(block[..read], ct);
            offset += read;
        }
        return offset;
    }
}
