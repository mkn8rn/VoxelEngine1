using MVoxelEngine1.Graphics.Textures;
using MVoxelEngine1.Graphics.Terrain;
using MVoxelEngine1.Infrastructure.Loaders;
using MVoxelEngine1.Infrastructure.Managers;
using MVoxelEngine1.Infrastructure.Models;
using MVoxelEngine1.WorldGeneration.Native;

namespace MVoxelEngine1.Tests;

public sealed class NativeGtrtWorkerPoolTests
{
    [Theory]
    [InlineData(1, 5, 5, 1, false)]
    [InlineData(1, 5, 5, 1, true)]
    [InlineData(5, 1, 1, 5, false)]
    [InlineData(5, 1, 1, 5, true)]
    public void RuntimeWorkerCountsUseThePreparedPoolAndRetainCorrectMovement(
        int initialGeneration, int initialMesh, int runtimeGeneration, int runtimeMesh, bool stream)
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(),
            initialGeneration, initialMesh, stream, runtimeGenerationWorkerCount: runtimeGeneration,
            runtimeMeshWorkerCount: runtimeMesh);
        using var allocationScope = new NoGcAllocationScope();
        _ = pipeline.Run(123456);
        _ = ConsumeBounds(pipeline);
        pipeline.InspectState(owner =>
        {
            var view = new NativeGtrtSessionView(owner.AsSpan());
            Assert.Equal(Math.Max(initialGeneration, runtimeGeneration), view.GenerationWorkerCount);
            Assert.Equal(Math.Max(initialMesh, runtimeMesh), view.MeshWorkerCount);
        });
        Assert.Equal(initialGeneration, pipeline.ActiveGenerationWorkerCount);
        Assert.Equal(initialMesh, pipeline.ActiveMeshWorkerCount);
        for (int move = 0; move < 16; move++)
        {
            int centerX = move % 2 + 1;
            _ = pipeline.MoveToChunk(centerX, 0, 0);
            PacketBounds bounds = ConsumeBounds(pipeline);
            Assert.Equal((centerX - 1) * 4, bounds.MinimumX);
            Assert.Equal((centerX + 1) * 4, bounds.MaximumX);
            Assert.Equal(runtimeGeneration, pipeline.ActiveGenerationWorkerCount);
            Assert.Equal(runtimeMesh, pipeline.ActiveMeshWorkerCount);
        }
        Assert.Equal(0, pipeline.MaximumWorkerManagedAllocationBytes);
        Assert.Equal(0, pipeline.CoordinatorManagedAllocationBytes);
    }

    [Fact]
    public void StagedWorkersDisposeExactlyOnceBeforeSeedPublication()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGameSnapshot game = NativeGameSnapshot.Create(atlas);
        using NativeGtrtSession session = NativeGtrtDefaults.Session(
            CreateSmallSettings(),
            game,
            generationWorkerCount: 2,
            meshWorkerCount: 2);
        var workers = new NativeGtrtWorkerPool(
            session,
            generationWorkerCount: 2,
            meshWorkerCount: 2,
            streamGeneration: false);

        workers.Dispose();
        workers.Dispose();
    }

    [Fact]
    public void AGenerationWorkerThatThrowsEndsTheRunWithItsException()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGameSnapshot game = NativeGameSnapshot.Create(atlas);
        using NativeGtrtSession session = NativeGtrtDefaults.Session(CreateSmallSettings(), game);
        using var workers = new NativeGtrtWorkerPool(session, generationWorkerCount: 1, meshWorkerCount: 1);
        var fault = new InvalidDataException("Injected generation fault.");
        workers.BeforeWorkForTesting = generation =>
        {
            if (generation)
                throw fault;
        };

        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => workers.Run(123456, 0, 0, 0));

        Assert.Same(fault, failure.InnerException);
    }

    [Fact]
    public void HeadlessPipelineStopsAtNativePreUploadPacket()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        GameSettings settings = CreateSmallSettings();
        using NativeGtrtPipeline pipeline =
            NativeGtrtPipeline.Create(
                atlas,
                settings,
                generationWorkerCount: 3,
                meshWorkerCount: 3);

        using var allocationScope = new NoGcAllocationScope();
        NativePreUploadPacket packet = pipeline.Run(123456);

        Assert.True(packet.RenderDataId > 0);
        Assert.True(
            packet.OpaqueFaceCount +
            packet.TransparentFaceCount > 0);
        Assert.Equal(
            packet.OpaqueRectangleCount * 2,
            packet.OpaqueWordCount);
        Assert.Equal(
            packet.TransparentRectangleCount * 2,
            packet.TransparentWordCount);
        Assert.Equal(0, pipeline.MaximumWorkerManagedAllocationBytes);
        Assert.Equal(0, pipeline.CoordinatorManagedAllocationBytes);
    }

    [Fact]
    public void ReadyPacketsUseBoundedNativeViewsAndRetireExactlyOnce()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        GameSettings settings = CreateSmallSettings();
        using NativeGtrtPipeline pipeline =
            NativeGtrtPipeline.Create(
                atlas,
                settings,
                generationWorkerCount: 3,
                meshWorkerCount: 3);
        NativePreUploadPacket firstPacket = pipeline.Run(123456);
        int matchingPacketCount = 0;
        long observedWordCount = 0;

        int consumed = pipeline.ConsumeReadyPackets(
            (in NativeChunkRenderPacketDescriptor descriptor,
             ReadOnlySpan<uint> opaqueWords,
             ReadOnlySpan<uint> transparentWords) =>
            {
                Assert.Equal(0, descriptor.ChunkWorldX % settings.chunkMaxX);
                Assert.Equal(0, descriptor.ChunkWorldY % settings.chunkMaxY);
                Assert.Equal(0, descriptor.ChunkWorldZ % settings.chunkMaxZ);
                Assert.Equal(1, descriptor.RegistryEpoch);
                Assert.Equal(1, descriptor.PublicationEpoch);
                Assert.Equal(descriptor.OpaqueWordCount, opaqueWords.Length);
                Assert.Equal(
                    descriptor.TransparentWordCount,
                    transparentWords.Length);
                observedWordCount +=
                    opaqueWords.Length + transparentWords.Length;
                if (descriptor.RenderDataId == firstPacket.RenderDataId)
                    matchingPacketCount++;
            });

        Assert.Equal(27, consumed);
        Assert.Equal(1, matchingPacketCount);
        Assert.True(observedWordCount > 0);
        Assert.Throws<InvalidOperationException>(() =>
            pipeline.ConsumeReadyPackets(
                static (in NativeChunkRenderPacketDescriptor _,
                        ReadOnlySpan<uint> _,
                        ReadOnlySpan<uint> _) => { }));
    }

    [Fact]
    public void ConsumerFailureRetiresAllPacketsAndAllowsNextRun()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(
            atlas,
            CreateSmallSettings(),
            generationWorkerCount: 2,
            meshWorkerCount: 2);
        pipeline.Run(123456);

        Assert.Throws<PacketConsumerFailure>(() =>
            pipeline.ConsumeReadyPackets(
                static (in NativeChunkRenderPacketDescriptor _,
                        ReadOnlySpan<uint> _,
                        ReadOnlySpan<uint> _) =>
                    throw new PacketConsumerFailure()));

        _ = pipeline.MoveToChunk(1, 0, 0);
        int consumed = pipeline.ConsumeReadyPackets(
            static (in NativeChunkRenderPacketDescriptor _,
                    ReadOnlySpan<uint> _,
                    ReadOnlySpan<uint> _) => { });
        Assert.Equal(27, consumed);

        pipeline.Dispose();
        pipeline.Dispose();
    }

    [Fact]
    public void PersistentWorkersReuseNativeStorageAfterCameraMovement()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        GameSettings settings = CreateSmallSettings();
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(
            atlas,
            settings,
            generationWorkerCount: 3,
            meshWorkerCount: 3,
            streamGeneration: true);

        using var allocationScope = new NoGcAllocationScope();
        NativePreUploadPacket initial = pipeline.Run(123456);
        Assert.Throws<InvalidOperationException>(() =>
            pipeline.MoveToChunk(2, -1, 3));
        PacketBounds initialBounds = ConsumeBounds(pipeline);

        NativePreUploadPacket moved = pipeline.MoveToChunk(2, -1, 3);
        PacketBounds movedBounds = ConsumeBounds(pipeline);

        Assert.Equal(-4, initialBounds.MinimumX);
        Assert.Equal(4, initialBounds.MaximumX);
        Assert.Equal(-8, initialBounds.MinimumY);
        Assert.Equal(8, initialBounds.MaximumY);
        Assert.Equal(-4, initialBounds.MinimumZ);
        Assert.Equal(4, initialBounds.MaximumZ);
        Assert.Equal(4, movedBounds.MinimumX);
        Assert.Equal(12, movedBounds.MaximumX);
        Assert.Equal(-16, movedBounds.MinimumY);
        Assert.Equal(0, movedBounds.MaximumY);
        Assert.Equal(8, movedBounds.MinimumZ);
        Assert.Equal(16, movedBounds.MaximumZ);
        Assert.NotEqual(initial.RenderDataId, moved.RenderDataId);
        Assert.Equal(0, pipeline.MaximumWorkerManagedAllocationBytes);
        Assert.Equal(0, pipeline.CoordinatorManagedAllocationBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryPersistentWorkerCompletesEachRepeatedMovement(bool streamGeneration)
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(),
            generationWorkerCount: 1, meshWorkerCount: 5, streamGeneration: streamGeneration);
        using var allocationScope = new NoGcAllocationScope();
        _ = pipeline.Run(123456);
        _ = ConsumeBounds(pipeline);
        for (int move = 0; move < 32; move++)
        {
            int centerX = move % 2 + 1;
            _ = pipeline.MoveToChunk(centerX, 0, 0);
            PacketBounds bounds = ConsumeBounds(pipeline);
            Assert.Equal((centerX - 1) * 4, bounds.MinimumX);
            Assert.Equal((centerX + 1) * 4, bounds.MaximumX);
        }
        Assert.Equal(0, pipeline.MaximumWorkerManagedAllocationBytes);
        Assert.Equal(0, pipeline.CoordinatorManagedAllocationBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PersistentWorkersMatchSequentialNativePackets(
        bool streamGeneration)
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGameSnapshot game = NativeGameSnapshot.Create(atlas);
        byte[] gameBytes = game.CopyBytes();
        var gameView = new NativeGameSnapshotView(gameBytes);

        var concurrentLayout = NativeGtrtDefaults.Layout(
            chunkSizeX: 4,
            chunkSizeY: 8,
            chunkSizeZ: 4,
            lod1Radius: 1,
            materials: gameView.GetGeneratedMaterials(),
            generationWorkerCount: 3,
            meshWorkerCount: 3,
            packetWordCapacity: 1_000_000,
            gameSnapshotByteCount: gameBytes.Length);
        ValidatePersistentWorkersMatchSequentialNativePacketsEvidence(streamGeneration, game, gameBytes, gameView, concurrentLayout);
    }

    private static void RunSequential(NativeGtrtSession session)
    {
        session.PublishSeed(123456);
        session.Access(owner =>
        {
            var view = new NativeGtrtSessionView(owner.AsSpan());
            NativeGameSnapshotView game = view.GameSnapshot;
            while (view.TryClaimGeneration(out NativeWorkItem generation))
            {
                NativeColumnRecord column =
                    view.Columns[generation.RecordIndex];
                int biomeIndex = game.SelectBiomeIndex(
                    view.State.Seed,
                    column.ChunkX,
                    column.ChunkZ);
                NativeBiomeDescriptor biome = game.Biomes[biomeIndex];
                Assert.True(NativeColumnProfileGenerator.TryGenerate(
                    ref view,
                    workerIndex: 0,
                    in generation,
                    biomeIndex,
                    in biome));
                Assert.True(view.TryCompleteGeneration(in generation));
            }

            while (view.TryClaimMesh(out NativeWorkItem mesh))
            {
                Assert.True(NativeGeneratedMesh.TryBuild(
                    ref view,
                    in mesh,
                    workerIndex: 0));
            }

            Assert.Equal(0, view.State.FailureCode);
            Assert.Equal(0, view.State.RemainingColumns);
            Assert.Equal(0, view.State.RemainingChunks);
        });
    }

    private static PacketBounds ConsumeBounds(
        NativeGtrtPipeline pipeline)
    {
        var bounds = new PacketBounds();
        int count = pipeline.ConsumeReadyPackets(
            (in NativeChunkRenderPacketDescriptor descriptor,
             ReadOnlySpan<uint> _,
             ReadOnlySpan<uint> _) => bounds.Include(in descriptor));
        Assert.Equal(pipeline.RequiredPacketCount, count);
        return bounds;
    }

    private static Dictionary<int, PacketCopy> CopyPackets(
        NativeGtrtSession session)
    {
        var packets = new Dictionary<int, PacketCopy>();
        session.Access(owner =>
        {
            var view = new NativeGtrtSessionView(owner.AsSpan());
            for (int chunkIndex = 0;
                 chunkIndex < view.Chunks.Length;
                 chunkIndex++)
            {
                if (view.Chunks[chunkIndex].State !=
                        NativeChunkState.PacketReady)
                {
                    continue;
                }

                Assert.True(view.TryReadPacket(
                    chunkIndex,
                    out NativePacketReadView packet));
                packets.Add(
                    chunkIndex,
                    new PacketCopy(
                        packet.Record.RenderDataId,
                        packet.Record.OpaqueFaceCount,
                        packet.Record.TransparentFaceCount,
                        packet.OpaqueWords.ToArray(),
                        packet.TransparentWords.ToArray()));
            }
        });
        return packets;
    }

    private static void LoadDefaultGame()
    {
        GameManager.Initialize(TestPaths.GameDataRoot);
        string game = GameManager.SelectGameFolder("Default");
        GameManager.LoadGameDefaultSettings(game);

        TerrainLoader.allBlockTypes.Clear();
        TerrainLoader.allBlockTypesByBaseType.Clear();
        TerrainLoader.allBlockTypesByIds.Clear();
        TerrainLoader.allBlockTypeObjects.Clear();
        _ = new TerrainLoader();
        BiomeManager.LoadAllBiomes();
    }

    private static GameSettings CreateSmallSettings()
    {
        GameSettings source = GameManager.settings;
        return new GameSettings
        {
            chunkMaxX = 4,
            chunkMaxY = 8,
            chunkMaxZ = 4,
            blockTileWidth = source.blockTileWidth,
            blockTileHeight = source.blockTileHeight,
            textureFileExtension = source.textureFileExtension,
            renderStreamingAllowed = source.renderStreamingAllowed,
            lod1RenderDistance = 1,
            lod2RenderDistance = source.lod2RenderDistance,
            lod3RenderDistance = source.lod3RenderDistance,
            lod4RenderDistance = source.lod4RenderDistance,
            lod5RenderDistance = source.lod5RenderDistance,
            entityLoadRange = source.entityLoadRange,
            entitySpawnMaxRange = source.entitySpawnMaxRange,
            entityDespawnMaxRange = source.entityDespawnMaxRange,
            regionWidthInChunks = source.regionWidthInChunks,
            oneRegionWorld = source.oneRegionWorld,
            chunkGenerationBufferInitial =
                source.chunkGenerationBufferInitial,
            chunkGenerationBufferRuntime =
                source.chunkGenerationBufferRuntime,
            gameDataDirectory = source.gameDataDirectory,
            loadedGameDirectory = source.loadedGameDirectory,
            loadedGameSettingsDirectory =
                source.loadedGameSettingsDirectory,
            assetsBaseBlockTexturesDirectory =
                source.assetsBaseBlockTexturesDirectory,
            assetsBlockTexturesDirectory =
                source.assetsBlockTexturesDirectory,
            dataBlockTypesDirectory = source.dataBlockTypesDirectory,
            dataBiomeTypesDirectory = source.dataBiomeTypesDirectory,
            savesWorldDirectory = source.savesWorldDirectory,
            savesCharactersDirectory = source.savesCharactersDirectory
        };
    }

    private sealed record PacketCopy(
        long RenderDataId,
        int OpaqueFaceCount,
        int TransparentFaceCount,
        uint[] OpaqueWords,
        uint[] TransparentWords);

    private sealed class PacketConsumerFailure : Exception
    {
        public PacketConsumerFailure() { }
        public PacketConsumerFailure(string message) : base(message) { }
        public PacketConsumerFailure(string message, Exception innerException) : base(message, innerException) { }
    }

    private sealed class PacketBounds
    {
        internal int MinimumX { get; private set; } = int.MaxValue;
        internal int MaximumX { get; private set; } = int.MinValue;
        internal int MinimumY { get; private set; } = int.MaxValue;
        internal int MaximumY { get; private set; } = int.MinValue;
        internal int MinimumZ { get; private set; } = int.MaxValue;
        internal int MaximumZ { get; private set; } = int.MinValue;

        internal void Include(
            in NativeChunkRenderPacketDescriptor descriptor)
        {
            MinimumX = Math.Min(MinimumX, descriptor.ChunkWorldX);
            MaximumX = Math.Max(MaximumX, descriptor.ChunkWorldX);
            MinimumY = Math.Min(MinimumY, descriptor.ChunkWorldY);
            MaximumY = Math.Max(MaximumY, descriptor.ChunkWorldY);
            MinimumZ = Math.Min(MinimumZ, descriptor.ChunkWorldZ);
            MaximumZ = Math.Max(MaximumZ, descriptor.ChunkWorldZ);
        }
    }

    private static void ValidatePersistentWorkersMatchSequentialNativePacketsEvidence(bool streamGeneration, global::MVoxelEngine1.WorldGeneration.Native.NativeGameSnapshot game, byte[] gameBytes, scoped global::MVoxelEngine1.WorldGeneration.Native.NativeGameSnapshotView gameView, global::MVoxelEngine1.WorldGeneration.Native.NativeGtrtSessionLayout concurrentLayout)
    {
        using NativeGtrtSession concurrent =
            NativeGtrtSession.Create(concurrentLayout, game);
        using (var workers = new NativeGtrtWorkerPool(
                   concurrent,
                   generationWorkerCount: 3,
                   meshWorkerCount: 3,
                   streamGeneration: streamGeneration))
        {
            using var allocationScope = new NoGcAllocationScope();
            workers.Run(123456, 0, 0, 0);
            var samples = new NativeWorkerAllocationSample[workers.WorkerCount];
            workers.CopyAllocationSamples(samples);
            foreach (NativeWorkerAllocationSample sample in samples)
            {
                Assert.True(sample.TotalBytes == 0,
                    $"Worker allocation: {sample}");
            }
            Assert.Equal(0, workers.MaximumManagedAllocationBytes);
        }

        var sequentialLayout = NativeGtrtDefaults.Layout(
            chunkSizeX: 4,
            chunkSizeY: 8,
            chunkSizeZ: 4,
            lod1Radius: 1,
            materials: gameView.GetGeneratedMaterials(),
            generationWorkerCount: 1,
            meshWorkerCount: 1,
            packetWordCapacity: 1_000_000,
            gameSnapshotByteCount: gameBytes.Length);
        using NativeGtrtSession sequential =
            NativeGtrtSession.Create(sequentialLayout, game);
        RunSequential(sequential);

        Dictionary<int, PacketCopy> expected = CopyPackets(sequential);
        Dictionary<int, PacketCopy> actual = CopyPackets(concurrent);
        Assert.NotEmpty(actual);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach ((int chunkIndex, PacketCopy expectedPacket) in expected)
        {
            PacketCopy actualPacket = actual[chunkIndex];
            Assert.Equal(expectedPacket.RenderDataId, actualPacket.RenderDataId);
            Assert.Equal(expectedPacket.OpaqueFaceCount, actualPacket.OpaqueFaceCount);
            Assert.Equal(
                expectedPacket.TransparentFaceCount,
                actualPacket.TransparentFaceCount);
            Assert.Equal(expectedPacket.OpaqueWords, actualPacket.OpaqueWords);
            Assert.Equal(
                expectedPacket.TransparentWords,
                actualPacket.TransparentWords);
        }

    }
}
