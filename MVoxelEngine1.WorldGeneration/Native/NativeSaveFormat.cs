using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using MVoxelEngine1.Infrastructure.Models.Generation;

namespace MVoxelEngine1.WorldGeneration.Native;

internal static class NativeSaveFormat
{
    internal const ushort QuadVersion = 1;
    internal const ushort ChunkVersion = 1;

    internal const int MagicSize = 4;
    internal const int VersionOffset = MagicSize;
    private const int ReservedOffset = VersionOffset + sizeof(ushort);

    private const int QuadBatchXOffset = ReservedOffset + sizeof(ushort);
    private const int QuadBatchZOffset = QuadBatchXOffset + sizeof(int);
    private const int QuadChunkCountOffset = QuadBatchZOffset + sizeof(int);
    internal const int QuadHeaderSize = QuadChunkCountOffset + sizeof(int);

    private const int RecordChunkXOffset = 0;
    private const int RecordChunkYOffset = RecordChunkXOffset + sizeof(int);
    private const int RecordChunkZOffset = RecordChunkYOffset + sizeof(int);
    private const int RecordPayloadLengthOffset = RecordChunkZOffset + sizeof(int);
    internal const int ChunkRecordHeaderSize = RecordPayloadLengthOffset + sizeof(int);

    internal const int ChunkXOffset = ReservedOffset + sizeof(ushort);
    internal const int ChunkYOffset = ChunkXOffset + sizeof(int);
    internal const int ChunkZOffset = ChunkYOffset + sizeof(int);
    internal const int ChunkSectionCountXOffset = ChunkZOffset + sizeof(int);
    internal const int ChunkSectionCountYOffset = ChunkSectionCountXOffset + sizeof(int);
    internal const int ChunkSectionCountZOffset = ChunkSectionCountYOffset + sizeof(int);
    internal const int ChunkSectionsPerChunkOffset = ChunkSectionCountZOffset + sizeof(int);
    internal const int ChunkHeaderSize = ChunkSectionsPerChunkOffset + sizeof(int);

    internal const int SectionPayloadLengthOffset = sizeof(byte);
    internal const int SectionRecordHeaderSize = SectionPayloadLengthOffset + sizeof(ushort);
    // Three block counts, one reserved integer and the flags byte.
    internal const int MinimumSectionPayloadSize = 3 * sizeof(ushort) + sizeof(int) + sizeof(byte);

    internal const int FooterMagicSize = 3;
    internal const int FooterTemperatureOffset = FooterMagicSize;
    internal const int FooterHumidityOffset = FooterTemperatureOffset + sizeof(float);
    // The humidity is followed by the chunk flags, the face flags, two reserved bytes and the uniform block identifier.
    internal const int FooterSize = FooterHumidityOffset + sizeof(float) + sizeof(uint) + 3 * sizeof(byte) + sizeof(ushort);

    internal static ReadOnlySpan<byte> QuadMagic => "MVQH"u8;
    internal static ReadOnlySpan<byte> ChunkMagic => "MVCH"u8;
    internal static ReadOnlySpan<byte> FooterMagic => "CMD"u8;

    internal static string QuadFileName(int batchX, int batchZ) => string.Create(CultureInfo.InvariantCulture, $"quad{batchX}x{batchZ}.bin");

    internal static bool TryReadQuadFileName(string fileName, out int batchX, out int batchZ)
    {
        batchX = 0;
        batchZ = 0;
        if (!fileName.StartsWith("quad", StringComparison.OrdinalIgnoreCase) || !fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            return false;
        ReadOnlySpan<char> position = fileName.AsSpan()["quad".Length..^".bin".Length];
        int separator = position.IndexOfAny('x', 'X');
        return separator >= 0 &&
            int.TryParse(position[..separator], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out batchX) &&
            int.TryParse(position[(separator + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out batchZ);
    }

    internal static int PackedWordCount(int bitsPerIndex) => checked((VoxelSection.VoxelCount * bitsPerIndex + 31) / 32);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct QuadHeader(bool IsSupported, int BatchX, int BatchZ, int ChunkCount)
    {
        internal static QuadHeader Read(ReadOnlySpan<byte> bytes) => new(
            bytes[..MagicSize].SequenceEqual(QuadMagic) && BinaryPrimitives.ReadUInt16LittleEndian(bytes[VersionOffset..]) == QuadVersion,
            BinaryPrimitives.ReadInt32LittleEndian(bytes[QuadBatchXOffset..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[QuadBatchZOffset..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[QuadChunkCountOffset..]));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct ChunkRecordHeader(int ChunkX, int ChunkY, int ChunkZ, int PayloadLength)
    {
        internal static ChunkRecordHeader Read(ReadOnlySpan<byte> bytes) => new(
            BinaryPrimitives.ReadInt32LittleEndian(bytes[RecordChunkXOffset..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[RecordChunkYOffset..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[RecordChunkZOffset..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[RecordPayloadLengthOffset..]));
    }
}
