using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace Laqta.Core;

/// <summary>Reads a clip's length from its MP4 header (moov/mvhd) without running FFmpeg.</summary>
public static class Mp4Info
{
    private static readonly ConcurrentDictionary<string, double> Cache = new();

    /// <summary>Length in seconds, or 0 when it cannot be read.</summary>
    public static double Duration(FileInfo f)
    {
        var key = f.FullName + "|" + f.LastWriteTimeUtc.Ticks + "|" + f.Length;
        if (Cache.TryGetValue(key, out var d)) return d;
        d = 0;
        try
        {
            using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            var moov = FindBox(fs, 0, fs.Length, "moov");
            if (moov is { } m)
            {
                var mvhd = FindBox(fs, m.Body, m.End, "mvhd");
                if (mvhd is { } h) d = ReadMvhd(fs, h.Body);
            }
        }
        catch { d = 0; }
        if (Cache.Count > 5000) Cache.Clear();
        Cache[key] = d;
        return d;
    }

    private readonly record struct Box(long Body, long End);

    private static Box? FindBox(FileStream fs, long from, long to, string type)
    {
        Span<byte> head = stackalloc byte[16];
        long pos = from;
        while (pos + 8 <= to)
        {
            fs.Position = pos;
            if (fs.Read(head[..8]) < 8) return null;
            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            int headLen = 8;
            if (size == 1)
            {
                if (fs.Read(head.Slice(8, 8)) < 8) return null;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(head.Slice(8, 8));
                headLen = 16;
            }
            else if (size == 0) size = to - pos;
            if (size < headLen) return null;
            var name = System.Text.Encoding.ASCII.GetString(head.Slice(4, 4));
            if (name == type) return new Box(pos + headLen, Math.Min(pos + size, to));
            pos += size;
        }
        return null;
    }

    private static double ReadMvhd(FileStream fs, long body)
    {
        Span<byte> b = stackalloc byte[32];
        fs.Position = body;
        if (fs.Read(b) < 32) return 0;
        int version = b[0];
        uint timescale;
        ulong duration;
        if (version == 1)
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(b.Slice(20, 4));
            duration = BinaryPrimitives.ReadUInt64BigEndian(b.Slice(24, 8));
        }
        else
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(b.Slice(12, 4));
            duration = BinaryPrimitives.ReadUInt32BigEndian(b.Slice(16, 4));
        }
        return timescale == 0 ? 0 : Math.Round(duration / (double)timescale, 2);
    }
}
