using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Clast.Sketches.Tests;

/// <summary>
/// A minimal reader for Apache Iceberg Puffin files, just enough to pull the
/// theta blobs out of the fixtures. Supports only uncompressed footers and
/// blobs, which is what Iceberg writes for theta sketches by default.
/// </summary>
/// <remarks>
/// Layout (https://iceberg.apache.org/puffin-spec/): <c>Magic Blob* Footer</c>,
/// where the footer is <c>Magic FooterPayload PayloadSize Flags Magic</c>,
/// <c>PayloadSize</c> and <c>Flags</c> are little-endian int32s, and the
/// payload is UTF-8 JSON describing each blob's offset and length.
/// </remarks>
internal sealed class PuffinFile
{
    private static readonly byte[] Magic = [0x50, 0x46, 0x41, 0x31]; // "PFA1"
    private const int FooterStructLength = 4 + 4 + 4; // payload size, flags, magic

    private PuffinFile(IReadOnlyList<PuffinBlob> blobs, IReadOnlyDictionary<string, string> properties)
    {
        Blobs = blobs;
        Properties = properties;
    }

    public IReadOnlyList<PuffinBlob> Blobs { get; }

    public IReadOnlyDictionary<string, string> Properties { get; }

    public static PuffinFile Read(byte[] file)
    {
        if (file.Length < 2 * Magic.Length + FooterStructLength)
        {
            throw new InvalidDataException("Too short to be a Puffin file.");
        }
        CheckMagic(file, 0);
        CheckMagic(file, file.Length - Magic.Length);

        int flagsOffset = file.Length - Magic.Length - 4;
        int flags = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(flagsOffset, 4));
        if ((flags & 1) != 0)
        {
            throw new NotSupportedException("Compressed Puffin footers are not supported.");
        }

        int payloadSize = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(flagsOffset - 4, 4));
        int payloadOffset = file.Length - FooterStructLength - payloadSize;
        CheckMagic(file, payloadOffset - Magic.Length);

        using var footer = JsonDocument.Parse(Encoding.UTF8.GetString(file, payloadOffset, payloadSize));
        var blobs = new List<PuffinBlob>();
        foreach (JsonElement blob in footer.RootElement.GetProperty("blobs").EnumerateArray())
        {
            if (blob.TryGetProperty("compression-codec", out JsonElement codec)
                && codec.ValueKind != JsonValueKind.Null)
            {
                throw new NotSupportedException($"Compressed Puffin blobs ({codec}) are not supported.");
            }

            int offset = checked((int)blob.GetProperty("offset").GetInt64());
            int length = checked((int)blob.GetProperty("length").GetInt64());
            blobs.Add(new PuffinBlob(
                blob.GetProperty("type").GetString()!,
                blob.GetProperty("fields").EnumerateArray().Select(f => f.GetInt32()).ToArray(),
                blob.GetProperty("snapshot-id").GetInt64(),
                blob.GetProperty("sequence-number").GetInt64(),
                file.AsSpan(offset, length).ToArray(),
                ReadProperties(blob)));
        }

        return new PuffinFile(blobs, ReadProperties(footer.RootElement));
    }

    private static Dictionary<string, string> ReadProperties(JsonElement element)
    {
        var properties = new Dictionary<string, string>();
        if (element.TryGetProperty("properties", out JsonElement map))
        {
            foreach (JsonProperty property in map.EnumerateObject())
            {
                properties[property.Name] = property.Value.GetString()!;
            }
        }
        return properties;
    }

    private static void CheckMagic(byte[] file, int offset)
    {
        if (offset < 0 || !file.AsSpan(offset, Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidDataException($"Missing Puffin magic at offset {offset}.");
        }
    }
}

internal sealed record PuffinBlob(
    string Type,
    int[] Fields,
    long SnapshotId,
    long SequenceNumber,
    byte[] Data,
    IReadOnlyDictionary<string, string> Properties);
