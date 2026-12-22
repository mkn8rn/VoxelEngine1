using MVoxelEngine1.Infrastructure.Models;
using MVoxelEngine1.WorldGeneration.Native;

namespace MVoxelEngine1.Tests;

internal static class NativeGtrtDefaults
{
    internal static NativeGtrtSessionLayout Layout(int chunkSizeX, int chunkSizeY, int chunkSizeZ, int lod1Radius, NativeTerrainMaterialSet materials, int generationWorkerCount = 1, int meshWorkerCount = 1, int packetWordCapacity = 0, int gameSnapshotByteCount = 0, int materializedChunkCapacity = 0, int materializedSectionCapacity = 0, int materializedRawSectionCapacity = -1, int materializedPaletteCapacity = 0, int materializedPackedWordCapacity = 0) =>
        new(chunkSizeX, chunkSizeY, chunkSizeZ, lod1Radius, materials, generationWorkerCount, meshWorkerCount, packetWordCapacity, gameSnapshotByteCount, materializedChunkCapacity, materializedSectionCapacity, materializedRawSectionCapacity, materializedPaletteCapacity, materializedPackedWordCapacity);

    internal static NativeGtrtSession Session(GameSettings settings, NativeGameSnapshot game, int generationWorkerCount = 1, int meshWorkerCount = 1, int materializedChunkCapacity = NativeGtrtSessionLayout.DefaultMaterializedChunkCapacity, int materializedSectionCapacity = NativeGtrtSessionLayout.DefaultMaterializedSectionCapacity, int materializedRawSectionCapacity = NativeGtrtSessionLayout.DefaultMaterializedSectionCapacity, int materializedPaletteCapacity = 0, int materializedPackedWordCapacity = 0) =>
        NativeGtrtSession.Create(settings, game, generationWorkerCount, meshWorkerCount, materializedChunkCapacity, materializedSectionCapacity, materializedRawSectionCapacity, materializedPaletteCapacity, materializedPackedWordCapacity);
}
