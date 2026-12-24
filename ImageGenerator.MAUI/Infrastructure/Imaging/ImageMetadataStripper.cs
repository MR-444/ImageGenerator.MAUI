using System.Buffers.Binary;

namespace ImageGenerator.MAUI.Infrastructure.Imaging;

/// <summary>
/// Removes metadata from an encoded PNG, JPEG or WebP without decoding it, so the pixels stay
/// exactly as they are. Works from a list of what an image needs in order to be drawn correctly
/// (ICC profile and other color data, transparency, animation) and drops everything else: EXIF
/// with its GPS position, XMP, IPTC, comments, embedded prompts and workflows, C2PA manifests,
/// thumbnails, and anything stored after the end of the image.
///
/// The EXIF orientation goes too, so a caller must straighten a rotated image instead.
/// </summary>
public static class ImageMetadataStripper
{
    /// <summary>True for the containers <see cref="Strip"/> understands.</summary>
    public static bool Supports(ReadOnlySpan<byte> bytes) =>
        PngTextChunkWriter.IsPng(bytes) || ImagePayloadNormalizer.IsJpeg(bytes) || IsWebp(bytes);

    /// <summary>
    /// The image without its metadata; the same array when there was none. Null when the bytes are
    /// not one of the supported containers or its structure is damaged.
    /// </summary>
    public static byte[]? Strip(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (PngTextChunkWriter.IsPng(bytes)) return StripPng(bytes);
        if (ImagePayloadNormalizer.IsJpeg(bytes)) return StripJpeg(bytes);
        return IsWebp(bytes) ? StripWebp(bytes) : null;
    }

    private static bool IsWebp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8);

    private static byte[]? StripPng(byte[] bytes)
    {
        const int signatureLength = 8;
        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, signatureLength);

        var sawPixels = false;
        var offset = signatureLength;
        while (offset + 12 <= bytes.Length)
        {
            // length(4) + type(4) + data + crc(4)
            var total = 12L + BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            if (offset + total > bytes.Length) return null;

            var type = bytes.AsSpan(offset + 4, 4);
            if (KeepsPngChunk(type)) output.Write(bytes, offset, (int)total);
            sawPixels |= type.SequenceEqual("IDAT"u8);
            offset += (int)total;

            if (type.SequenceEqual("IEND"u8))
            {
                if (!sawPixels) return null;
                return output.Length == bytes.Length ? bytes : output.ToArray();
            }
        }
        return null;
    }

    private static bool KeepsPngChunk(ReadOnlySpan<byte> type)
    {
        // An upper-case first letter marks a critical chunk: a decoder cannot do without it.
        if (type[0] is >= (byte)'A' and <= (byte)'Z') return true;

        return type.SequenceEqual("tRNS"u8) || type.SequenceEqual("iCCP"u8) || type.SequenceEqual("sRGB"u8)
            || type.SequenceEqual("gAMA"u8) || type.SequenceEqual("cHRM"u8) || type.SequenceEqual("cICP"u8)
            || type.SequenceEqual("mDCV"u8) || type.SequenceEqual("cLLI"u8) || type.SequenceEqual("sBIT"u8)
            || type.SequenceEqual("bKGD"u8) || type.SequenceEqual("hIST"u8) || type.SequenceEqual("pHYs"u8)
            || type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8);
    }

    private static byte[]? StripJpeg(byte[] bytes)
    {
        const byte startOfScan = 0xDA;
        const byte endOfImage = 0xD9;

        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, 2);

        var removed = false;
        var sawScan = false;
        var pos = 2;
        while (true)
        {
            if (pos >= bytes.Length || bytes[pos] != 0xFF) return null;
            while (pos < bytes.Length && bytes[pos] == 0xFF) pos++; // fill bytes
            if (pos >= bytes.Length) return null;
            var marker = bytes[pos++];

            if (marker == endOfImage)
            {
                if (!sawScan) return null;
                output.Write([0xFF, endOfImage]);
                // Phones append further images or a video here, with metadata of their own.
                removed |= pos < bytes.Length;
                return removed ? output.ToArray() : bytes;
            }

            // Markers without a length do not belong between segments.
            if (marker is 0x00 or 0x01 or (>= 0xD0 and <= 0xD8)) return null;
            if (pos + 2 > bytes.Length) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos, 2));
            if (length < 2 || pos + length > bytes.Length) return null;

            if (KeepsJpegSegment(marker, bytes.AsSpan(pos + 2, length - 2)))
            {
                output.Write([0xFF, marker]);
                output.Write(bytes, pos, length);
            }
            else
            {
                removed = true;
            }
            pos += length;

            if (marker != startOfScan) continue;
            sawScan = true;
            var scanEnd = EndOfScan(bytes, pos);
            if (scanEnd < 0) return null;
            output.Write(bytes, pos, scanEnd - pos);
            pos = scanEnd;
        }
    }

    private static bool KeepsJpegSegment(byte marker, ReadOnlySpan<byte> data) => marker switch
    {
        // JFIF is 14 bytes long without a thumbnail.
        0xE0 => data.Length == 14 && data.StartsWith("JFIF\0"u8),
        0xE2 => data.StartsWith("ICC_PROFILE\0"u8),
        // Adobe's segment names the color transform; without it CMYK and RGB files change color.
        0xEE => data.StartsWith("Adobe"u8),
        >= 0xE0 and <= 0xEF => false,
        0xFE => false, // comment
        _ => true
    };

    /// <summary>The offset of the marker that ends the compressed data at <paramref name="pos"/>, or -1.</summary>
    private static int EndOfScan(byte[] bytes, int pos)
    {
        while (true)
        {
            var next = bytes.AsSpan(pos).IndexOf((byte)0xFF);
            if (next < 0 || pos + next + 1 >= bytes.Length) return -1;
            pos += next;
            switch (bytes[pos + 1])
            {
                // An escaped 0xFF, or a restart marker: both are part of the data.
                case 0x00 or (>= 0xD0 and <= 0xD7):
                    pos += 2;
                    break;
                case 0xFF:
                    pos++;
                    break;
                default:
                    return pos;
            }
        }
    }

    private static byte[]? StripWebp(byte[] bytes)
    {
        const int headerLength = 12;
        const byte exifAndXmpFlags = 0x08 | 0x04;

        var riffEnd = 8L + BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        if (riffEnd > bytes.Length) return null;

        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes, 0, headerLength);

        var removed = riffEnd < bytes.Length;
        var sawPixels = false;
        var offset = headerLength;
        while (offset + 8 <= riffEnd)
        {
            var type = bytes.AsSpan(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            if (offset + 8 + (long)size > riffEnd) return null;
            // Chunks are padded to an even length; some writers leave out the last padding byte.
            var total = (int)Math.Min(8 + (long)size + (size & 1), riffEnd - offset);

            if (type.SequenceEqual("VP8X"u8) && size > 0)
            {
                var chunk = bytes.AsSpan(offset, total).ToArray();
                removed |= (chunk[8] & exifAndXmpFlags) != 0;
                chunk[8] &= unchecked((byte)~exifAndXmpFlags);
                output.Write(chunk);
            }
            else if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8) || type.SequenceEqual("ANMF"u8))
            {
                sawPixels = true;
                output.Write(bytes, offset, total);
            }
            else if (type.SequenceEqual("ALPH"u8) || type.SequenceEqual("ANIM"u8) || type.SequenceEqual("ICCP"u8))
            {
                output.Write(bytes, offset, total);
            }
            else
            {
                removed = true;
            }
            offset += total;
        }

        if (!sawPixels) return null;
        if (!removed) return bytes;

        var stripped = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(stripped.AsSpan(4, 4), (uint)(stripped.Length - 8));
        return stripped;
    }
}
