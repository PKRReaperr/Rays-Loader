using System.Buffers.Binary;

namespace RaysLoader.Services;

/// <summary>Reads the size of a PNG or JPEG image from its first bytes, so that a huge one is never decoded.</summary>
internal static class PreviewImageHeader
{
    private static ReadOnlySpan<byte> PngStart => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];

    /// <summary>Returns null for any other format, and for a header that cannot be read.</summary>
    public static (long Width, long Height)? ReadSize(ReadOnlySpan<byte> image) =>
        image.StartsWith(PngStart) && image.Length >= 24
            ? (BinaryPrimitives.ReadUInt32BigEndian(image[16..]), BinaryPrimitives.ReadUInt32BigEndian(image[20..]))
            : ReadJpegSize(image);

    private static (long Width, long Height)? ReadJpegSize(ReadOnlySpan<byte> image)
    {
        if (!image.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8])) return null;

        // Segments follow each other until the frame header, which comes before any image data.
        for (var position = 2; position + 4 <= image.Length;)
        {
            if (image[position] != 0xFF) return null;
            var marker = image[position + 1];
            if (marker == 0xFF)
            {
                // Padding.
                position++;
                continue;
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(image[(position + 2)..]);
            // C4, C8 and CC are in the range of the frame headers but are something else.
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                return length >= 7 && position + 9 <= image.Length
                    ? (BinaryPrimitives.ReadUInt16BigEndian(image[(position + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(image[(position + 5)..]))
                    : null;
            }

            if (marker is 0xD9 or 0xDA || length < 2) return null;
            position += 2 + length;
        }

        return null;
    }
}
