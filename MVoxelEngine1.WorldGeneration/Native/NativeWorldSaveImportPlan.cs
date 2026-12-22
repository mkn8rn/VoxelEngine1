using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using MVoxelEngine1.Infrastructure.Loaders;
using MVoxelEngine1.Infrastructure.Models;
using MVoxelEngine1.Infrastructure.Models.Generation;
using MVoxelEngine1.WorldGeneration.Terrain;
using Supprocom.NativeAllocationManagement;

namespace MVoxelEngine1.WorldGeneration.Native;

internal sealed partial class NativeWorldSaveImportPlan
{
    private readonly SavedFile[] files;
    private readonly SavedChunkDescriptor[] savedChunks;
    private readonly NativeLeaseAction<byte> validateChunkAction;
    private readonly NativeLeaseAction<byte> importChunkAction;
    private readonly int sectionCountX;
    private readonly int sectionCountY;
    private readonly int sectionCountZ;
    private byte[]? pendingPayload;
    private int pendingChunkX;
    private int pendingChunkY;
    private int pendingChunkZ;
    private bool pendingImportSucceeded;
    private bool pendingValidationSucceeded;

    private NativeWorldSaveImportPlan(
        SavedFile[] files,
        int sectionCountX,
        int sectionCountY,
        int sectionCountZ,
        int chunkCount,
        int sectionCount,
        int rawSectionCount,
        int paletteCount,
        int packedWordCount,
        SavedChunkDescriptor[] savedChunks)
    {
        this.files = files;
        this.savedChunks = savedChunks;
        this.sectionCountX = sectionCountX;
        this.sectionCountY = sectionCountY;
        this.sectionCountZ = sectionCountZ;
        ChunkCount = chunkCount;
        SectionCount = sectionCount;
        RawSectionCount = rawSectionCount;
        PaletteCount = paletteCount;
        PackedWordCount = packedWordCount;
        validateChunkAction = ValidatePendingChunk;
        importChunkAction = ImportPendingChunk;
        reserveSavedChunksAction = ReserveSavedChunksCore;
        selectSavedChunksAction = SelectSavedChunksCore;
        selectBlockSourceAction = SelectBlockSourceCore;
        captureSourceAction = CaptureSourceCore;
        rollbackSourceImportsAction = RollbackSourceImportsCore;
        savedCandidates = new int[chunkCount];
        savedStreams = new FileStream?[files.Length];
    }

    internal int ChunkCount { get; }

    internal int SectionCount { get; }

    internal int RawSectionCount { get; }

    internal int PaletteCount { get; }

    internal int PackedWordCount { get; }

    internal bool HasSavedChunks => ChunkCount != 0;

    internal static NativeWorldSaveImportPlan Create(
        string quadsDirectory,
        GameSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(quadsDirectory);
        ArgumentNullException.ThrowIfNull(settings);

        int preparedSectionCountX = DivideRoundUp(
            settings.chunkMaxX,
            VoxelSection.Size);
        int preparedSectionCountY = DivideRoundUp(
            settings.chunkMaxY,
            VoxelSection.Size);
        int preparedSectionCountZ = DivideRoundUp(
            settings.chunkMaxZ,
            VoxelSection.Size);
        return CompleteCreatePhase(quadsDirectory, preparedSectionCountX, preparedSectionCountY, preparedSectionCountZ);
    }

    internal void Import(NativeGtrtSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!HasSavedChunks)
            return;

        var streams = new FileStream[files.Length];
        try
        {
            for (int index = 0; index < files.Length; index++)
            {
                SavedFile file = files[index];
                FileStream stream = OpenRead(file.Path);
                streams[index] = stream;
                byte[] currentHash = SHA256.HashData(stream);
                if (!currentHash.AsSpan().SequenceEqual(file.Sha256))
                {
                    throw new InvalidDataException(
                        $"The saved quad changed during native import: {file.Path}");
                }
                stream.Position = 0;
            }

            for (int index = 0; index < streams.Length; index++)
            {
                ValidateFile(
                    streams[index],
                    files[index],
                    session);
                streams[index].Position = 0;
            }

            for (int index = 0; index < streams.Length; index++)
            {
                ImportFile(
                    streams[index],
                    files[index],
                    session);
            }
        }
        finally
        {
            pendingPayload = null;
            for (int index = streams.Length - 1; index >= 0; index--)
                streams[index]?.Dispose();
        }
    }

    private void ValidateFile(
        Stream stream,
        SavedFile expectedFile,
        NativeGtrtSession session)
    {
        using var reader = new BinaryReader(
            stream,
            System.Text.Encoding.UTF8,
            leaveOpen: true);
        int chunkCount = ReadQuadHeader(
            reader,
            out int batchX,
            out int batchZ);
        if (batchX != expectedFile.BatchX || batchZ != expectedFile.BatchZ)
        {
            throw new InvalidDataException(
                "The saved quad coordinates changed during validation.");
        }

        for (int index = 0; index < chunkCount; index++)
        {
            byte[] payload = ReadChunkRecord(
                reader,
                batchX,
                batchZ,
                out pendingChunkX,
                out pendingChunkY,
                out pendingChunkZ);
            pendingPayload = payload;
            pendingValidationSucceeded = false;
            try
            {
                session.Access(validateChunkAction);
                if (!pendingValidationSucceeded)
                {
                    throw new InvalidDataException(
                        $"The saved chunk ({pendingChunkX},{pendingChunkY},{pendingChunkZ}) uses invalid block data.");
                }
            }
            finally
            {
                pendingPayload = null;
            }
        }
        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException(
                "The saved quad changed during validation.");
        }
    }

    private static void ScanFile(
        string path,
        Stream stream,
        int sectionCountX,
        int sectionCountY,
        int sectionCountZ,
        HashSet<(int X, int Y, int Z)> chunkCoordinates,
        ref ImportTotals totals,
        out int batchX,
        out int batchZ,
        List<SavedChunkDescriptor> savedChunks,
        int fileIndex)
    {
        using var reader = new BinaryReader(
            stream,
            System.Text.Encoding.UTF8,
            leaveOpen: true);
        int chunkCount = ReadQuadHeader(
            reader,
            out batchX,
            out batchZ);
        RequireExportedName(path, batchX, batchZ);
        for (int index = 0; index < chunkCount; index++)
        {
            long payloadOffset = checked(stream.Position + NativeSaveFormat.ChunkRecordHeaderSize);
            byte[] payload = ReadChunkRecord(
                reader,
                batchX,
                batchZ,
                out int chunkX,
                out int chunkY,
                out int chunkZ);
            if (!chunkCoordinates.Add((chunkX, chunkY, chunkZ)))
            {
                throw new InvalidDataException(
                    $"The saved chunk ({chunkX},{chunkY},{chunkZ}) occurs more than once.");
            }

            ChunkShape shape = AnalyzeChunk(
                payload,
                chunkX,
                chunkY,
                chunkZ,
                sectionCountX,
                sectionCountY,
                sectionCountZ);
            totals.Add(in shape);
            savedChunks.Add(new SavedChunkDescriptor(chunkX, chunkY, chunkZ, shape.Temperature, shape.Humidity,
                new NativeSavedChunkSource
                {
                    FileIndex = fileIndex, PayloadOffset = payloadOffset, PayloadByteCount = payload.Length,
                    SectionCount = shape.SectionCount, RawSectionCount = shape.RawSectionCount,
                    PaletteCount = shape.PaletteCount, PackedWordCount = shape.PackedWordCount,
                    UniformBlockId = shape.UniformBlockId, IsUniform = shape.IsUniform ? (byte)1 : (byte)0
                }));
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException(
                "The saved quad has data after its declared chunk records.");
        }
    }

    // The exporter looks a quad up by name, so another name would leave two files for one position.
    private static void RequireExportedName(string path, int batchX, int batchZ)
    {
        string fileName = Path.GetFileName(path);
        string expectedName = NativeSaveFormat.QuadFileName(batchX, batchZ);
        if (string.Equals(fileName, expectedName, StringComparison.OrdinalIgnoreCase))
            return;
        string namedPosition = NativeSaveFormat.TryReadQuadFileName(fileName, out int namedX, out int namedZ)
            ? $"its name holds position ({namedX},{namedZ})"
            : "its name holds no readable position";
        throw new InvalidDataException(
            $"The saved quad file '{Path.GetFullPath(path)}' is misnamed: {namedPosition}, but the file holds position ({batchX},{batchZ}) and must be named {expectedName}.");
    }

    private void ImportFile(
        Stream stream,
        SavedFile expectedFile,
        NativeGtrtSession session)
    {
        using var reader = new BinaryReader(
            stream,
            System.Text.Encoding.UTF8,
            leaveOpen: true);
        int chunkCount = ReadQuadHeader(
            reader,
            out int batchX,
            out int batchZ);
        if (batchX != expectedFile.BatchX || batchZ != expectedFile.BatchZ)
        {
            throw new InvalidDataException(
                "The saved quad coordinates changed during native import.");
        }

        for (int index = 0; index < chunkCount; index++)
        {
            byte[] payload = ReadChunkRecord(
                reader,
                batchX,
                batchZ,
                out pendingChunkX,
                out pendingChunkY,
                out pendingChunkZ);
            _ = AnalyzeChunk(
                payload,
                pendingChunkX,
                pendingChunkY,
                pendingChunkZ,
                sectionCountX,
                sectionCountY,
                sectionCountZ);

            pendingPayload = payload;
            pendingImportSucceeded = false;
            try
            {
                session.Access(importChunkAction);
                if (!pendingImportSucceeded)
                {
                    throw new InvalidDataException(
                        $"The saved chunk ({pendingChunkX},{pendingChunkY},{pendingChunkZ}) could not enter native storage.");
                }
            }
            finally
            {
                pendingPayload = null;
            }
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException(
                "The saved quad changed during native import.");
        }
    }

    private void ImportPendingChunk(scoped NativeLeaseView<byte> owner)
    {
        byte[] payload = pendingPayload ??
            throw new InvalidOperationException(
                "The native save payload is not available.");
        var session = new NativeGtrtSessionView(owner.AsSpan());
        ChunkShape shape = AnalyzeChunk(
            payload,
            pendingChunkX,
            pendingChunkY,
            pendingChunkZ,
            sectionCountX,
            sectionCountY,
            sectionCountZ);
        if (!NativeMaterializedTerrain.TryImportChunk(
                ref session,
                pendingChunkX,
                pendingChunkY,
                pendingChunkZ,
                shape.IsUniform && shape.UniformBlockId != 0,
                shape.UniformBlockId,
                out int materializedChunkIndex))
        {
            return;
        }
        session.MaterializedChunks[materializedChunkIndex].Temperature = shape.Temperature;
        session.MaterializedChunks[materializedChunkIndex].Humidity = shape.Humidity;
        if (shape.IsUniform)
        {
            ref NativeMaterializedChunkRecord materialized =
                ref session.MaterializedChunks[materializedChunkIndex];
            materialized.PersistedRevision = materialized.Revision;
            pendingImportSucceeded = true;
            return;
        }

        if (!TryImportSavedSections(ref session, payload, materializedChunkIndex))
            return;

        ref NativeMaterializedChunkRecord importedChunk =
            ref session.MaterializedChunks[materializedChunkIndex];
        importedChunk.PersistedRevision = importedChunk.Revision;
        pendingImportSucceeded = true;
    }

    private bool TryImportSavedSections(scoped ref NativeGtrtSessionView session, byte[] payload, int materializedChunkIndex)
    {
        int sectionCount = checked(
            sectionCountX * sectionCountY * sectionCountZ);
        int tableOffset = NativeSaveFormat.ChunkHeaderSize;
        for (int sectionIndex = 0;
             sectionIndex < sectionCount;
             sectionIndex++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(
                payload.AsSpan(tableOffset + sectionIndex * sizeof(uint)));
            if (offset == 0)
                continue;

            SavedSection section = ParseSection(payload, checked((int)offset));
            bool imported = section.Kind switch
            {
                SavedSectionKind.Empty => true,
                SavedSectionKind.Uniform when section.UniformBlockId == 0 =>
                    true,
                SavedSectionKind.Uniform =>
                    NativeMaterializedTerrain.TryImportUniformSection(
                        ref session,
                        materializedChunkIndex,
                        sectionIndex,
                        section.UniformBlockId),
                SavedSectionKind.Raw => ImportRawSection(
                    ref session,
                    materializedChunkIndex,
                    sectionIndex,
                    payload,
                    in section),
                SavedSectionKind.Packed => ImportPackedSection(
                    ref session,
                    materializedChunkIndex,
                    sectionIndex,
                    payload,
                    in section),
                _ => false
            };
            if (!imported)
                return false;
        }

        return true;
    }

    private void ValidatePendingChunk(scoped NativeLeaseView<byte> owner)
    {
        byte[] payload = pendingPayload ??
            throw new InvalidOperationException(
                "The native save validation payload is not available.");
        var session = new NativeGtrtSessionView(owner.AsSpan());
        ChunkShape shape = AnalyzeChunk(
            payload,
            pendingChunkX,
            pendingChunkY,
            pendingChunkZ,
            sectionCountX,
            sectionCountY,
            sectionCountZ);
        if (shape.IsUniform &&
            !session.TryGetBlockDescriptor(shape.UniformBlockId, out _))
        {
            return;
        }

        int sectionCount = checked(
            sectionCountX * sectionCountY * sectionCountZ);
        for (int sectionIndex = 0;
             sectionIndex < sectionCount;
             sectionIndex++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(
                payload.AsSpan(
                    NativeSaveFormat.ChunkHeaderSize + sectionIndex * sizeof(uint)));
            if (offset == 0)
                continue;

            SavedSection section = ParseSection(payload, checked((int)offset));
            if (!ValidateSectionBlocks(ref session, payload, in section))
                return;
        }

        pendingValidationSucceeded = true;
    }

    private static bool ValidateSectionBlocks(
        scoped ref NativeGtrtSessionView session,
        byte[] payload,
        scoped in SavedSection section)
    {
        switch (section.Kind)
        {
            case SavedSectionKind.Empty:
                return true;
            case SavedSectionKind.Uniform:
                return session.TryGetBlockDescriptor(
                    section.UniformBlockId,
                    out _);
            case SavedSectionKind.Raw:
                ReadOnlySpan<byte> raw = payload.AsSpan(
                    section.DataOffset,
                    VoxelSection.VoxelCount * sizeof(ushort));
                for (int index = 0;
                     index < VoxelSection.VoxelCount;
                     index++)
                {
                    ushort blockId = BinaryPrimitives.ReadUInt16LittleEndian(
                        raw.Slice(index * sizeof(ushort), sizeof(ushort)));
                    if (!session.TryGetBlockDescriptor(blockId, out _))
                        return false;
                }
                return true;
            case SavedSectionKind.Packed:
                Span<ushort> palette = stackalloc ushort[section.PaletteCount];
                ReadOnlySpan<byte> paletteBytes = payload.AsSpan(
                    section.PaletteOffset,
                    section.PaletteCount * sizeof(ushort));
                for (int index = 0; index < palette.Length; index++)
                {
                    palette[index] = BinaryPrimitives.ReadUInt16LittleEndian(
                        paletteBytes.Slice(
                            index * sizeof(ushort),
                            sizeof(ushort)));
                    if (!session.TryGetBlockDescriptor(palette[index], out _))
                        return false;
                }

                ReadOnlySpan<byte> words = payload.AsSpan(
                    section.WordOffset,
                    section.WordCount * sizeof(uint));
                for (int voxelIndex = 0;
                     voxelIndex < VoxelSection.VoxelCount;
                     voxelIndex++)
                {
                    int paletteIndex = ReadPackedIndex(
                        words,
                        section.BitsPerIndex,
                        voxelIndex);
                    if ((uint)paletteIndex >= (uint)palette.Length)
                        return false;
                }
                return true;
            default:
                return false;
        }
    }

    private static int ReadPackedIndex(
        ReadOnlySpan<byte> wordBytes,
        int bitsPerIndex,
        int voxelIndex)
    {
        long bitPosition = (long)voxelIndex * bitsPerIndex;
        int wordIndex = (int)(bitPosition >> 5);
        int bitOffset = (int)(bitPosition & 31);
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(
            wordBytes.Slice(wordIndex * sizeof(uint), sizeof(uint))) >>
            bitOffset;
        int remaining = 32 - bitOffset;
        if (remaining < bitsPerIndex)
        {
            value |= BinaryPrimitives.ReadUInt32LittleEndian(
                wordBytes.Slice(
                    (wordIndex + 1) * sizeof(uint),
                    sizeof(uint))) << remaining;
        }
        uint mask = (1u << bitsPerIndex) - 1u;
        return (int)(value & mask);
    }

    private static bool ImportRawSection(
        scoped ref NativeGtrtSessionView session,
        int materializedChunkIndex,
        int sectionIndex,
        byte[] payload,
        scoped in SavedSection section)
    {
        Span<ushort> voxels = stackalloc ushort[VoxelSection.VoxelCount];
        ReadOnlySpan<byte> bytes = payload.AsSpan(
            section.DataOffset,
            VoxelSection.VoxelCount * sizeof(ushort));
        for (int index = 0; index < voxels.Length; index++)
        {
            voxels[index] = BinaryPrimitives.ReadUInt16LittleEndian(
                bytes.Slice(index * sizeof(ushort), sizeof(ushort)));
        }
        return NativeMaterializedTerrain.TryImportRawSection(
            ref session,
            materializedChunkIndex,
            sectionIndex,
            voxels);
    }

    private static bool ImportPackedSection(
        scoped ref NativeGtrtSessionView session,
        int materializedChunkIndex,
        int sectionIndex,
        byte[] payload,
        scoped in SavedSection section)
    {
        Span<ushort> palette = stackalloc ushort[section.PaletteCount];
        ReadOnlySpan<byte> paletteBytes = payload.AsSpan(
            section.PaletteOffset,
            section.PaletteCount * sizeof(ushort));
        for (int index = 0; index < palette.Length; index++)
        {
            palette[index] = BinaryPrimitives.ReadUInt16LittleEndian(
                paletteBytes.Slice(index * sizeof(ushort), sizeof(ushort)));
        }

        Span<uint> words = stackalloc uint[section.WordCount];
        ReadOnlySpan<byte> wordBytes = payload.AsSpan(
            section.WordOffset,
            section.WordCount * sizeof(uint));
        for (int index = 0; index < words.Length; index++)
        {
            words[index] = BinaryPrimitives.ReadUInt32LittleEndian(
                wordBytes.Slice(index * sizeof(uint), sizeof(uint)));
        }
        return NativeMaterializedTerrain.TryImportPackedSection(
            ref session,
            materializedChunkIndex,
            sectionIndex,
            section.BitsPerIndex,
            palette,
            words);
    }

    private static ChunkShape AnalyzeChunk(
        ReadOnlySpan<byte> payload,
        int chunkX,
        int chunkY,
        int chunkZ,
        int expectedSectionCountX,
        int expectedSectionCountY,
        int expectedSectionCountZ)
    {
        int expectedSectionCount = checked(
            expectedSectionCountX *
            expectedSectionCountY *
            expectedSectionCountZ);
        int tableSize = checked(expectedSectionCount * sizeof(uint));
        if (payload.Length < NativeSaveFormat.ChunkHeaderSize + tableSize ||
            !payload[..NativeSaveFormat.MagicSize].SequenceEqual(NativeSaveFormat.ChunkMagic) ||
            BinaryPrimitives.ReadUInt16LittleEndian(payload[NativeSaveFormat.VersionOffset..]) !=
                NativeSaveFormat.ChunkVersion ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[NativeSaveFormat.ChunkXOffset..]) != chunkX ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[NativeSaveFormat.ChunkYOffset..]) != chunkY ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[NativeSaveFormat.ChunkZOffset..]) != chunkZ ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[NativeSaveFormat.ChunkSectionCountXOffset..]) !=
                expectedSectionCountX ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[NativeSaveFormat.ChunkSectionCountYOffset..]) !=
                expectedSectionCountY ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[NativeSaveFormat.ChunkSectionCountZOffset..]) !=
                expectedSectionCountZ ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[NativeSaveFormat.ChunkSectionsPerChunkOffset..]) !=
                expectedSectionCount)
        {
            throw new InvalidDataException(
                $"The saved chunk ({chunkX},{chunkY},{chunkZ}) header is invalid.");
        }

        var shape = new ChunkShape
        {
            IsUniform = true
        };
        bool uniformIdSet = false;
        int recordsStart = checked(NativeSaveFormat.ChunkHeaderSize + tableSize);
        int recordsEnd = recordsStart;
        ValidateSavedSectionTable(payload, chunkX, chunkY, chunkZ, expectedSectionCount, ref shape, ref uniformIdSet, recordsStart, ref recordsEnd);
        return FinishAnalyzeChunkPhase(payload, ref shape, recordsEnd);
    }

    private static SavedSection ParseSection(
        ReadOnlySpan<byte> chunk,
        int recordOffset)
    {
        if ((uint)recordOffset > (uint)(chunk.Length - NativeSaveFormat.SectionRecordHeaderSize))
            throw new InvalidDataException("A saved section record is incomplete.");

        byte kindValue = chunk[recordOffset];
        ushort payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(
            chunk.Slice(recordOffset + NativeSaveFormat.SectionPayloadLengthOffset, sizeof(ushort)));
        int payloadOffset = checked(recordOffset + NativeSaveFormat.SectionRecordHeaderSize);
        if (payloadLength < NativeSaveFormat.MinimumSectionPayloadSize ||
            payloadOffset > chunk.Length - payloadLength)
        {
            throw new InvalidDataException("A saved section payload is invalid.");
        }

        ReadOnlySpan<byte> payload = chunk.Slice(
            payloadOffset,
            payloadLength);
        var reader = new SpanReader(payload);
        SkipSavedSectionMetadata(ref reader);

        SavedSectionKind kind = kindValue switch
        {
            0 => SavedSectionKind.Empty,
            1 => SavedSectionKind.Uniform,
            2 or 3 => SavedSectionKind.Raw,
            4 or 5 => SavedSectionKind.Packed,
            _ => throw new InvalidDataException(
                $"The saved section kind {kindValue} is not supported.")
        };
        SavedSection section;
        ReadSavedSectionRepresentation(payloadOffset, ref reader, kind, out section);
        return FinishParseSectionPhase(ref reader, section);
    }

    private static SavedSection ReadSavedPackedSection(ref SpanReader reader, int payloadOffset, SavedSectionKind kind)
    {
        byte bitsPerIndex = reader.ReadByte();
        int paletteCount = reader.ReadUInt16();
        if (bitsPerIndex is 0 or > 16 ||
            paletteCount is <= 0 or > VoxelSection.VoxelCount)
        {
            throw new InvalidDataException(
                "A saved packed section has invalid indexing metadata.");
        }
        int paletteOffset = checked(payloadOffset + reader.Position);
        reader.Skip(checked(paletteCount * sizeof(ushort)));
        int wordCount = reader.ReadInt32();
        int minimumWordCount = NativeSaveFormat.PackedWordCount(bitsPerIndex);
        if (wordCount < minimumWordCount)
        {
            throw new InvalidDataException(
                "A saved packed section has insufficient word data.");
        }
        int wordOffset = checked(payloadOffset + reader.Position);
        reader.Skip(checked(wordCount * sizeof(uint)));
        return new SavedSection(
            kind,
            0,
            0,
            bitsPerIndex,
            paletteOffset,
            paletteCount,
            wordOffset,
            wordCount);
    }

    private static int ReadQuadHeader(
        BinaryReader reader,
        out int batchX,
        out int batchZ)
    {
        Span<byte> header = stackalloc byte[NativeSaveFormat.QuadHeaderSize];
        ReadExactly(reader.BaseStream, header);
        NativeSaveFormat.QuadHeader quad = NativeSaveFormat.QuadHeader.Read(header);
        if (!quad.IsSupported)
        {
            throw new InvalidDataException("The saved quad header is invalid.");
        }

        batchX = quad.BatchX;
        batchZ = quad.BatchZ;
        int chunkCount = quad.ChunkCount;
        if (chunkCount < 0 ||
            chunkCount >
                (reader.BaseStream.Length - reader.BaseStream.Position) /
                NativeSaveFormat.ChunkRecordHeaderSize)
        {
            throw new InvalidDataException(
                "The saved quad chunk count is invalid.");
        }
        return chunkCount;
    }

    private static byte[] ReadChunkRecord(
        BinaryReader reader,
        int batchX,
        int batchZ,
        out int chunkX,
        out int chunkY,
        out int chunkZ)
    {
        Span<byte> header = stackalloc byte[NativeSaveFormat.ChunkRecordHeaderSize];
        ReadExactly(reader.BaseStream, header);
        (chunkX, chunkY, chunkZ, int payloadLength) = NativeSaveFormat.ChunkRecordHeader.Read(header);
        (int expectedBatchX, int expectedBatchZ) =
            NativeSavePartition.GetBatchIndices(chunkX, chunkZ);
        if (expectedBatchX != batchX || expectedBatchZ != batchZ ||
            payloadLength <= 0 ||
            payloadLength >
                reader.BaseStream.Length - reader.BaseStream.Position)
        {
            throw new InvalidDataException(
                $"The saved chunk ({chunkX},{chunkY},{chunkZ}) record is invalid.");
        }

        byte[] payload = GC.AllocateUninitializedArray<byte>(payloadLength);
        ReadExactly(reader.BaseStream, payload);
        return payload;
    }

    private static FileStream OpenRead(string path) =>
        new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 256 * 1024,
            FileOptions.SequentialScan);

    private static void ReadExactly(Stream stream, Span<byte> destination)
    {
        try
        {
            stream.ReadExactly(destination);
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException(
                "The saved world file ended before its declared data.",
                exception);
        }
    }

    private static int DivideRoundUp(int value, int divisor) =>
        checked((value + divisor - 1) / divisor);

    private readonly record struct SavedFile(
        string Path,
        int BatchX,
        int BatchZ,
        byte[] Sha256);

    private enum SavedSectionKind : byte
    {
        Empty,
        Uniform,
        Raw,
        Packed
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly record struct SavedSection(
        SavedSectionKind Kind,
        ushort UniformBlockId,
        int DataOffset,
        byte BitsPerIndex,
        int PaletteOffset,
        int PaletteCount,
        int WordOffset,
        int WordCount)
    {
        internal static SavedSection Empty =>
            new(SavedSectionKind.Empty, 0, 0, 0, 0, 0, 0, 0);
    }

    private struct ChunkShape
    {
        internal bool IsUniform;
        internal ushort UniformBlockId;
        internal int SectionCount;
        internal int RawSectionCount;
        internal int PaletteCount;
        internal int PackedWordCount;
        internal float Temperature;
        internal float Humidity;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly record struct SavedChunkDescriptor(int X, int Y, int Z, float Temperature, float Humidity, NativeSavedChunkSource Source);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ImportTotals
    {
        internal int ChunkCount;
        internal int SectionCount;
        internal int RawSectionCount;
        internal int PaletteCount;
        internal int PackedWordCount;

        internal void Add(scoped ref readonly ChunkShape shape)
        {
            ChunkCount = checked(ChunkCount + 1);
            SectionCount = checked(SectionCount + shape.SectionCount);
            RawSectionCount = checked(
                RawSectionCount + shape.RawSectionCount);
            PaletteCount = checked(PaletteCount + shape.PaletteCount);
            PackedWordCount = checked(
                PackedWordCount + shape.PackedWordCount);
        }
    }

    private ref struct SpanReader
    {
        private readonly ReadOnlySpan<byte> bytes;

        internal SpanReader(ReadOnlySpan<byte> bytes)
        {
            this.bytes = bytes;
            Position = 0;
        }

        internal int Position { get; private set; }

        internal byte ReadByte()
        {
            Require(sizeof(byte));
            return bytes[Position++];
        }

        internal ushort ReadUInt16()
        {
            Require(sizeof(ushort));
            ushort value = BinaryPrimitives.ReadUInt16LittleEndian(
                bytes[Position..]);
            Position += sizeof(ushort);
            return value;
        }

        internal int ReadInt32()
        {
            Require(sizeof(int));
            int value = BinaryPrimitives.ReadInt32LittleEndian(
                bytes[Position..]);
            Position += sizeof(int);
            return value;
        }

        internal void Skip(int byteCount)
        {
            Require(byteCount);
            Position += byteCount;
        }

        internal void SkipUlongArray()
        {
            int count = ReadByte();
            Skip(checked(count * sizeof(ulong)));
        }

        internal void RequireEnd()
        {
            if (Position != bytes.Length)
            {
                throw new InvalidDataException(
                    "A saved section payload has trailing data.");
            }
        }

        private void Require(int byteCount)
        {
            if (Position > bytes.Length - byteCount)
            {
                throw new InvalidDataException(
                    "A saved section payload is incomplete.");
            }
        }
    }

    private static NativeWorldSaveImportPlan CompleteCreatePhase(string quadsDirectory, int preparedSectionCountX, int preparedSectionCountY, int preparedSectionCountZ)
    {
        if (!Directory.Exists(quadsDirectory))
        {
            return new NativeWorldSaveImportPlan(
                [],
                preparedSectionCountX,
                preparedSectionCountY,
                preparedSectionCountZ,
                0,
                0,
                0,
                0,
                0,
                []);
        }

        string[] paths = Directory.GetFiles(
            quadsDirectory,
            WorldLoader.SavedQuadFilePattern,
            SearchOption.TopDirectoryOnly);
        Array.Sort(paths, StringComparer.Ordinal);
        var preparedFiles = new SavedFile[paths.Length];
        var chunkCoordinates = new HashSet<(int X, int Y, int Z)>();
        var totals = new ImportTotals();
        var preparedSavedChunks = new List<SavedChunkDescriptor>();
        for (int index = 0; index < paths.Length; index++)
        {
            string path = paths[index];
            using var stream = OpenRead(path);
            ScanFile(
                path,
                stream,
                preparedSectionCountX,
                preparedSectionCountY,
                preparedSectionCountZ,
                chunkCoordinates,
                ref totals,
                out int batchX,
                out int batchZ,
                preparedSavedChunks,
                index);
            stream.Position = 0;
            byte[] hash = SHA256.HashData(stream);
            preparedFiles[index] = new SavedFile(path, batchX, batchZ, hash);
        }

        return new NativeWorldSaveImportPlan(
            preparedFiles,
            preparedSectionCountX,
            preparedSectionCountY,
            preparedSectionCountZ,
            totals.ChunkCount,
            totals.SectionCount,
            totals.RawSectionCount,
            totals.PaletteCount,
            totals.PackedWordCount,
            preparedSavedChunks.ToArray());

    }

    private static ChunkShape FinishAnalyzeChunkPhase(global::System.ReadOnlySpan<byte> payload, ref global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.ChunkShape shape, int recordsEnd)
    {

        if (recordsEnd < payload.Length)
        {
            ReadOnlySpan<byte> footer = payload[recordsEnd..];
            if (footer.Length < NativeSaveFormat.FooterSize || !footer[..NativeSaveFormat.FooterMagicSize].SequenceEqual(NativeSaveFormat.FooterMagic))
                throw new InvalidDataException("The saved chunk metadata footer is invalid.");
            shape.Temperature = BinaryPrimitives.ReadSingleLittleEndian(footer[NativeSaveFormat.FooterTemperatureOffset..]);
            shape.Humidity = BinaryPrimitives.ReadSingleLittleEndian(footer[NativeSaveFormat.FooterHumidityOffset..]);
        }

        if (shape.IsUniform)
        {
            shape.SectionCount = 0;
            shape.RawSectionCount = 0;
            shape.PaletteCount = 0;
            shape.PackedWordCount = 0;
        }
        return shape;

    }

    private static SavedSection FinishParseSectionPhase(ref global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.SpanReader reader, global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.SavedSection section)
    {
        reader.RequireEnd();
        return section;

    }

    private static void AccumulateSavedSectionShape(ref global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.ChunkShape shape, ref bool uniformIdSet, global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.SavedSection section)
    {

            bool sectionIsUniform = section.Kind is
                SavedSectionKind.Empty or SavedSectionKind.Uniform;
            ushort sectionUniformId = section.Kind ==
                SavedSectionKind.Uniform
                ? section.UniformBlockId
                : (ushort)0;
            if (!sectionIsUniform)
            {
                shape.IsUniform = false;
            }
            else if (!uniformIdSet)
            {
                shape.UniformBlockId = sectionUniformId;
                uniformIdSet = true;
            }
            else if (shape.UniformBlockId != sectionUniformId)
            {
                shape.IsUniform = false;
            }

            switch (section.Kind)
            {
                case SavedSectionKind.Empty:
                    break;
                case SavedSectionKind.Uniform:
                    if (section.UniformBlockId != 0)
                        shape.SectionCount++;
                    break;
                case SavedSectionKind.Raw:
                    shape.SectionCount++;
                    shape.RawSectionCount++;
                    break;
                case SavedSectionKind.Packed:
                    shape.SectionCount++;
                    shape.PaletteCount = checked(
                        shape.PaletteCount + section.PaletteCount);
                    shape.PackedWordCount = checked(
                        shape.PackedWordCount + section.WordCount);
                    break;
                default:
                    throw new UnreachableException();
            }

    }

    private static void SkipSavedSectionMetadata(ref global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.SpanReader reader)
    {
        _ = reader.ReadUInt16();
        _ = reader.ReadUInt16();
        _ = reader.ReadUInt16();
        _ = reader.ReadInt32();
        byte flags = reader.ReadByte();
        if ((flags & 1) != 0)
            reader.Skip(6);
        if ((flags & 2) != 0)
        {
            for (int index = 0; index < 7; index++)
                reader.SkipUlongArray();
        }
        if ((flags & 32) != 0)
        {
            for (int index = 0; index < 7; index++)
                reader.SkipUlongArray();
        }
        if ((flags & 64) != 0)
            reader.SkipUlongArray();

    }

    private static void ValidateSavedSectionTable(global::System.ReadOnlySpan<byte> payload, int chunkX, int chunkY, int chunkZ, int expectedSectionCount, ref global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.ChunkShape shape, ref bool uniformIdSet, int recordsStart, ref int recordsEnd)
    {
        var usedOffsets = new HashSet<int>();
        for (int sectionIndex = 0; sectionIndex < expectedSectionCount; sectionIndex++)
        {
            int tableOffset = checked(NativeSaveFormat.ChunkHeaderSize + sectionIndex * sizeof(uint));
            uint rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(tableOffset, sizeof(uint)));
            SavedSection section;
            if (rawOffset == 0)
            {
                section = SavedSection.Empty;
            }
            else
            {
                int offset = checked((int)rawOffset);
                if (offset < recordsStart || !usedOffsets.Add(offset))
                {
                    throw new InvalidDataException($"The saved chunk ({chunkX},{chunkY},{chunkZ}) has an invalid section offset.");
                }

                section = ParseSection(payload, offset);
                int payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset + NativeSaveFormat.SectionPayloadLengthOffset, sizeof(ushort)));
                recordsEnd = Math.Max(recordsEnd, checked(offset + NativeSaveFormat.SectionRecordHeaderSize + payloadLength));
            }

            AccumulateSavedSectionShape(ref shape, ref uniformIdSet, section);
        }
    }

    private static void ReadSavedSectionRepresentation(int payloadOffset, ref global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.SpanReader reader, global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.SavedSectionKind kind, out global::MVoxelEngine1.WorldGeneration.Native.NativeWorldSaveImportPlan.SavedSection section)
    {
        switch (kind)
        {
            case SavedSectionKind.Empty:
                section = SavedSection.Empty;
                break;
            case SavedSectionKind.Uniform:
                section = new SavedSection(kind, reader.ReadUInt16(), 0, 0, 0, 0, 0, 0);
                break;
            case SavedSectionKind.Raw:
                int dataOffset = checked(payloadOffset + reader.Position);
                reader.Skip(VoxelSection.VoxelCount * sizeof(ushort));
                section = new SavedSection(kind, 0, dataOffset, 0, 0, 0, 0, 0);
                break;
            case SavedSectionKind.Packed:
                section = ReadSavedPackedSection(ref reader, payloadOffset, kind);
                break;
            default:
                throw new InvalidDataException("A saved section kind is invalid.");
        }
    }
}
