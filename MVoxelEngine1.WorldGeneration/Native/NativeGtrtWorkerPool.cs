using System.Diagnostics;
using MVoxelEngine1.Infrastructure.Diagnostics;
using Supprocom.NativeAllocationManagement;

namespace MVoxelEngine1.WorldGeneration.Native;
internal sealed class NativeGtrtWorkerPool : IDisposable
{
    private static readonly NativeLeaseAction<byte> WarmSessionAction = static (scoped NativeLeaseView<byte> owner) =>
    {
        _ = new NativeGtrtSessionView(owner.AsSpan());
    };
    private static readonly TimeSpan WorkerStartTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WorkerCompletionTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan WorkerJoinTimeout = TimeSpan.FromSeconds(30);
    private readonly NativeGtrtSession session;
    private readonly ManualResetEvent readyGate = new(false);
    private readonly ManualResetEvent armedGate = new(false);
    private readonly ManualResetEvent publicationGate = new(false);
    private readonly ManualResetEvent generationCompletionGate = new(false);
    private readonly ManualResetEvent completionGate = new(false);
    private readonly ManualResetEvent leadFinished = new(false);
    private readonly NativeGtrtWorker[] workers;
    private readonly NativeLeaseAction<byte> validateCompletionAction;
    private readonly bool streamGeneration;
    private readonly int generationWorkerCount;
    private readonly int meshWorkerCount;
    private readonly int runtimeGenerationWorkerCount;
    private readonly int runtimeMeshWorkerCount;
    private int activeGenerationWorkerCount;
    private int activeMeshWorkerCount;
    private int readyWorkerCount;
    private int remainingArmWorkerCount;
    private int remainingGenerationWorkerCount;
    private int remainingMeshWorkerCount;
    private int remainingWorkerCount;
    private const int NeverRun = 0;
    private const int Running = 1;
    private const int RunFinished = 2;
    private const int Unusable = 3;
    private int runState;
    private int shutdownRequested;
    private int workerFaulted;
    private int startupPerformanceEnabled;
    private int disposed;
    private int runEpoch;
    private bool completionValid;
    private NativeGtrtFailureCode completionFailure;
    private bool completionCanceled;
    internal bool CanGrowPacketStorage => completionFailure == NativeGtrtFailureCode.PacketStorageExhausted && !completionCanceled;

    internal Action<bool>? BeforeWorkForTesting { get; set; }

    private long initialGenerationMilliseconds = -1;
    private long initialMeshMilliseconds = -1;
    internal NativeGtrtWorkerPool(NativeGtrtSession session, int generationWorkerCount, int meshWorkerCount, bool streamGeneration = false, int? runtimeGenerationWorkerCount = null, int? runtimeMeshWorkerCount = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generationWorkerCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(meshWorkerCount);
        int runtimeGeneration = runtimeGenerationWorkerCount ?? generationWorkerCount;
        int runtimeMesh = runtimeMeshWorkerCount ?? meshWorkerCount;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runtimeGeneration, nameof(runtimeGenerationWorkerCount));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runtimeMesh, nameof(runtimeMeshWorkerCount));
        int maximumGeneration = Math.Max(generationWorkerCount, runtimeGeneration);
        int maximumMesh = Math.Max(meshWorkerCount, runtimeMesh);
        _ = StartupPerformanceRecorder.IsRunning;
        this.session = session;
        this.streamGeneration = streamGeneration;
        validateCompletionAction = ValidateCompletion;
        workers = new NativeGtrtWorker[checked(maximumGeneration + maximumMesh)];
        this.generationWorkerCount = generationWorkerCount;
        this.meshWorkerCount = meshWorkerCount;
        this.runtimeGenerationWorkerCount = runtimeGeneration;
        this.runtimeMeshWorkerCount = runtimeMesh;
        int workerOffset = 0;
        for (int index = 0; index < maximumGeneration; index++)
        {
            workers[workerOffset++] = new NativeGtrtWorker(this, session, index, NativeGtrtWorkerKind.Generation);
        }

        for (int index = 0; index < maximumMesh; index++)
        {
            workers[workerOffset++] = new NativeGtrtWorker(this, session, index, NativeGtrtWorkerKind.Mesh);
        }

        try
        {
            foreach (NativeGtrtWorker worker in workers)
                worker.Start();
            if (!readyGate.WaitOne(WorkerStartTimeout))
                throw new TimeoutException("The native GTRT workers did not enter their start gate.");
        }
        catch
        {
            Volatile.Write(ref shutdownRequested, 1);
            SignalWorkers();
            JoinWorkers();
            DisposeWaitHandles();
            throw;
        }
    }

    internal long MaximumManagedAllocationBytes
    {
        get
        {
            long maximum = 0;
            foreach (NativeGtrtWorker worker in workers)
                maximum = Math.Max(maximum, worker.ManagedAllocationBytes);
            return maximum;
        }
    }

    internal long InitialGenerationMilliseconds => Volatile.Read(ref initialGenerationMilliseconds);
    internal long InitialMeshMilliseconds => Volatile.Read(ref initialMeshMilliseconds);
    internal int WorkerCount => workers.Length;
    internal int ActiveGenerationWorkerCount => activeGenerationWorkerCount;
    internal int ActiveMeshWorkerCount => activeMeshWorkerCount;

    internal void CopyAllocationSamples(Span<NativeWorkerAllocationSample> destination)
    {
        if (destination.Length < workers.Length)
            throw new ArgumentException("The worker allocation destination is too small.", nameof(destination));
        for (int index = 0; index < workers.Length; index++)
            destination[index] = workers[index].AllocationSample;
    }

    // The first generation worker runs the action and, when the action starts a run, does its own share of it.
    // The action must not throw.
    internal void Lead(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        NativeGtrtWorker leader = workers[0];
        if (leader.Fault is not null)
            throw new InvalidOperationException("A native GTRT worker is not available.", leader.Fault);
        // A run that could not start stops every worker thread without a fault.
        if (ShutdownRequested)
            throw new InvalidOperationException("The native GTRT worker pool is not idle.");
        leadFinished.Reset();
        leader.Lead(action);
    }

    internal bool LeadFinished => leadFinished.WaitOne(0);

    internal void WaitForLead() => leadFinished.WaitOne();

    internal void Run(long seed, int centerChunkX, int centerChunkY, int centerChunkZ)
    {
        int priorState;
        while (true)
        {
            priorState = Volatile.Read(ref runState);
            if ((priorState != NeverRun && priorState != RunFinished) || Interlocked.CompareExchange(ref runState, Running, priorState) != priorState)
            {
                if (priorState == NeverRun || priorState == RunFinished)
                    continue;
                throw new InvalidOperationException("The native GTRT worker pool is not idle.");
            }

            break;
        }

        completionFailure = NativeGtrtFailureCode.None;
        FinishRunPhase(seed, centerChunkX, centerChunkY, centerChunkZ, priorState);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        int priorState = Interlocked.Exchange(ref runState, Unusable);
        Volatile.Write(ref shutdownRequested, 1);
        if (priorState == Running)
            session.RequestCancellation();
        SignalWorkers();
        publicationGate.Set();
        generationCompletionGate.Set();
        JoinWorkers();
        DisposeWaitHandles();
    }

    private void SignalWorkers()
    {
        foreach (NativeGtrtWorker worker in workers)
            worker.Signal();
    }

    private void DisposeWaitHandles()
    {
        foreach (NativeGtrtWorker worker in workers)
            worker.Dispose();
        generationCompletionGate.Dispose();
        publicationGate.Dispose();
        armedGate.Dispose();
        completionGate.Dispose();
        leadFinished.Dispose();
        readyGate.Dispose();
    }

    private bool ShutdownRequested => Volatile.Read(ref shutdownRequested) != 0;

    private void NotifyReady()
    {
        int count = Interlocked.Increment(ref readyWorkerCount);
        if (count == workers.Length)
            readyGate.Set();
    }

    private void NotifyArmed()
    {
        if (Interlocked.Decrement(ref remainingArmWorkerCount) == 0)
            armedGate.Set();
    }

    private void NotifyStageCompleted(NativeGtrtWorkerKind kind)
    {
        if (Volatile.Read(ref runState) == Running)
        {
            if (kind == NativeGtrtWorkerKind.Generation)
            {
                int remainingGeneration = Interlocked.Decrement(ref remainingGenerationWorkerCount);
                if (remainingGeneration == 0)
                {
                    if (Volatile.Read(ref startupPerformanceEnabled) != 0)
                    {
                        Volatile.Write(ref initialGenerationMilliseconds, StartupPerformanceRecorder.CompleteInitialGeneration());
                        if (!streamGeneration)
                        {
                            StartupPerformanceRecorder.BeginInitialChunkMeshBuild();
                        }
                    }

                    generationCompletionGate.Set();
                }
            }
            else
            {
                int remainingMesh = Interlocked.Decrement(ref remainingMeshWorkerCount);
                if (remainingMesh == 0 && Volatile.Read(ref startupPerformanceEnabled) != 0)
                {
                    Volatile.Write(ref initialMeshMilliseconds, StartupPerformanceRecorder.CompleteInitialChunkMeshBuild());
                }
            }
        }
    }

    private void NotifyWorkerFinished()
    {
        int remaining = Interlocked.Decrement(ref remainingWorkerCount);
        if (remaining == 0)
            completionGate.Set();
    }

    private void JoinWorkers()
    {
        foreach (NativeGtrtWorker worker in workers)
        {
            if (!worker.Join(WorkerJoinTimeout))
            {
                throw new TimeoutException("A native GTRT worker did not stop.");
            }
        }
    }

    private void ValidateCompletion(scoped NativeLeaseView<byte> owner)
    {
        var view = new NativeGtrtSessionView(owner.AsSpan());
        ref NativeGtrtSessionState state = ref view.State;
        completionFailure = (NativeGtrtFailureCode)Volatile.Read(ref state.FailureCode);
        completionCanceled = Volatile.Read(ref state.CancellationState) != 0;
        completionValid = completionFailure == NativeGtrtFailureCode.None && Volatile.Read(ref state.RemainingColumns) == 0 && Volatile.Read(ref state.RemainingChunks) == 0 && Volatile.Read(ref state.ReadyPacketCount) == state.PlannedMeshes && state.PlannedMeshes + state.RetainedPackets == view.RequiredChunkCount && Volatile.Read(ref state.ClaimedGenerationCount) == 0 && Volatile.Read(ref state.ClaimedMeshCount) == 0;
    }

    private enum NativeGtrtWorkerKind
    {
        Generation,
        Mesh
    }

    private sealed class NativeGtrtWorker : IDisposable
    {
        private readonly NativeGtrtWorkerPool owner;
        private readonly NativeGtrtSession session;
        private readonly int workerIndex;
        private readonly NativeGtrtWorkerKind kind;
        private readonly NativeLeaseAction<byte> workAction;
        private readonly Thread thread;
        private readonly AutoResetEvent startSignal = new(false);
        private bool started;
        private int measuredRunEpoch;
        private Action? leadAction;
        internal NativeGtrtWorker(NativeGtrtWorkerPool owner, NativeGtrtSession session, int workerIndex, NativeGtrtWorkerKind kind)
        {
            this.owner = owner;
            this.session = session;
            this.workerIndex = workerIndex;
            this.kind = kind;
            workAction = kind == NativeGtrtWorkerKind.Generation ? RunGeneration : RunMesh;
            thread = new Thread(Run)
            {
                IsBackground = true,
                Name = $"Native GTRT {kind} {workerIndex}"};
        }

        internal Exception? Fault { get; private set; }
        internal long ManagedAllocationBytes { get; private set; }
        internal NativeWorkerAllocationSample AllocationSample { get; private set; }
        internal int MeasuredRunEpoch => Volatile.Read(ref measuredRunEpoch);
        internal bool ActiveForRun => kind == NativeGtrtWorkerKind.Generation ? workerIndex < owner.activeGenerationWorkerCount : workerIndex < owner.activeMeshWorkerCount;

        internal void Start()
        {
            thread.UnsafeStart();
            started = true;
        }

        internal void Signal() => startSignal.Set();
        internal bool IsCurrentThread => Thread.CurrentThread == thread;

        internal void Lead(Action action)
        {
            Volatile.Write(ref leadAction, action);
            startSignal.Set();
        }

        public void Dispose() => startSignal.Dispose();
        internal bool Join(TimeSpan timeout) => !started || thread.Join(timeout);
        private void Run()
        {
            session.Access(WarmSessionAction);
            startSignal.Set();
            startSignal.WaitOne();
            _ = startSignal.WaitOne(0);
            _ = owner.publicationGate.WaitOne(0);
            _ = owner.generationCompletionGate.WaitOne(0);
            _ = owner.armedGate.WaitOne(0);
            _ = owner.completionGate.WaitOne(0);
            AllocationSample = new NativeWorkerAllocationSample(Environment.CurrentManagedThreadId, workerIndex, kind == NativeGtrtWorkerKind.Generation, 0, 0, 0, 0);
            owner.NotifyReady();
            while (true)
            {
                startSignal.WaitOne();
                if (owner.ShutdownRequested)
                    return;
                Action? lead = Interlocked.Exchange(ref leadAction, null);
                if (lead is null)
                {
                    long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                    owner.NotifyArmed();
                    RunStage(allocationStart);
                }
                else
                {
                    lead();
                    owner.leadFinished.Set();
                }

                if (Fault is not null || owner.ShutdownRequested)
                    return;
            }
        }

        // One worker's part of a run, after it has been counted as armed.
        internal void RunStage(long allocationStart)
        {
            long workStart = allocationStart;
            long workEnd = allocationStart;
            try
            {
                owner.publicationGate.WaitOne();
                if (owner.ShutdownRequested)
                    return;
                if (kind == NativeGtrtWorkerKind.Mesh && !owner.streamGeneration)
                {
                    owner.generationCompletionGate.WaitOne();
                    if (owner.ShutdownRequested)
                        return;
                }

                workStart = GC.GetAllocatedBytesForCurrentThread();
                owner.BeforeWorkForTesting?.Invoke(kind == NativeGtrtWorkerKind.Generation);
                session.Access(workAction);
                workEnd = GC.GetAllocatedBytesForCurrentThread();
            }
#pragma warning disable CA1031 // Every worker fault must reach the coordinator after its completion gate is signalled; arbitrary NAM faults cannot terminate the worker silently.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                Fault = exception;
                // The faulted worker's chunks never complete, so mesh workers must stop waiting for them.
                Volatile.Write(ref owner.workerFaulted, 1);
            }
            finally
            {
                owner.NotifyStageCompleted(kind);
                owner.NotifyWorkerFinished();
                long allocationEnd = GC.GetAllocatedBytesForCurrentThread();
                long allocated = allocationEnd - allocationStart;
                if (allocated >= ManagedAllocationBytes)
                {
                    ManagedAllocationBytes = allocated;
                    AllocationSample = new NativeWorkerAllocationSample(Environment.CurrentManagedThreadId, workerIndex, kind == NativeGtrtWorkerKind.Generation, workStart - allocationStart, workEnd - workStart, allocationEnd - workEnd, allocated);
                }

                Volatile.Write(ref measuredRunEpoch, owner.runEpoch);
            }
        }

        private void RunGeneration(scoped NativeLeaseView<byte> ownerView)
        {
            var sessionView = new NativeGtrtSessionView(ownerView.AsSpan());
            NativeGameSnapshotView game = sessionView.GameSnapshot;
            while (sessionView.State.FailureCode == 0 && sessionView.TryClaimGeneration(out NativeWorkItem work))
            {
                NativeColumnRecord column = sessionView.Columns[work.RecordIndex];
                int biomeIndex = game.SelectBiomeIndex(sessionView.State.Seed, column.ChunkX, column.ChunkZ);
                NativeBiomeDescriptor biome = game.Biomes[biomeIndex];
                if (!NativeColumnProfileGenerator.TryGenerate(ref sessionView, workerIndex, in work, biomeIndex, in biome) || !sessionView.TryCompleteGeneration(in work))
                {
                    return;
                }
            }
        }

        private void RunMesh(scoped NativeLeaseView<byte> ownerView)
        {
            var sessionView = new NativeGtrtSessionView(ownerView.AsSpan());
            while (!sessionView.CancellationRequested && sessionView.State.FailureCode == 0 && Volatile.Read(ref owner.workerFaulted) == 0 && Volatile.Read(ref sessionView.State.RemainingChunks) != 0)
            {
                if (!sessionView.TryClaimMesh(out NativeWorkItem work))
                {
                    Thread.Yield();
                    continue;
                }

                long buildStart = Stopwatch.GetTimestamp();
                if (!NativeGeneratedMesh.TryBuild(ref sessionView, in work, workerIndex))
                {
                    return;
                }

                StartupPerformanceRecorder.RecordFirstChunkBuild(Stopwatch.GetElapsedTime(buildStart));
            }
        }
    }

    private void CompleteRunPhase(bool leading)
    {

        publicationGate.Set();
        if (leading)
            workers[0].RunStage(GC.GetAllocatedBytesForCurrentThread());
        if (!completionGate.WaitOne(WorkerCompletionTimeout))
        {
            session.RequestCancellation();
            throw new TimeoutException("The native GTRT workers did not complete their work.");
        }

        foreach (NativeGtrtWorker worker in workers)
        {
            if (!worker.ActiveForRun)
                continue;
            while (worker.MeasuredRunEpoch != runEpoch)
                Thread.Yield();
            if (worker.Fault is not null)
            {
                throw new InvalidOperationException("A native GTRT worker failed.", worker.Fault);
            }
        }

        Volatile.Write(ref runState, RunFinished);
        completionValid = false;
        completionFailure = NativeGtrtFailureCode.None;
        session.Access(validateCompletionAction);
        if (!completionValid)
        {
            throw new InvalidOperationException($"Native GTRT work did not complete. " + $"Failure code: {completionFailure}.");
        }

        Volatile.Write(ref runState, RunFinished);

    }

    private void FinishRunPhase(long seed, int centerChunkX, int centerChunkY, int centerChunkZ, int priorState)
    {
        completionCanceled = false;
        foreach (NativeGtrtWorker worker in workers)
        {
            if (worker.Fault is not null)
            {
                Volatile.Write(ref runState, Unusable);
                throw new InvalidOperationException("A native GTRT worker is not available.", worker.Fault);
            }
        }

        armedGate.Reset();
        publicationGate.Reset();
        generationCompletionGate.Reset();
        completionGate.Reset();
        Volatile.Write(ref startupPerformanceEnabled, 0);
        activeGenerationWorkerCount = priorState == NeverRun ? generationWorkerCount : runtimeGenerationWorkerCount;
        activeMeshWorkerCount = priorState == NeverRun ? meshWorkerCount : runtimeMeshWorkerCount;
        remainingWorkerCount = checked(activeGenerationWorkerCount + activeMeshWorkerCount);
        remainingArmWorkerCount = remainingWorkerCount;
        remainingGenerationWorkerCount = activeGenerationWorkerCount;
        remainingMeshWorkerCount = activeMeshWorkerCount;
        runEpoch = checked(runEpoch + 1);
        bool leading = workers[0].IsCurrentThread;
        try
        {
            if (leading)
                NotifyArmed();
            foreach (NativeGtrtWorker worker in workers)
                if (worker.ActiveForRun && !(leading && worker == workers[0]))
                    worker.Signal();
            if (!armedGate.WaitOne(WorkerStartTimeout))
                throw new TimeoutException("The native GTRT workers did not arm before seed publication.");
            session.PrepareRun(seed, centerChunkX, centerChunkY, centerChunkZ);
            if (priorState == NeverRun && StartupPerformanceRecorder.IsRunning)
            {
                Volatile.Write(ref startupPerformanceEnabled, 1);
                StartupPerformanceRecorder.BeginInitialGeneration();
                if (streamGeneration)
                    StartupPerformanceRecorder.BeginInitialChunkMeshBuild();
            }
        }
        catch
        {
            Volatile.Write(ref shutdownRequested, 1);
            Volatile.Write(ref runState, Unusable);
            publicationGate.Set();
            generationCompletionGate.Set();
            SignalWorkers();
            throw;
        }
        CompleteRunPhase(leading);

    }
}
