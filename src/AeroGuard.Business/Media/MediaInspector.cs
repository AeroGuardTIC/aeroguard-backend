using System.Buffers.Binary;
using System.Text;
using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Media;

public record MediaFormat(MediaKind Kind, string ContentType, string Extension);

/// <summary>
/// Identifies media by its actual bytes (never by file name or client Content-Type) and checks the container
/// structure so truncated/corrupted files are rejected. Accepted: JPEG, PNG (D27) and MP4/MOV video.
/// </summary>
public static class MediaInspector
{
    public const int HeaderLength = 16;

    public static readonly MediaFormat Jpeg = new(MediaKind.Image, "image/jpeg", ".jpg");
    public static readonly MediaFormat Png = new(MediaKind.Image, "image/png", ".png");
    public static readonly MediaFormat Mp4 = new(MediaKind.Video, "video/mp4", ".mp4");
    public static readonly MediaFormat Mov = new(MediaKind.Video, "video/quicktime", ".mov");

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static MediaFormat? Detect(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return Jpeg;
        if (header.Length >= 8 && header[..8].SequenceEqual(PngSignature))
            return Png;
        if (header.Length >= 12 && Ascii(header.Slice(4, 4)) == "ftyp")
            return Ascii(header.Slice(8, 4)) == "qt  " ? Mov : Mp4;
        return null;
    }

    /// <summary>Returns null when the structure is valid, otherwise a safe error message.</summary>
    public static string? ValidateStructure(Stream file, MediaFormat format)
    {
        file.Position = 0;
        var error = format switch
        {
            _ when format == Jpeg => ValidateJpeg(file),
            _ when format == Png => ValidatePng(file),
            _ => ValidateIsoBmff(file),
        };
        file.Position = 0;
        return error;
    }

    private static string? ValidateJpeg(Stream file)
    {
        if (file.Length < 4)
            return "JPEG file is truncated.";
        // End-of-image marker, tolerating up to 1 KB of trailing zero padding written by some cameras.
        var tailLength = (int)Math.Min(file.Length, 1024 + 2);
        var tail = ReadAt(file, file.Length - tailLength, tailLength);
        var end = tail.Length;
        while (end > 2 && tail[end - 1] == 0x00)
            end--;
        return end >= 2 && tail[end - 2] == 0xFF && tail[end - 1] == 0xD9 ? null : "JPEG file is truncated or corrupted (no end-of-image marker).";
    }

    private static string? ValidatePng(Stream file)
    {
        if (file.Length < 8 + 25 + 12)
            return "PNG file is truncated.";
        var head = ReadAt(file, 8, 8);
        if (BinaryPrimitives.ReadUInt32BigEndian(head) != 13 || Ascii(head.AsSpan(4, 4)) != "IHDR")
            return "PNG file is corrupted (missing IHDR).";
        var tail = ReadAt(file, file.Length - 12, 12);
        return BinaryPrimitives.ReadUInt32BigEndian(tail) == 0 && Ascii(tail.AsSpan(4, 4)) == "IEND"
            ? null : "PNG file is truncated or corrupted (missing IEND).";
    }

    /// <summary>Walks ISO base-media top-level boxes: sizes must tile the file exactly; ftyp, moov and mdat required.</summary>
    private static string? ValidateIsoBmff(Stream file)
    {
        long position = 0;
        bool first = true, hasMoov = false, hasMdat = false;
        while (position < file.Length)
        {
            if (file.Length - position < 8)
                return "Video container is truncated.";
            var header = ReadAt(file, position, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Ascii(header.AsSpan(4, 4));
            var headerSize = 8L;
            if (size == 1)
            {
                if (file.Length - position < 16)
                    return "Video container is truncated.";
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(ReadAt(file, position + 8, 8));
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = file.Length - position; // box extends to end of file
            }

            if (size < headerSize || position + size > file.Length)
                return "Video container is truncated or corrupted.";
            if (first && type != "ftyp")
                return "Video container must start with an ftyp box.";

            hasMoov |= type == "moov";
            hasMdat |= type == "mdat";
            first = false;
            position += size;
        }
        return hasMoov && hasMdat ? null : "Video container is incomplete (moov/mdat missing).";
    }

    private static byte[] ReadAt(Stream file, long offset, int count)
    {
        var buffer = new byte[count];
        file.Position = offset;
        file.ReadExactly(buffer);
        return buffer;
    }

    private static string Ascii(ReadOnlySpan<byte> bytes) => Encoding.ASCII.GetString(bytes);
}
