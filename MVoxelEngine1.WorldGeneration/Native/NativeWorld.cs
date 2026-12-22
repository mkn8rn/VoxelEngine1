using System.Runtime.ExceptionServices;
using MVoxelEngine1.Graphics;
using MVoxelEngine1.Graphics.Terrain;
using MVoxelEngine1.Graphics.Textures;
using MVoxelEngine1.Infrastructure.Loaders;
using MVoxelEngine1.Infrastructure.Managers;
using MVoxelEngine1.Infrastructure.Models;
using OpenTK.Graphics.OpenGL4;
using Supprocom.NativeAllocationManagement;

namespace MVoxelEngine1.WorldGeneration.Native;
public sealed class NativeWorld : IDisposable, IPlayerChunkPositionSink
{
    private static readonly NativeChunkRendererFactory OpenGlRendererFactory = CreateOpenGlRenderer;
    private static readonly NativeChunkRendererFactory HeadlessRendererFactory = static (in NativeChunkRenderPacketDescriptor descriptor, ReadOnlySpan<uint> opaqueWords, ReadOnlySpan<uint> transparentWords) => null;
    private readonly NativeGtrtPipeline pipeline;
    private readonly NativeChunkRendererFactory rendererFactory;
    private readonly NativeChunkRenderPacketAction uploadPacketAction;
    private readonly NativeGtrtAllocationMonitor? allocationMonitor;
    private readonly int ownerThreadId;
    private readonly string? quadsDirectory;
    private INativeChunkRenderer? [] currentRenderers;
    private INativeChunkRenderer? [] stagingRenderers;
    private long[] currentPacketIds;
    private long[] stagingPacketIds;
    private readonly bool[] stagingOwned;
    private (int cx, int cy, int cz) playerChunkPosition;
    private int stagingCount;
    private int disposed;
    private bool inspectingPackets;
    private bool moving;
    private (int cx, int cy, int cz) movingTarget;
    private int revisionBeforeMove;
    public Guid ID { get; private set; }
    public Guid RegionID { get; private set; }

    public int Revision
    {
        get
        {
            ValidateOwner();
            return moving ? revisionBeforeMove : pipeline.CompletedRunCount;
        }
    }

    private NativeWorld(NativeGtrtPipeline pipeline, long seed, NativeChunkRendererFactory rendererFactory, string? quadsDirectory, NativeGtrtAllocationMonitor? allocationMonitor)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(rendererFactory);
        this.pipeline = pipeline;
        this.rendererFactory = rendererFactory;
        this.quadsDirectory = quadsDirectory;
        this.allocationMonitor = allocationMonitor;
        ownerThreadId = Environment.CurrentManagedThreadId;
        currentRenderers = new INativeChunkRenderer? [pipeline.RequiredPacketCount];
        stagingRenderers = new INativeChunkRenderer? [pipeline.RequiredPacketCount];
        currentPacketIds = new long[pipeline.RequiredPacketCount];
        stagingPacketIds = new long[pipeline.RequiredPacketCount];
        stagingOwned = new bool[pipeline.RequiredPacketCount];
        uploadPacketAction = UploadPacket;
        try
        {
            allocationMonitor?.Prepare(pipeline);
            pipeline.Run(seed);
            PublishReadyPackets();
        }
        catch (Exception failure)
        {
            Exception? monitorFailure = null;
            try
            {
                allocationMonitor?.Dispose();
            }
#pragma warning disable CA1031 // Renderer callbacks may throw arbitrary exceptions; finish releasing the entire renderer bank and rethrow or aggregate the original fault.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                monitorFailure = exception;
            }

            Exception? cleanupFailure = ReleaseAfterConstructionFailure();
            if (monitorFailure is not null)
                throw cleanupFailure is null ? new AggregateException(failure, monitorFailure) : new AggregateException(failure, monitorFailure, cleanupFailure);
            if (cleanupFailure is null)
                ExceptionDispatchInfo.Capture(failure).Throw();
            throw new AggregateException(failure, cleanupFailure);
        }
    }

    public static NativeWorld CreateOpenGl(BlockTextureAtlas textureAtlas) => Create(textureAtlas, OpenGlRendererFactory);
    public static NativeWorld CreateHeadless(BlockTextureAtlas textureAtlas) => Create(textureAtlas, HeadlessRendererFactory);
    public static NativeWorld CreateHeadless(BlockTextureAtlas textureAtlas, NativeGtrtAllocationMonitor allocationMonitor)
    {
        ArgumentNullException.ThrowIfNull(allocationMonitor);
        return Create(textureAtlas, HeadlessRendererFactory, allocationMonitor);
    }

    private static NativeWorld Create(BlockTextureAtlas textureAtlas, NativeChunkRendererFactory rendererFactory, NativeGtrtAllocationMonitor? allocationMonitor = null)
    {
        ArgumentNullException.ThrowIfNull(textureAtlas);
        var loader = new WorldLoader();
        loader.ChooseWorld(FlagManager.flags.worldName, FlagManager.flags.seed);
        string preparedQuadsDirectory = Path.Combine(loader.currentWorldSaveDirectory, loader.RegionID.ToString(), WorldLoader.SavedQuadsDirectoryName);
        NativeWorldSaveImportPlan savePlan = NativeWorldSaveImportPlan.Create(preparedQuadsDirectory, GameManager.settings);
        NativeGtrtPipeline preparedPipeline = NativeGtrtPipeline.Create(textureAtlas, savePlan);
        NativeWorld world = CreateOwned(preparedPipeline, loader.seed, rendererFactory, preparedQuadsDirectory, allocationMonitor);
        world.ID = loader.ID;
        world.RegionID = loader.RegionID;
        return world;
    }

    internal static NativeWorld CreateForTesting(NativeGtrtPipeline pipeline, long seed, NativeChunkRendererFactory rendererFactory, string? quadsDirectory = null, NativeGtrtAllocationMonitor? allocationMonitor = null) => CreateOwned(pipeline, seed, rendererFactory, quadsDirectory, allocationMonitor);
    public (int cx, int cy, int cz) PlayerChunkPosition
    {
        get
        {
            ValidateOwner();
            return playerChunkPosition;
        }

        set
        {
            ValidateMutation();
            CompleteMovement();
            if (value == playerChunkPosition)
                return;
            StartMovement(value);
            FinishMovement();
        }
    }

    // For a caller that draws frames. It publishes a finished move and starts the next one without waiting,
    // so only the target of the latest call counts.
    public void MoveInBackground((int cx, int cy, int cz) target)
    {
        ValidateMutation();
        if (moving)
        {
            if (!pipeline.MoveFinished)
                return;
            FinishMovement();
        }

        if (target != playerChunkPosition)
            StartMovement(target);
    }

    internal void CompleteMovement()
    {
        ValidateOwnerThread();
        if (moving)
            FinishMovement();
    }

    private void StartMovement((int cx, int cy, int cz) target)
    {
        int revision = pipeline.CompletedRunCount;
        pipeline.StartMove(target.cx, target.cy, target.cz);
        movingTarget = target;
        revisionBeforeMove = revision;
        moving = true;
    }

    private void FinishMovement()
    {
        moving = false;
        _ = pipeline.FinishMove();
        bool bankPublished = false;
        try
        {
            PublishReadyPackets(commitBlockEdit: false, out bankPublished);
            playerChunkPosition = movingTarget;
        }
        catch
        {
            if (bankPublished)
                playerChunkPosition = movingTarget;
            throw;
        }
    }

    internal int RendererSlotCount => currentRenderers.Length;
    internal NativeStreamingStatistics StreamingStatistics
    {
        get
        {
            CompleteMovement();
            return pipeline.StreamingStatistics;
        }
    }

    public ushort GetBlock(int worldX, int worldY, int worldZ)
    {
        ValidateOwner();
        CompleteMovement();
        return pipeline.GetBlock(worldX, worldY, worldZ);
    }

    public bool SetBlock(int worldX, int worldY, int worldZ, ushort blockId)
    {
        ValidateMutation();
        CompleteMovement();
        if (!pipeline.BeginBlockEdit(worldX, worldY, worldZ, blockId))
        {
            return false;
        }

        bool bankPublished = false;
        try
        {
            PublishReadyPackets(commitBlockEdit: true, out bankPublished);
            return true;
        }
        catch (Exception failure)
        {
            if (bankPublished)
                throw;
            Exception? rollbackFailure = null;
            try
            {
                pipeline.RollbackBlockEdit();
            }
#pragma warning disable CA1031 // Renderer callbacks may throw arbitrary exceptions; finish releasing the entire renderer bank and rethrow or aggregate the original fault.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                rollbackFailure = exception;
            }

            if (rollbackFailure is null)
                ExceptionDispatchInfo.Capture(failure).Throw();
            throw new AggregateException(failure, rollbackFailure);
        }
    }

    public int Save()
    {
        ValidateMutation();
        CompleteMovement();
        if (quadsDirectory is null)
        {
            throw new InvalidOperationException("The native world does not have a save directory.");
        }

        return pipeline.SaveDirtyChunks(quadsDirectory);
    }

    public void Render(ShaderProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        ValidateOwner();
        if (rendererFactory == HeadlessRendererFactory)
            throw new InvalidOperationException("A headless world cannot execute OpenGL rendering.");
        ChunkRender.ProcessPendingDeletes();
        GL.DepthMask(true);
        foreach (INativeChunkRenderer? renderer in currentRenderers)
            renderer?.RenderOpaque(program);
        GL.DepthMask(false);
        foreach (INativeChunkRenderer? renderer in currentRenderers)
            renderer?.RenderTransparent(program);
        GL.DepthMask(true);
    }

    public void Dispose()
    {
        ValidateOwnerThread();
        if (inspectingPackets)
#pragma warning disable CA1065 // Reject disposal during an active native packet borrow before changing state; inspection and owner-thread tests require the world to remain usable after rejection.
            throw new InvalidOperationException("The native world is being inspected.");
#pragma warning restore CA1065
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        Exception? failure = null;
        try
        {
            CompleteMovement();
        }
#pragma warning disable CA1031 // A failed move has already rolled back; save the edits and release everything before reporting it.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            failure = exception;
        }

        if (quadsDirectory is not null)
        {
            try
            {
                _ = pipeline.SaveDirtyChunks(quadsDirectory);
            }
#pragma warning disable CA1031 // Renderer callbacks may throw arbitrary exceptions; finish releasing the entire renderer bank and rethrow or aggregate the original fault.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                failure = Combine(failure, exception);
            }
        }

        failure = Combine(failure, ReleaseRendererSet(currentRenderers));
        failure = Combine(failure, ReleaseRendererSet(stagingRenderers));
        try
        {
            pipeline.Dispose();
        }
#pragma warning disable CA1031 // Renderer callbacks may throw arbitrary exceptions; finish releasing the entire renderer bank and rethrow or aggregate the original fault.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            failure = Combine(failure, exception);
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public void InspectRenderPackets(NativeChunkRenderPacketAction inspector)
    {
        ValidateMutation();
        CompleteMovement();
        inspectingPackets = true;
        try
        {
            pipeline.InspectRenderPackets(inspector);
        }
        finally
        {
            inspectingPackets = false;
        }
    }

    internal void InspectState(NativeLeaseAction<byte> inspector)
    {
        ValidateMutation();
        CompleteMovement();
        inspectingPackets = true;
        try
        {
            pipeline.InspectState(inspector);
        }
        finally
        {
            inspectingPackets = false;
        }
    }

    private void ValidateMutation()
    {
        ValidateOwner();
        if (inspectingPackets)
            throw new InvalidOperationException("The native world is being inspected.");
    }

    private void PublishReadyPackets()
    {
        PublishReadyPackets(commitBlockEdit: false, out _);
    }

    private void PublishReadyPackets(bool commitBlockEdit, out bool bankPublished)
    {
        bankPublished = false;
        stagingCount = 0;
        try
        {
            int consumed = pipeline.ConsumeReadyPackets(uploadPacketAction);
            if (consumed != stagingRenderers.Length || stagingCount != stagingRenderers.Length)
            {
                throw new InvalidOperationException("The native renderer bank did not receive every packet.");
            }

            if (commitBlockEdit)
                pipeline.CommitBlockEdit();
            INativeChunkRenderer? [] previous = currentRenderers;
            currentRenderers = stagingRenderers;
            stagingRenderers = previous;
            (currentPacketIds, stagingPacketIds) = (stagingPacketIds, currentPacketIds);
            bankPublished = true;
            Exception? releaseFailure = ReleasePreviousRenderers();
            if (releaseFailure is not null)
                ExceptionDispatchInfo.Capture(releaseFailure).Throw();
        }
        catch (Exception failure)
        {
            Exception? releaseFailure = ReleaseStagedRenderers();
            if (releaseFailure is null)
                ExceptionDispatchInfo.Capture(failure).Throw();
            throw new AggregateException(failure, releaseFailure);
        }
        finally
        {
            stagingCount = 0;
        }
    }

    private void UploadPacket(in NativeChunkRenderPacketDescriptor descriptor, ReadOnlySpan<uint> opaqueWords, ReadOnlySpan<uint> transparentWords)
    {
        if ((uint)stagingCount >= (uint)stagingRenderers.Length)
        {
            throw new InvalidOperationException("The native renderer bank received too many packets.");
        }

        int index = pipeline.GetRendererSlot(in descriptor);
        if (stagingPacketIds[index] != 0)
            throw new InvalidOperationException("Two native packets occupy the same renderer slot.");
        bool retained = currentPacketIds[index] == descriptor.RenderDataId;
        if (!retained)
            allocationMonitor?.BeforeRequiredUpload(in descriptor);
        stagingRenderers[index] = retained ? currentRenderers[index] : rendererFactory(in descriptor, opaqueWords, transparentWords);
        stagingOwned[index] = !retained;
        stagingPacketIds[index] = descriptor.RenderDataId;
        stagingCount++;
    }

    private Exception? ReleasePreviousRenderers()
    {
        Exception? failure = null;
        for (int index = 0; index < stagingRenderers.Length; index++)
        {
            INativeChunkRenderer? renderer = stagingRenderers[index];
            bool retained = stagingPacketIds[index] == currentPacketIds[index];
            stagingRenderers[index] = null;
            stagingPacketIds[index] = 0;
            stagingOwned[index] = false;
            if (retained || renderer is null)
                continue;
            try
            {
                renderer.Dispose();
            }
#pragma warning disable CA1031 // Renderer callbacks may throw arbitrary exceptions; finish releasing the entire renderer bank and rethrow or aggregate the original fault.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                failure ??= exception;
            }
        }

        return failure;
    }

    private Exception? ReleaseStagedRenderers()
    {
        Exception? failure = null;
        for (int index = 0; index < stagingRenderers.Length; index++)
        {
            INativeChunkRenderer? renderer = stagingRenderers[index];
            bool owned = stagingOwned[index];
            stagingRenderers[index] = null;
            stagingPacketIds[index] = 0;
            stagingOwned[index] = false;
            if (!owned || renderer is null)
                continue;
            try
            {
                renderer.Dispose();
            }
#pragma warning disable CA1031 // Renderer callbacks may throw arbitrary exceptions; finish releasing the entire renderer bank and rethrow or aggregate the original fault.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                failure ??= exception;
            }
        }

        return failure;
    }

    private static INativeChunkRenderer? CreateOpenGlRenderer(in NativeChunkRenderPacketDescriptor descriptor, ReadOnlySpan<uint> opaqueWords, ReadOnlySpan<uint> transparentWords) => ChunkRender.UploadNative(in descriptor, opaqueWords, transparentWords);
    private static NativeWorld CreateOwned(NativeGtrtPipeline pipeline, long seed, NativeChunkRendererFactory rendererFactory, string? quadsDirectory, NativeGtrtAllocationMonitor? allocationMonitor = null)
    {
        try
        {
            return new NativeWorld(pipeline, seed, rendererFactory, quadsDirectory, allocationMonitor);
        }
        catch
        {
            pipeline.Dispose();
            throw;
        }
    }

    private Exception? ReleaseAfterConstructionFailure()
    {
        Interlocked.Exchange(ref disposed, 1);
        Exception? failure = ReleaseRendererSet(currentRenderers);
        failure = Combine(failure, ReleaseRendererSet(stagingRenderers));
        try
        {
            pipeline.Dispose();
        }
#pragma warning disable CA1031 // Renderer callbacks may throw arbitrary exceptions; finish releasing the entire renderer bank and rethrow or aggregate the original fault.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            failure = Combine(failure, exception);
        }

        return failure;
    }

    private static Exception? ReleaseRendererSet(INativeChunkRenderer? [] renderers)
    {
        Exception? failure = null;
        foreach (ref INativeChunkRenderer? slot in renderers.AsSpan())
        {
            INativeChunkRenderer? renderer = slot;
            slot = null;
            if (renderer is null)
                continue;
            try
            {
                renderer.Dispose();
            }
#pragma warning disable CA1031 // Renderer callbacks may throw arbitrary exceptions; finish releasing the entire renderer bank and rethrow or aggregate the original fault.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                failure ??= exception;
            }
        }

        return failure;
    }

    private static Exception? Combine(Exception? first, Exception? second) => first is null ? second : second is null ? first : new AggregateException(first, second);
    private void ValidateOwner()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ValidateOwnerThread();
    }

    private void ValidateOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != ownerThreadId)
        {
            throw new InvalidOperationException("The native world must stay on its creating thread.");
        }
    }
}
