using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MVoxelEngine1.Graphics;
using MVoxelEngine1.Graphics.Terrain;
using MVoxelEngine1.Graphics.Textures;
using MVoxelEngine1.Infrastructure.Loaders;
using MVoxelEngine1.Infrastructure.Managers;
using MVoxelEngine1.Infrastructure.Models;
using MVoxelEngine1.Infrastructure.Models.Terrain;
using MVoxelEngine1.WorldGeneration.Native;

namespace MVoxelEngine1.Tests;

public sealed class NativeWorldTests
{
    [Fact]
    public void WindowUsesThePublicNativeWorldRoute()
    {
        Assert.True(typeof(NativeWorld).IsPublic);
        Assert.NotNull(typeof(NativeWorld).GetMethod(
            nameof(NativeWorld.CreateOpenGl),
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Static));

        string windowPath = Path.Combine(
            TestPaths.RepositoryRoot,
            "MVoxelEngine1.Application",
            "Window.cs");
        string source = File.ReadAllText(windowPath);
        Assert.Contains("NativeWorld world", source,StringComparison.Ordinal);
        Assert.Contains("NativeWorld.CreateOpenGl", source,StringComparison.Ordinal);
        Assert.DoesNotContain("new World(", source,StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionAssembliesContainOnlyTheNativeTerrainAndPacketRoute()
    {
        Assert.Null(typeof(NativeWorld).Assembly.GetType("MVoxelEngine1.WorldGeneration.World"));
        Assert.Null(typeof(NativeWorld).Assembly.GetType("MVoxelEngine1.WorldGeneration.Terrain.Chunk"));
        Assert.Null(typeof(BlockType).Assembly.GetType("MVoxelEngine1.Infrastructure.Models.Generation.Section"));
        Assert.Null(typeof(BlockType).Assembly.GetType("MVoxelEngine1.Infrastructure.Models.Generation.GeneratedChunkSpanData"));
        Assert.Null(typeof(ChunkRender).Assembly.GetType("MVoxelEngine1.Graphics.Terrain.ChunkRenderUploadData"));
        Assert.Null(typeof(ChunkRender).Assembly.GetType("MVoxelEngine1.Graphics.Terrain.FaceRectangleMeshData"));
        Assert.Null(typeof(ChunkRender).Assembly.GetType("MVoxelEngine1.Graphics.Models.RawFaceData"));
        Assert.DoesNotContain(typeof(ChunkRender).GetFields(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
            field => field.FieldType.IsArray);
    }

    [Fact]
    public void AllocationEvidenceEndsBeforeTheFirstRequiredRendererAndIncludesPreparedWorkers()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using var monitor = new NativeGtrtAllocationMonitor();
        byte[]? rendererPayload = null;
        NativeGtrtAllocationEvidence? rendererEvidence = null;
        INativeChunkRenderer? CreateRenderer(
            in NativeChunkRenderPacketDescriptor descriptor,
            ReadOnlySpan<uint> opaqueWords,
            ReadOnlySpan<uint> transparentWords)
        {
            if (opaqueWords.IsEmpty && transparentWords.IsEmpty)
                return null;
            if (rendererEvidence is null)
            {
                rendererPayload = new byte[128 * 1024];
                rendererEvidence = monitor.Capture();
            }
            return null;
        }
        using NativeGtrtPipeline ownedPipeline0 = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(), 2, 2,
                runtimeGenerationWorkerCount: 5, runtimeMeshWorkerCount: 1);

        using NativeWorld world = NativeWorld.CreateForTesting(
            ownedPipeline0,
            123456, CreateRenderer, allocationMonitor: monitor);
        NativeGtrtAllocationEvidence evidence = monitor.Capture();

        Assert.NotNull(rendererPayload);
        Assert.NotNull(rendererEvidence);
        Assert.Equal(0, evidence.CoordinatorManagedBytes);
        Assert.True(evidence.NoGcRegionCompleted);
        Assert.Equal(0, evidence.Generation0Collections);
        Assert.Equal(0, evidence.Generation1Collections);
        Assert.Equal(0, evidence.Generation2Collections);
        Assert.Equal(7, evidence.Workers.Count);
        Assert.All(evidence.Workers, static worker =>
        {
            Assert.True(worker.ManagedThreadId > 0);
            Assert.Equal(0, worker.TotalBytes);
        });
        Assert.True(evidence.FirstRequiredPacket.OpaqueWordCount + evidence.FirstRequiredPacket.TransparentWordCount > 0);
        Assert.True(evidence.NativeStorage.OwnerLengthBytes > 0);
        Assert.True(evidence.NativeStorage.OwnerCapacityBytes >= evidence.NativeStorage.OwnerLengthBytes);
        Assert.Equal(evidence.CoordinatorManagedBytes, rendererEvidence.CoordinatorManagedBytes);
        Assert.Equal(1, world.Revision);
    }

    [Fact]
    public void RetiredPacketsRemainInspectableUntilMovement()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline ownedPipeline1 = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(), 2, 2);
        using NativeWorld world = NativeWorld.CreateForTesting(
            ownedPipeline1,
            123456, factory.Create);
        var first = new HashSet<long>();
        world.InspectRenderPackets((in NativeChunkRenderPacketDescriptor descriptor,
            ReadOnlySpan<uint> opaque, ReadOnlySpan<uint> transparent) =>
        {
            Assert.True(first.Add(descriptor.RenderDataId));
            Assert.Equal(descriptor.OpaqueFaceCount, PackedFaceRectangle.CountLogicalFaces(opaque));
            Assert.Equal(descriptor.TransparentFaceCount, PackedFaceRectangle.CountLogicalFaces(transparent));
            _ = world.GetBlock(descriptor.ChunkWorldX, descriptor.ChunkWorldY, descriptor.ChunkWorldZ);
            Assert.Throws<InvalidOperationException>(() => world.PlayerChunkPosition = (1, 0, 0));
            Assert.Throws<InvalidOperationException>(() => world.SetBlock(0, 0, 0, SoilId));
            Assert.Throws<InvalidOperationException>(() => world.Dispose());
        });
        Assert.Equal(world.RendererSlotCount, first.Count);
        int observed = 0;
        world.InspectRenderPackets((in NativeChunkRenderPacketDescriptor descriptor,
            ReadOnlySpan<uint> opaque, ReadOnlySpan<uint> transparent) =>
        {
            Assert.Contains(descriptor.RenderDataId, first);
            observed++;
        });
        Assert.Equal(first.Count, observed);
        Assert.Equal(27, factory.CreatedCount);
        world.PlayerChunkPosition = (1, 0, 0);
        int replacements = 0;
        world.InspectRenderPackets((in NativeChunkRenderPacketDescriptor descriptor,
            ReadOnlySpan<uint> opaque, ReadOnlySpan<uint> transparent) =>
        {
            if (!first.Contains(descriptor.RenderDataId))
                replacements++;
        });
        Assert.True(replacements > 0);
    }

    [Fact]
    public void InspectorFailureReleasesTheBorrowWithoutPoisoningTheWorld()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline ownedPipeline2 = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(), 2, 2);
        using NativeWorld world = NativeWorld.CreateForTesting(
            ownedPipeline2,
            123456, factory.Create);
        Assert.Throws<IOException>(() => world.InspectRenderPackets(
            (in NativeChunkRenderPacketDescriptor descriptor,
                ReadOnlySpan<uint> opaque, ReadOnlySpan<uint> transparent) =>
                throw new IOException("Requested inspector failure.")));
        _ = world.GetBlock(0, 0, 0);
        world.PlayerChunkPosition = (1, 0, 0);
        int observed = 0;
        world.InspectRenderPackets((in NativeChunkRenderPacketDescriptor descriptor,
            ReadOnlySpan<uint> opaque, ReadOnlySpan<uint> transparent) => observed++);
        Assert.Equal(world.RendererSlotCount, observed);
    }

    [Fact]
    public void InitialPacketsReplaceExactlyOnceAfterCameraMovement()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(
            atlas,
            CreateSmallSettings(),
            generationWorkerCount: 3,
            meshWorkerCount: 3,
            streamGeneration: true);
        var factory = new TrackingRendererFactory();
        using NativeWorld world = NativeWorld.CreateForTesting(
            pipeline,
            seed: 123456,
            factory.Create);

        Assert.Equal(27, world.RendererSlotCount);
        Assert.Equal(27, factory.CreatedCount);
        Assert.Equal(0, factory.DisposedCount);
        Assert.Equal((0, 0, 0), world.PlayerChunkPosition);

        world.PlayerChunkPosition = (2, -1, 3);

        Assert.Equal((2, -1, 3), world.PlayerChunkPosition);
        Assert.Equal(54, factory.CreatedCount);
        Assert.Equal(27, factory.DisposedCount);
        Assert.Equal(4, factory.MinimumCurrentWorldX);
        Assert.Equal(12, factory.MaximumCurrentWorldX);
        Assert.Equal(-16, factory.MinimumCurrentWorldY);
        Assert.Equal(0, factory.MaximumCurrentWorldY);
        Assert.Equal(8, factory.MinimumCurrentWorldZ);
        Assert.Equal(16, factory.MaximumCurrentWorldZ);
    }

    [Fact]
    public void FailedMovementDisposesOnlyTheIncompleteReplacement()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(
            atlas,
            CreateSmallSettings(),
            generationWorkerCount: 2,
            meshWorkerCount: 2,
            streamGeneration: true);
        var factory = new TrackingRendererFactory();
        NativeWorld world = NativeWorld.CreateForTesting(
            pipeline,
            seed: 123456,
            factory.Create);
        factory.FailAtAttempt = 32;

        Assert.Throws<RendererFactoryFailure>(() =>
            world.PlayerChunkPosition = (1, 0, 0));

        Assert.Equal((0, 0, 0), world.PlayerChunkPosition);
        Assert.Equal(31, factory.CreatedCount);
        Assert.Equal(4, factory.DisposedCount);

        int observed = 0;
        world.InspectRenderPackets((in NativeChunkRenderPacketDescriptor descriptor,
            ReadOnlySpan<uint> opaque, ReadOnlySpan<uint> transparent) => observed++);
        Assert.Equal(27, observed);
        Assert.Equal(1, world.Revision);
        factory.FailAtAttempt = int.MaxValue;
        world.PlayerChunkPosition = (1, 0, 0);
        Assert.Equal((1, 0, 0), world.PlayerChunkPosition);
        Assert.Equal(new NativeStreamingStatistics(5, 20, 9, 18), world.StreamingStatistics);

        world.Dispose();
        Assert.Equal(factory.CreatedCount, factory.DisposedCount);
        world.Dispose();
        Assert.Equal(factory.CreatedCount, factory.DisposedCount);
    }

    [Fact]
    public void InitialRendererFailureReleasesEveryPublishedRenderer()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(
            atlas,
            CreateSmallSettings(),
            generationWorkerCount: 2,
            meshWorkerCount: 2);
        var factory = new TrackingRendererFactory
        {
            FailAtAttempt = 6
        };

        Assert.Throws<RendererFactoryFailure>(() =>
            NativeWorld.CreateForTesting(
                pipeline,
                seed: 123456,
                factory.Create));

        Assert.Equal(5, factory.CreatedCount);
        Assert.Equal(5, factory.DisposedCount);
        pipeline.Dispose();
    }

    [Fact]
    public void NegativeBlockEditSurvivesSaveReloadAndMovement()
    {
        LoadDefaultGame();
        GameSettings settings = CreateSmallSettings();
        using var workspace = new SaveWorkspace();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var firstFactory = new TrackingRendererFactory();
        string editedIdentity;
        using NativeGtrtPipeline ownedPipeline6 = NativeGtrtPipeline.Create(
                       atlas,
                       settings,
                       generationWorkerCount: 2,
                       meshWorkerCount: 2,
                       streamGeneration: true);
        using (NativeWorld firstWorld = NativeWorld.CreateForTesting(
                   ownedPipeline6,
                   seed: 123456,
                   firstFactory.Create,
                   workspace.QuadsDirectory))
        {
            string initialIdentity = firstFactory.LiveBankIdentity;
            ushort previous = firstWorld.GetBlock(-1, 0, -1);
            Assert.NotEqual(CustomTransparentBlockId, previous);

            Assert.True(firstWorld.SetBlock(
                -1,
                0,
                -1,
                CustomTransparentBlockId));
            Assert.Equal(
                CustomTransparentBlockId,
                firstWorld.GetBlock(-1, 0, -1));
            editedIdentity = firstFactory.LiveBankIdentity;
            Assert.NotEqual(initialIdentity, editedIdentity,StringComparer.Ordinal);
            int createdAfterEdit = firstFactory.CreatedCount;
            Assert.False(firstWorld.SetBlock(
                -1,
                0,
                -1,
                CustomTransparentBlockId));
            Assert.Equal(createdAfterEdit, firstFactory.CreatedCount);
            Assert.Equal(1, firstWorld.Save());
            Assert.Equal(0, firstWorld.Save());
        }
        ValidateNegativeBlockEditSurvivesSaveReloadAndMovementEvidence(settings, workspace, editedIdentity);
    }

    [Fact]
    public void MoreThanSixtyFourEditedChunksSurviveNativeGrowthMovementAndReload()
    {
        LoadDefaultGame();
        GameSettings settings = CreateSmallSettings();
        using var workspace = new SaveWorkspace();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, settings, 2, 2, streamGeneration: true);
        using (NativeWorld world = NativeWorld.CreateForTesting(pipeline, 123456,
            new TrackingRendererFactory().Create, workspace.QuadsDirectory))
        {
            for (int chunkX = -40; chunkX < 40; chunkX++)
            {
                world.PlayerChunkPosition = (chunkX, 0, 0);
                Assert.True(world.SetBlock(chunkX * 4, 0, 0, CustomTransparentBlockId));
            }
            pipeline.InspectState(owner =>
            {
                var view = new NativeGtrtSessionView(owner.AsSpan());
                Assert.Equal(80, view.State.MaterializedChunkCount);
                Assert.Equal(80, view.State.MaterializedRawSectionCount);
                Assert.True(view.MaterializedChunkCapacity >= 80);
                Assert.True(view.MaterializedRawSectionCapacity >= 80);
                for (int x = -40; x < 40; x++)
                    Assert.True(view.FindMaterializedChunkIndex(x, 0, 0) >= 0);
            });
            for (int chunkX = 39; chunkX >= -40; chunkX--)
            {
                world.PlayerChunkPosition = (chunkX, 0, 0);
                Assert.Equal(CustomTransparentBlockId, world.GetBlock(chunkX * 4, 0, 0));
            }
            // Save reports published quad files; these 80 chunks occupy six quads.
            Assert.Equal(6, world.Save());
            Assert.Equal(0, world.Save());
        }
        NativeWorldSaveImportPlan plan = NativeWorldSaveImportPlan.Create(workspace.QuadsDirectory, settings);
        Assert.Equal(80, plan.ChunkCount);
        var reloadAtlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline ownedPipeline8 = NativeGtrtPipeline.Create(reloadAtlas, settings, 2, 2, savePlan: plan);
        using NativeWorld reloaded = NativeWorld.CreateForTesting(
            ownedPipeline8, 123456,
            new TrackingRendererFactory().Create);
        for (int chunkX = -40; chunkX < 40; chunkX++)
        {
            reloaded.PlayerChunkPosition = (chunkX, 0, 0);
            Assert.Equal(CustomTransparentBlockId, reloaded.GetBlock(chunkX * 4, 0, 0));
        }
    }

    [Fact]
    public void InvalidEditsLeaveCurrentPacketsAndSubsequentEditsUsable()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline ownedPipeline9 = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(), 2, 2);
        using NativeWorld world = NativeWorld.CreateForTesting(
            ownedPipeline9, 123456, factory.Create);
        string before = factory.LiveBankIdentity;
        Assert.Throws<InvalidOperationException>(() => world.SetBlock(0, 0, 0, ushort.MaxValue));
        Assert.Throws<InvalidOperationException>(() => world.SetBlock(400, 0, 0, CustomTransparentBlockId));
        Assert.Equal(before, factory.LiveBankIdentity);
        Assert.True(world.SetBlock(0, 0, 0, CustomTransparentBlockId));
        Assert.Equal(CustomTransparentBlockId, world.GetBlock(0, 0, 0));
    }

    private static (int Chunks, int Sections, int RawSections) MaterializedCounts(NativeGtrtPipeline pipeline)
    {
        (int, int, int) counts = default;
        pipeline.InspectState(owner =>
        {
            var view = new NativeGtrtSessionView(owner.AsSpan());
            counts = (view.State.MaterializedChunkCount, view.State.MaterializedSectionCount,
                view.State.MaterializedRawSectionCount);
        });
        return counts;
    }

    [Fact]
    public void RendererFailureRollsBackEditAndKeepsWorldUsable()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(), 2, 2, streamGeneration: true);
        using NativeWorld world = NativeWorld.CreateForTesting(
            pipeline,
            seed: 123456,
            factory.Create);
        ushort previous = world.GetBlock(-1, 0, -1);
        string initialIdentity = factory.LiveBankIdentity;
        var beforeCounts = MaterializedCounts(pipeline);
        factory.FailAtAttempt = checked(factory.CreatedCount + 3);

        Assert.Throws<RendererFactoryFailure>(() => world.SetBlock(
            -1,
            0,
            -1,
            CustomTransparentBlockId));

        Assert.Equal(previous, world.GetBlock(-1, 0, -1));
        Assert.Equal(beforeCounts, MaterializedCounts(pipeline));
        Assert.Equal(27, factory.LiveRendererCount);
        Assert.Equal(initialIdentity, factory.LiveBankIdentity);

        factory.FailAtAttempt = int.MaxValue;
        world.PlayerChunkPosition = (1, 0, 0);
        world.PlayerChunkPosition = (0, 0, 0);

        Assert.Equal(previous, world.GetBlock(-1, 0, -1));
        Assert.Equal(initialIdentity, factory.LiveBankIdentity);
    }

    [Fact]
    public void RendererCleanupFailureKeepsPublishedEditConsistent()
    {
        LoadDefaultGame();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline ownedPipeline11 = NativeGtrtPipeline.Create(
                atlas,
                CreateSmallSettings(),
                generationWorkerCount: 2,
                meshWorkerCount: 2);
        using NativeWorld world = NativeWorld.CreateForTesting(
            ownedPipeline11,
            seed: 123456,
            factory.Create);
        string initialIdentity = factory.LiveBankIdentity;
        factory.FailDisposeAtCreation = 1;

        Assert.Throws<RendererDisposeFailure>(() => world.SetBlock(
            -1,
            0,
            -1,
            CustomTransparentBlockId));

        Assert.Equal(
            CustomTransparentBlockId,
            world.GetBlock(-1, 0, -1));
        Assert.Equal(27, factory.LiveRendererCount);
        string editedIdentity = factory.LiveBankIdentity;
        Assert.NotEqual(initialIdentity, editedIdentity,StringComparer.Ordinal);

        factory.FailDisposeAtCreation = int.MaxValue;
        world.PlayerChunkPosition = (1, 0, 0);
        world.PlayerChunkPosition = (0, 0, 0);

        Assert.Equal(
            CustomTransparentBlockId,
            world.GetBlock(-1, 0, -1));
        Assert.Equal(editedIdentity, factory.LiveBankIdentity);
    }

    [Fact]
    public void FailedAtomicSaveKeepsThePriorQuadAndDirtyEdit()
    {
        LoadDefaultGame();
        GameSettings settings = CreateSmallSettings();
        using var workspace = new SaveWorkspace();
        var atlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        bool failPublication = false;
        void PublishSave(string temporaryPath, string finalPath)
        {
            if (failPublication)
                throw new IOException("Requested atomic save publication failure.");
            NativeWorldSaveExporter.PublishAtomicFile(temporaryPath, finalPath);
        }
        using NativeGtrtPipeline ownedPipeline12 = NativeGtrtPipeline.Create(
                atlas,
                settings,
                generationWorkerCount: 2,
                meshWorkerCount: 2,
                savePublisher: PublishSave);
        using NativeWorld world = NativeWorld.CreateForTesting(
            ownedPipeline12,
            seed: 123456,
            factory.Create,
            workspace.QuadsDirectory);

        Assert.True(world.SetBlock(
            0,
            0,
            0,
            CustomTransparentBlockId));
        Assert.True(world.SetBlock(
            4,
            0,
            0,
            CustomTransparentBlockId));
        Assert.Equal(1, world.Save());
        string quadPath = Directory.GetFiles(
            workspace.QuadsDirectory,
#pragma warning disable HLQ005 // Exactly one match is a correctness invariant; accepting the first of several matches would weaken this validation.
            "quad*x*.bin").Single();
#pragma warning restore HLQ005
        FinishFailedAtomicSaveKeepsThePriorQuadAndDirtyEditPhase(settings, workspace, out failPublication, world, quadPath);
    }

    [Fact]
    public void AnEarlierEditIsStillSavedAfterAFailedMoveIsTriedAgain()
    {
        LoadDefaultGame();
        GameSettings settings = CreateSmallSettings();
        using var workspace = new SaveWorkspace();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, settings, 1, 1);
        using NativeWorld world = NativeWorld.CreateForTesting(pipeline, seed: 123456, factory.Create, workspace.QuadsDirectory);
        Assert.True(world.SetBlock(0, 0, 0, CustomTransparentBlockId));
        var fault = new InvalidDataException("Injected mesh fault.");
        pipeline.BeforeWorkForTesting = generation =>
        {
            if (!generation)
                throw fault;
        };
        Assert.Throws<InvalidOperationException>(() => world.PlayerChunkPosition = (1, 0, 0));
        // The generation worker still leads the second move, and the pool refuses its run before it starts.
        Assert.Throws<InvalidOperationException>(() => world.PlayerChunkPosition = (1, 0, 0));

        world.Dispose();

        Assert.Equal(1, NativeWorldSaveImportPlan.Create(workspace.QuadsDirectory, settings).ChunkCount);
    }

    private static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(30);

    // Holds every generation worker until released. The limit keeps a fault from hanging the suite.
    private static void HoldGeneration(NativeGtrtPipeline pipeline, ManualResetEvent held, ManualResetEvent release) =>
        pipeline.BeforeWorkForTesting = generation =>
        {
            if (!generation)
                return;
            held.Set();
            if (!release.WaitOne(HoldLimit))
                throw new TimeoutException("The held generation worker was not released.");
        };

    [Fact]
    public void ABackgroundMoveReturnsWhileItsWorkersAreHeldAndPublishesOnTheOwnerThread()
    {
        LoadDefaultGame();
        using var held = new ManualResetEvent(false);
        using var release = new ManualResetEvent(false);
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        var uploadThreads = new HashSet<int>();
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(), 2, 2);
        using NativeWorld world = NativeWorld.CreateForTesting(pipeline, 123456,
            (in NativeChunkRenderPacketDescriptor descriptor, ReadOnlySpan<uint> opaque, ReadOnlySpan<uint> transparent) =>
            {
                uploadThreads.Add(Environment.CurrentManagedThreadId);
                return factory.Create(in descriptor, opaque, transparent);
            });
        int revision = world.Revision;
        HoldGeneration(pipeline, held, release);

        world.MoveInBackground((1, 0, 0));

        Assert.True(held.WaitOne(HoldLimit));
        world.MoveInBackground((1, 0, 0));
        Assert.Equal((0, 0, 0), world.PlayerChunkPosition);
        Assert.Equal(27, factory.CreatedCount);
        Assert.Equal(revision, world.Revision);
        release.Set();
        world.CompleteMovement();
        Assert.Equal((1, 0, 0), world.PlayerChunkPosition);
        Assert.Equal(36, factory.CreatedCount);
        Assert.Equal(revision + 1, world.Revision);
        Assert.Equal(Environment.CurrentManagedThreadId, Assert.Single(uploadThreads));
    }

    [Fact]
    public void OnlyTheLatestTargetIsBuiltAfterAMoveInFlight()
    {
        LoadDefaultGame();
        using var held = new ManualResetEvent(false);
        using var release = new ManualResetEvent(false);
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, CreateSmallSettings(), 2, 2);
        using NativeWorld world = NativeWorld.CreateForTesting(pipeline, 123456, factory.Create);
        int revision = world.Revision;
        HoldGeneration(pipeline, held, release);

        world.MoveInBackground((1, 0, 0));
        Assert.True(held.WaitOne(HoldLimit));
        world.MoveInBackground((2, 0, 0));
        world.MoveInBackground((3, 0, 0));
        release.Set();

        Assert.True(SpinWait.SpinUntil(() =>
        {
            world.MoveInBackground((3, 0, 0));
            return world.PlayerChunkPosition == (3, 0, 0);
        }, HoldLimit));
        Assert.Equal(revision + 2, world.Revision);
        // One slab of nine chunks for the first move, then two slabs for the move to the latest target.
        Assert.Equal(27 + 9 + 18, factory.CreatedCount);
    }

    [Fact]
    public void AFailedBackgroundMoveReachesTheNextCallAndKeepsTheWorldSaveable()
    {
        LoadDefaultGame();
        GameSettings settings = CreateSmallSettings();
        using var workspace = new SaveWorkspace();
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, settings, 2, 2);
        using NativeWorld world = NativeWorld.CreateForTesting(pipeline, 123456, factory.Create, workspace.QuadsDirectory);
        Assert.True(world.SetBlock(0, 0, 0, CustomTransparentBlockId));
        var fault = new InvalidDataException("Injected generation fault.");
        pipeline.BeforeWorkForTesting = generation =>
        {
            if (generation)
                throw fault;
        };

        world.MoveInBackground((1, 0, 0));
        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => world.GetBlock(0, 0, 0));

        Assert.Same(fault, failure.InnerException);
        Assert.Equal((0, 0, 0), world.PlayerChunkPosition);
        Assert.Equal(CustomTransparentBlockId, world.GetBlock(0, 0, 0));
        world.Dispose();
        Assert.Equal(1, NativeWorldSaveImportPlan.Create(workspace.QuadsDirectory, settings).ChunkCount);
        Assert.Equal(factory.CreatedCount, factory.DisposedCount);
    }

    [Fact]
    public void DisposeFinishesAHeldMoveThenSavesAndReleasesEverything()
    {
        LoadDefaultGame();
        GameSettings settings = CreateSmallSettings();
        using var workspace = new SaveWorkspace();
        using var held = new ManualResetEvent(false);
        using var release = new ManualResetEvent(false);
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var factory = new TrackingRendererFactory();
        using NativeGtrtPipeline pipeline = NativeGtrtPipeline.Create(atlas, settings, 2, 2);
        using NativeWorld world = NativeWorld.CreateForTesting(pipeline, 123456, factory.Create, workspace.QuadsDirectory);
        Assert.True(world.SetBlock(0, 0, 0, CustomTransparentBlockId));
        HoldGeneration(pipeline, held, release);
        world.MoveInBackground((1, 0, 0));
        Assert.True(held.WaitOne(HoldLimit));

        using (new Timer(_ => release.Set(), null, TimeSpan.FromMilliseconds(200), Timeout.InfiniteTimeSpan))
            world.Dispose();

        Assert.Equal(1, NativeWorldSaveImportPlan.Create(workspace.QuadsDirectory, settings).ChunkCount);
        Assert.Equal(factory.CreatedCount, factory.DisposedCount);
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

    private static ushort SoilId => (byte)BaseBlockType.Soil;

    private const ushort CustomTransparentBlockId = 256;

    private sealed class TrackingRendererFactory
    {
        private readonly List<TrackingRenderer> renderers = [];

        internal int CreatedCount { get; private set; }

        internal int DisposedCount { get; private set; }

        internal int FailAtAttempt { get; set; } = int.MaxValue;

        internal int FailDisposeAtCreation { get; set; } = int.MaxValue;

        internal int MinimumCurrentWorldX { get; private set; } = int.MaxValue;

        internal int MaximumCurrentWorldX { get; private set; } = int.MinValue;

        internal int MinimumCurrentWorldY { get; private set; } = int.MaxValue;

        internal int MaximumCurrentWorldY { get; private set; } = int.MinValue;

        internal int MinimumCurrentWorldZ { get; private set; } = int.MaxValue;

        internal int MaximumCurrentWorldZ { get; private set; } = int.MinValue;

        internal int LiveRendererCount =>
            renderers.Count(renderer => !renderer.IsDisposed);

        internal string LiveBankIdentity => string.Join(
            '|',
            renderers
                .Where(renderer => !renderer.IsDisposed)
                .Select(renderer => renderer.Identity)
                .Order(StringComparer.Ordinal));

        internal INativeChunkRenderer Create(
            in NativeChunkRenderPacketDescriptor descriptor,
            ReadOnlySpan<uint> opaqueWords,
            ReadOnlySpan<uint> transparentWords)
        {
            int attempt = CreatedCount + 1;
            if (attempt == FailAtAttempt)
                throw new RendererFactoryFailure();

            Assert.Equal(descriptor.OpaqueWordCount, opaqueWords.Length);
            Assert.Equal(
                descriptor.TransparentWordCount,
                transparentWords.Length);
            CreatedCount = attempt;
            if (attempt % 27 == 1)
            {
                MinimumCurrentWorldX = int.MaxValue;
                MaximumCurrentWorldX = int.MinValue;
                MinimumCurrentWorldY = int.MaxValue;
                MaximumCurrentWorldY = int.MinValue;
                MinimumCurrentWorldZ = int.MaxValue;
                MaximumCurrentWorldZ = int.MinValue;
            }

            MinimumCurrentWorldX = Math.Min(
                MinimumCurrentWorldX,
                descriptor.ChunkWorldX);
            MaximumCurrentWorldX = Math.Max(
                MaximumCurrentWorldX,
                descriptor.ChunkWorldX);
            MinimumCurrentWorldY = Math.Min(
                MinimumCurrentWorldY,
                descriptor.ChunkWorldY);
            MaximumCurrentWorldY = Math.Max(
                MaximumCurrentWorldY,
                descriptor.ChunkWorldY);
            MinimumCurrentWorldZ = Math.Min(
                MinimumCurrentWorldZ,
                descriptor.ChunkWorldZ);
            MaximumCurrentWorldZ = Math.Max(
                MaximumCurrentWorldZ,
                descriptor.ChunkWorldZ);

            string identity = CreateIdentity(
                in descriptor,
                opaqueWords,
                transparentWords);
            var renderer = new TrackingRenderer(this, attempt, identity);
            renderers.Add(renderer);
            return renderer;
        }

        private static string CreateIdentity(
            in NativeChunkRenderPacketDescriptor descriptor,
            ReadOnlySpan<uint> opaqueWords,
            ReadOnlySpan<uint> transparentWords)
        {
            string opaqueHash = Convert.ToHexString(SHA256.HashData(
                MemoryMarshal.AsBytes(opaqueWords)));
            string transparentHash = Convert.ToHexString(SHA256.HashData(
                MemoryMarshal.AsBytes(transparentWords)));
            return $"{descriptor.ChunkWorldX},{descriptor.ChunkWorldY}," +
                $"{descriptor.ChunkWorldZ}:" +
                $"{descriptor.OpaqueFaceCount},{opaqueWords.Length}," +
                $"{descriptor.TransparentFaceCount}," +
                $"{transparentWords.Length}:{opaqueHash}:{transparentHash}";
        }

        private sealed class TrackingRenderer : INativeChunkRenderer
        {
            private readonly TrackingRendererFactory owner;
            private int disposed;

            internal TrackingRenderer(
                TrackingRendererFactory owner,
                int creationNumber,
                string identity)
            {
                this.owner = owner;
                CreationNumber = creationNumber;
                Identity = identity;
            }

            private int CreationNumber { get; }

            internal string Identity { get; }

            internal bool IsDisposed => Volatile.Read(ref disposed) != 0;

            public void RenderOpaque(ShaderProgram program)
            {
            }

            public void RenderTransparent(ShaderProgram program)
            {
            }

            public void Dispose()
            {
                Assert.Equal(0, Interlocked.Exchange(ref disposed, 1));
                owner.DisposedCount++;
                if (CreationNumber == owner.FailDisposeAtCreation)
                    throw new RendererDisposeFailure();
            }
        }
    }

    private sealed class SaveWorkspace : IDisposable
    {
        internal SaveWorkspace()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "VoxelEngine1",
                "native-world-save",
                Guid.NewGuid().ToString("N"));
            QuadsDirectory = Path.Combine(Root, "quads");
        }

        internal string Root { get; }

        internal string QuadsDirectory { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class RendererFactoryFailure : Exception
    {
        public RendererFactoryFailure() { }
        public RendererFactoryFailure(string message) : base(message) { }
        public RendererFactoryFailure(string message, Exception innerException) : base(message, innerException) { }
    }

    private sealed class RendererDisposeFailure : Exception
    {
        public RendererDisposeFailure() { }
        public RendererDisposeFailure(string message) : base(message) { }
        public RendererDisposeFailure(string message, Exception innerException) : base(message, innerException) { }
    }

    private static void ValidateNegativeBlockEditSurvivesSaveReloadAndMovementEvidence(global::MVoxelEngine1.Infrastructure.Models.GameSettings settings, global::MVoxelEngine1.Tests.NativeWorldTests.SaveWorkspace workspace, string editedIdentity)
    {

        NativeWorldSaveImportPlan plan =
            NativeWorldSaveImportPlan.Create(
                workspace.QuadsDirectory,
                settings);
        Assert.Equal(1, plan.ChunkCount);
        var secondAtlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        var secondFactory = new TrackingRendererFactory();
        using NativeGtrtPipeline ownedPipeline14 = NativeGtrtPipeline.Create(
                secondAtlas,
                settings,
                generationWorkerCount: 2,
                meshWorkerCount: 2,
                streamGeneration: true,
                savePlan: plan);
        using NativeWorld secondWorld = NativeWorld.CreateForTesting(
            ownedPipeline14,
            seed: 123456,
            secondFactory.Create,
            workspace.QuadsDirectory);

        Assert.Equal(
            CustomTransparentBlockId,
            secondWorld.GetBlock(-1, 0, -1));
        Assert.Equal(editedIdentity, secondFactory.LiveBankIdentity);
        Assert.Equal(0, secondWorld.Save());

        secondWorld.PlayerChunkPosition = (1, 0, 0);
        secondWorld.PlayerChunkPosition = (0, 0, 0);

        Assert.Equal(editedIdentity, secondFactory.LiveBankIdentity);
        Assert.Equal(
            CustomTransparentBlockId,
            secondWorld.GetBlock(-1, 0, -1));

    }

    private static void FinishFailedAtomicSaveKeepsThePriorQuadAndDirtyEditPhase(global::MVoxelEngine1.Infrastructure.Models.GameSettings settings, global::MVoxelEngine1.Tests.NativeWorldTests.SaveWorkspace workspace, out bool failPublication, global::MVoxelEngine1.WorldGeneration.Native.NativeWorld world, string quadPath)
    {
        byte[] firstHash = SHA256.HashData(File.ReadAllBytes(quadPath));
        ushort secondPrevious = world.GetBlock(1, 0, 0);
        ushort secondBlock = secondPrevious == 0
            ? SoilId
            : (ushort)0;
        Assert.True(world.SetBlock(1, 0, 0, secondBlock));

        failPublication = true;
        try
        {
            Assert.ThrowsAny<IOException>(() => world.Save());
        }
        finally
        {
            failPublication = false;
        }

        Assert.True(firstHash.AsSpan().SequenceEqual(
            SHA256.HashData(File.ReadAllBytes(quadPath))));
        Assert.Empty(Directory.GetFiles(
            workspace.QuadsDirectory,
            ".*.tmp"));
        Assert.Equal(1, world.Save());
        Assert.False(firstHash.AsSpan().SequenceEqual(
            SHA256.HashData(File.ReadAllBytes(quadPath))));
        Assert.Equal(0, world.Save());
        world.Dispose();

        NativeWorldSaveImportPlan plan =
            NativeWorldSaveImportPlan.Create(
                workspace.QuadsDirectory,
                settings);
        Assert.Equal(2, plan.ChunkCount);
        var reloadAtlas = new BlockTextureAtlas(
            BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        using NativeGtrtPipeline ownedPipeline13 = NativeGtrtPipeline.Create(
                reloadAtlas,
                settings,
                generationWorkerCount: 2,
                meshWorkerCount: 2,
                savePlan: plan);
        using NativeWorld reloaded = NativeWorld.CreateForTesting(
            ownedPipeline13,
            seed: 123456,
            new TrackingRendererFactory().Create);
        Assert.Equal(
            CustomTransparentBlockId,
            reloaded.GetBlock(0, 0, 0));
        Assert.Equal(
            CustomTransparentBlockId,
            reloaded.GetBlock(4, 0, 0));
        Assert.Equal(secondBlock, reloaded.GetBlock(1, 0, 0));

    }
}
