using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using AeroGuard.Business.Media;

namespace AeroGuard.Api.Tests.Support;

/// <summary>
/// SYNTHETIC test media generated in memory. These are NOT drone recordings and prove nothing about real
/// capture quality; they exercise byte-level detection, structure validation, hashing and storage only.
/// </summary>
public static class SyntheticMedia
{
    /// <summary>A real, decodable PNG (valid zlib stream and CRCs), 1x1 by default. The seed makes the bytes unique.</summary>
    public static byte[] Png(byte seed = 0, int width = 1, int height = 1)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // truecolour RGB
        WriteChunk(ms, "IHDR", ihdr);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
            for (var y = 0; y < height; y++)
            {
                z.WriteByte(0x00); // filter byte per scanline
                for (var x = 0; x < width; x++)
                    z.Write([(byte)(seed + x + y), (byte)(seed * 7 + x), (byte)(255 - seed - y)]);
            }
        WriteChunk(ms, "IDAT", raw.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    /// <summary>Structurally valid JPEG framing (SOI ... EOI). Not a decodable picture.</summary>
    public static byte[] JpegStructure(byte seed = 0) =>
        [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. Encoding.ASCII.GetBytes("JFIF"), 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, seed, 0xFF, 0xD9];

    /// <summary>Structurally valid ISO BMFF (ftyp + moov + mdat) container. Not playable video.</summary>
    public static byte[] Mp4Structure(int payloadBytes = 64, byte seed = 0, string brand = "isom")
    {
        using var ms = new MemoryStream();
        WriteBox(ms, "ftyp", [.. Encoding.ASCII.GetBytes(brand), 0, 0, 0, 0, .. Encoding.ASCII.GetBytes(brand)]);
        WriteBox(ms, "moov", []);
        WriteBox(ms, "mdat", Enumerable.Repeat(seed, payloadBytes).ToArray());
        return ms.ToArray();
    }

    /// <summary>MP4 whose mdat box claims more bytes than the file contains (simulated truncated transfer).</summary>
    public static byte[] TruncatedMp4()
    {
        var bytes = Mp4Structure(64);
        return bytes[..^20];
    }

    private static void WriteBox(Stream s, string type, byte[] payload)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(8 + payload.Length));
        Encoding.ASCII.GetBytes(type, header.AsSpan(4));
        s.Write(header);
        s.Write(payload);
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        s.Write(length);
        var typeAndData = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        s.Write(typeAndData);
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typeAndData));
        s.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}

/// <summary>
/// SYNTHETIC test double for IVideoFrameExtractor: writes N generated PNGs at interval timestamps.
/// Used only to test the persistence pipeline (timestamps, hashing, retries); it is not a real decoder.
/// </summary>
public class SyntheticFrameExtractor(int frameCount = 3) : IVideoFrameExtractor
{
    public string EngineName => "synthetic-test";
    public bool IsAvailable => true;

    public async Task<IReadOnlyList<ExtractedFrame>> ExtractAsync(string videoPath, int intervalMs, string outputDirectory, CancellationToken ct)
    {
        Assert.True(File.Exists(videoPath));
        var frames = new List<ExtractedFrame>();
        for (var i = 0; i < frameCount; i++)
        {
            var path = Path.Combine(outputDirectory, $"frame_{i + 1:D6}.png");
            await File.WriteAllBytesAsync(path, SyntheticMedia.Png((byte)(i + 1)), ct);
            frames.Add(new ExtractedFrame(i, (long)i * intervalMs, path));
        }
        return frames;
    }
}
