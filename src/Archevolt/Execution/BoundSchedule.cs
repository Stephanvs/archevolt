using Archevolt.Scheduling;
using System.Diagnostics;

namespace Archevolt;

public sealed class BoundSchedule : IDisposable
{
    private readonly World _world;
    private readonly SystemInstance[] _instances;
    private readonly SystemInstance?[] _conditions;
    // Plan.Steps and Plan.BatchNodes as arrays. The plan exposes read-only lists, and reading those costs two
    // interface calls per element.
    private readonly PlanStep[] _steps;
    private readonly int[] _batchNodes;
    private readonly int[] _soloNodes;
    // The command buffers of the systems that declare commands, in plan order. A flush step applies those of the
    // systems that ran since the flush before it, and _flushEnds holds where that range ends for each step. Every
    // other buffer is empty.
    private readonly CommandBuffer[] _producers;
    private readonly int[] _flushEnds;
    private readonly NodeTraits[] _traits;
    private readonly WorkItem[] _work;
    private readonly WorkItem[] _ownerWork;
    // The work items of each system that have not yet run to their end. A system whose count is zero after its
    // batch has succeeded. An item that fails or never starts leaves the count above zero.
    private readonly int[] _remaining;
    private readonly bool[] _begun;
    private readonly Action<int> _execute;
    private readonly Action _executeOwners;
    private readonly TimingAccumulator[] _timingAccumulators;
    private readonly SystemTiming[] _timings;
    private bool _timingEnabled;
    private long _checkedRemovals = -1;
    private int _matchedArchetypes;
    private CancellationToken _cancellation;
    private int _ownerCount;
    private int _batchFailed;
    private ScheduleState _state;

    private BoundSchedule(World world, SystemInstance[] instances, SystemInstance?[] conditions, SchedulePlan plan, NodeTraits[] traits)
    {
        _world = world;
        _instances = instances;
        _conditions = conditions;
        Plan = plan;
        _traits = traits;
        _work = new WorkItem[checked(instances.Length * world.MaxConcurrency)];
        _ownerWork = new WorkItem[instances.Length];
        _remaining = new int[instances.Length];
        _begun = new bool[instances.Length];
        _execute = Execute;
        _executeOwners = ExecuteOwners;
        _timingAccumulators = new TimingAccumulator[instances.Length];
        _timings = new SystemTiming[instances.Length];
        _steps = plan.Steps.ToArray();
        _batchNodes = plan.BatchNodes.ToArray();
        var producers = new List<CommandBuffer>();
        _flushEnds = new int[_steps.Length];
        _soloNodes = new int[_steps.Length];
        for (int i = 0; i < _steps.Length; i++)
        {
            var step = _steps[i];
            _soloNodes[i] = step.Kind == StepKind.Batch && step.Count == 1 && NeverPartitions(_batchNodes[step.First]) ? _batchNodes[step.First] : -1;
            for (int ordinal = step.First; ordinal < step.First + step.Count; ordinal++)
                if (instances[_batchNodes[ordinal]].Commands is { } buffer)
                    producers.Add(buffer);
            _flushEnds[i] = producers.Count;
        }
        _producers = producers.ToArray();
        PublishTimings();

        // RunBatch gives such a system one work item: an owner-thread system, one that is not partitionable, and
        // any system of a world without workers.
        bool NeverPartitions(int node) => (traits[node] & (NodeTraits.OwnerThread | NodeTraits.Exclusive)) != 0
            || !instances[node].Descriptor.Partitionable || world.MaxConcurrency == 1;
    }

    public SchedulePlan Plan { get; }
    public bool IsFaulted => _state == ScheduleState.Faulted;
    public ReadOnlySpan<SystemTiming> Timings
    {
        get
        {
            RequireTimingAccess();
            return _timings;
        }
    }

    public BoundSchedule EnableTiming(bool enabled = true)
    {
        RequireTimingAccess();
        _timingEnabled = enabled;
        Array.Clear(_timingAccumulators);
        PublishTimings();
        return this;
    }

    private void RequireTimingAccess()
    {
        _world.RequireIdle();
        ObjectDisposedException.ThrowIf(_state == ScheduleState.Disposed, this);
    }

    private void PublishTimings()
    {
        for (int node = 0; node < _instances.Length; node++)
        {
            var instance = _instances[node];
            ref var timing = ref _timingAccumulators[node];
            _timings[node] = new SystemTiming(instance.Key, instance.Descriptor.Name,
                timing.BodyInvocations, timing.BodyFailures, timing.SkippedByCondition, timing.BodyElapsedTicks,
                timing.ConditionEvaluations, timing.ConditionFailures, timing.ConditionElapsedTicks);
        }
    }

    public static BoundSchedule Bind(World world, params SystemDescriptor[] systems)
        => Bind(world, systems, []);

    public static BoundSchedule Bind(World world, SystemDescriptor[] systems, EdgeInput[] edges,
        string[]? instanceKeys = null, int[]? orders = null, SystemDescriptor?[]? conditions = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(systems);
        ArgumentNullException.ThrowIfNull(edges);
        world.RequireIdle();
        if (instanceKeys is not null && instanceKeys.Length != systems.Length)
            throw new ArgumentException("Instance keys must match the system count.", nameof(instanceKeys));
        if (orders is not null && orders.Length != systems.Length)
            throw new ArgumentException("Run ordinals must match the system count.", nameof(orders));
        if (conditions is not null && conditions.Length != systems.Length)
            throw new ArgumentException("Conditions must match the system count.", nameof(conditions));
        var descriptors = (SystemDescriptor[])systems.Clone();
        var conditionDescriptors = conditions is null ? new SystemDescriptor?[systems.Length] : (SystemDescriptor?[])conditions.Clone();
        var nodes = new NodeInput[descriptors.Length];
        var traits = new NodeTraits[descriptors.Length];
        for (int i = 0; i < descriptors.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(descriptors[i]);
            if (descriptors[i].IsCondition)
                throw new ArgumentException($"Pass run condition '{descriptors[i].Name}' in the conditions array.", nameof(systems));
            var access = descriptors[i].ToAccess(world);
            if (conditionDescriptors[i] is { } condition)
            {
                if (!condition.IsCondition) throw new ArgumentException("Run conditions must be declared with AsCondition().", nameof(conditions));
                var conditionAccess = condition.ToAccess(world);
                access = new SystemAccess(access.Name, access.Clauses, access.ResourcesRead, access.ResourcesWritten,
                    access.MessagesRead.Concat(conditionAccess.MessagesRead), access.MessagesWritten,
                    access.Traits | conditionAccess.Traits, conditionAccess.Clauses, conditionAccess.ResourcesRead);
            }
            nodes[i] = new NodeInput(i, instanceKeys is null ? descriptors[i].Name : instanceKeys[i], access, orders?[i] ?? i,
                hasCondition: conditionDescriptors[i] is not null);
            traits[i] = access.Traits;
        }
        var plan = SchedulePlanner.Plan(new ScheduleInput(nodes, edges));
        if (!plan.IsValid)
            throw new ArgumentException(string.Join(Environment.NewLine, plan.Diagnostics.Select(d => d.Code + ": " + d.Detail)));
        var instances = new SystemInstance[descriptors.Length];
        var conditionInstances = new SystemInstance?[descriptors.Length];
        world.ScheduleBorrows++;
        try
        {
            for (int i = 0; i < instances.Length; i++)
            {
                instances[i] = new SystemInstance(world, descriptors[i], nodes[i].InstanceKey);
                if (conditionDescriptors[i] is { } condition)
                    conditionInstances[i] = new SystemInstance(world, condition, nodes[i].InstanceKey + "/condition");
            }
            return new BoundSchedule(world, instances, conditionInstances, plan, traits);
        }
        catch
        {
            world.ScheduleBorrows--;
            throw;
        }
    }

    public void Run(CancellationToken cancellation = default)
    {
        _world.RequireIdle();
        ObjectDisposedException.ThrowIf(_state == ScheduleState.Disposed, this);
        if (_state == ScheduleState.Faulted)
            throw new InvalidOperationException("Reset the faulted schedule before running it again.");
        if (_state != ScheduleState.Idle)
            throw new InvalidOperationException("The schedule is already running.");
        _state = ScheduleState.Running;
        _world.EnterRun();
        _cancellation = cancellation;
        if (_timingEnabled) Array.Clear(_timingAccumulators);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (_checkedRemovals != _world.ResourceRemovals)
            {
                foreach (var instance in _instances) instance.ValidateResources();
                foreach (var condition in _conditions) condition?.ValidateResources();
                _checkedRemovals = _world.ResourceRemovals;
            }
            RefreshQueries();
            int flushed = 0;
            for (int i = 0; i < _steps.Length; i++)
            {
                var step = _steps[i];
                cancellation.ThrowIfCancellationRequested();
                if (_soloNodes[i] >= 0)
                    RunSolo(_soloNodes[i]);
                else if (step.Kind == StepKind.Batch)
                    RunBatch(step);
                else
                {
                    _world.FlushCommands(_producers.AsSpan(flushed, _flushEnds[i] - flushed), _world.NextTick());
                    flushed = _flushEnds[i];
                    RefreshQueries();
                }
            }
            _state = ScheduleState.Idle;
        }
        catch
        {
            _state = ScheduleState.Faulted;
            _world.DiscardCommands(_producers);
            throw;
        }
        finally
        {
            if (_timingEnabled) PublishTimings();
            _world.ExitRun();
            _cancellation = default;
        }
    }

    // A query falls behind only when the world gains an archetype, between runs or in a command flush.
    private void RefreshQueries()
    {
        int archetypes = _world.Archetypes.Count;
        if (archetypes == _matchedArchetypes) return;
        foreach (var instance in _instances) instance.Refresh();
        foreach (var condition in _conditions) condition?.Refresh();
        _matchedArchetypes = archetypes;
    }

    private void RunBatch(PlanStep step)
    {
        int workCount = 0;
        _ownerCount = 0;
        _batchFailed = 0;
        try
        {
            for (int ordinal = step.First; ordinal < step.First + step.Count; ordinal++)
            {
                int node = _batchNodes[ordinal];
                var instance = _instances[node];
                _remaining[node] = 0;
                if (_conditions[node] is { } condition && !Evaluate(node, condition))
                {
                    if (_timingEnabled) _timingAccumulators[node].SkippedByCondition = true;
                    continue;
                }
                instance.Begin();
                _begun[node] = true;
                if ((_traits[node] & (NodeTraits.OwnerThread | NodeTraits.Exclusive)) != 0)
                {
                    _ownerWork[_ownerCount++] = new WorkItem(node, 0, int.MaxValue);
                    _remaining[node] = 1;
                }
                else if (instance.Descriptor.Partitionable && _world.MaxConcurrency > 1)
                {
                    int rows = instance.Queries[0]!.TotalRows;
                    int partitions = Math.Max(1, Math.Min(rows, _world.MaxConcurrency));
                    _remaining[node] = partitions;
                    for (int partition = 0; partition < partitions; partition++)
                    {
                        int first = (int)((long)rows * partition / partitions);
                        int end = (int)((long)rows * (partition + 1) / partitions);
                        _work[workCount++] = new WorkItem(node, first, end - first);
                    }
                }
                else
                {
                    _work[workCount++] = new WorkItem(node, 0, int.MaxValue);
                    _remaining[node] = 1;
                }
            }
            // Workers help only when two items can run at once. The schedule runs every other batch on this
            // thread, where the bookkeeping of the pool would be pure cost.
            if (_world.MaxConcurrency == 1 || workCount == 0 || (workCount == 1 && _ownerCount == 0))
                RunOnOwner(workCount);
            else
                _world.Workers.Run(workCount, _execute, _ownerCount == 0 ? null : _executeOwners, _cancellation);
        }
        finally
        {
            for (int ordinal = step.First; ordinal < step.First + step.Count; ordinal++)
            {
                int node = _batchNodes[ordinal];
                if (!_begun[node]) continue;
                _instances[node].Complete(_remaining[node] == 0);
                _begun[node] = false;
            }
        }
    }

    // A batch of one system that never partitions. It takes the steps of RunBatch and RunOnOwner in their order,
    // without their work lists. Run checks for cancellation again before the step that follows.
    private void RunSolo(int node)
    {
        if (_conditions[node] is { } condition && !Evaluate(node, condition))
        {
            if (_timingEnabled) _timingAccumulators[node].SkippedByCondition = true;
            return;
        }
        var instance = _instances[node];
        instance.Begin();
        _remaining[node] = 1;
        try
        {
            // The first use of Workers starts the pool's threads, which takes long enough for a cancellation to
            // arrive. So the check comes after it.
            if (_world.MaxConcurrency > 1) _world.Workers.Park();
            _cancellation.ThrowIfCancellationRequested();
            try { Execute(new WorkItem(node, 0, int.MaxValue)); }
            catch (Exception failure)
            {
                throw new AggregateException("One or more Archevolt work items failed.", failure);
            }
        }
        finally
        {
            instance.Complete(_remaining[node] == 0);
        }
    }

    private void RunOnOwner(int workCount)
    {
        _cancellation.ThrowIfCancellationRequested();
        if (workCount == 0 && _ownerCount == 0) return;
        if (_world.MaxConcurrency > 1) _world.Workers.Park();
        try
        {
            for (int i = 0; i < _ownerCount && !_cancellation.IsCancellationRequested; i++) Execute(_ownerWork[i]);
            for (int i = 0; i < workCount && !_cancellation.IsCancellationRequested; i++) Execute(_work[i]);
        }
        catch (Exception failure)
        {
            throw new AggregateException("One or more Archevolt work items failed.", failure);
        }
        _cancellation.ThrowIfCancellationRequested();
    }

    private void Execute(int index) => Execute(_work[index]);

    private bool Evaluate(int node, SystemInstance condition)
    {
        bool success = false;
        bool timed = _timingEnabled;
        long started = timed ? Stopwatch.GetTimestamp() : 0;
        if (timed) _timingAccumulators[node].ConditionEvaluations++;
        try
        {
            condition.Body.Execute(condition.Begin());
            success = true;
            return ((ConditionBody)condition.Body).Result;
        }
        catch (Exception exception)
        {
            if (timed) _timingAccumulators[node].ConditionFailures++;
            throw new AggregateException("An Archevolt run condition failed.",
                new SystemExecutionException(condition.Key, condition.Descriptor.Name, 0, int.MaxValue, exception));
        }
        finally
        {
            if (timed) _timingAccumulators[node].ConditionElapsedTicks += Stopwatch.GetTimestamp() - started;
            condition.Complete(success);
        }
    }

    private void ExecuteOwners()
    {
        for (int i = 0; i < _ownerCount && !_cancellation.IsCancellationRequested && Volatile.Read(ref _batchFailed) == 0; i++)
            Execute(_ownerWork[i]);
    }

    private void Execute(WorkItem work)
    {
        var instance = _instances[work.Node];
        bool timed = _timingEnabled;
        long started = timed ? Stopwatch.GetTimestamp() : 0;
        if (timed) Interlocked.Increment(ref _timingAccumulators[work.Node].BodyInvocations);
        try
        {
            instance.Body.Execute(new SystemRun(instance, work.FirstRow, work.RowCount));
            // Only a partitioned system has several work items, which can finish on different threads at once.
            if (work.RowCount == int.MaxValue) _remaining[work.Node]--;
            else Interlocked.Decrement(ref _remaining[work.Node]);
        }
        catch (Exception exception)
        {
            if (timed) Interlocked.Increment(ref _timingAccumulators[work.Node].BodyFailures);
            Interlocked.Exchange(ref _batchFailed, 1);
            throw new SystemExecutionException(instance.Key, instance.Descriptor.Name, work.FirstRow, work.RowCount, exception);
        }
        finally
        {
            if (timed) Interlocked.Add(ref _timingAccumulators[work.Node].BodyElapsedTicks, Stopwatch.GetTimestamp() - started);
        }
    }

    public void Reset()
    {
        _world.RequireIdle();
        ObjectDisposedException.ThrowIf(_state == ScheduleState.Disposed, this);
        if (_state == ScheduleState.Running)
            throw new InvalidOperationException("Cannot reset a running schedule.");
        _state = ScheduleState.Idle;
    }

    public void Dispose()
    {
        _world.RequireOwner();
        if (_state == ScheduleState.Disposed) return;
        if (_state == ScheduleState.Running || _world.IsRunning)
            throw new InvalidOperationException("Cannot dispose a schedule while the world is running.");
        _world.DiscardCommands(_producers);
        _state = ScheduleState.Disposed;
        _world.ScheduleBorrows--;
    }

    private readonly record struct WorkItem(int Node, int FirstRow, int RowCount);
    private struct TimingAccumulator
    {
        internal int BodyInvocations;
        internal int BodyFailures;
        internal bool SkippedByCondition;
        internal long BodyElapsedTicks;
        internal int ConditionEvaluations;
        internal int ConditionFailures;
        internal long ConditionElapsedTicks;
    }
    private enum ScheduleState { Idle, Running, Faulted, Disposed }
}

public readonly record struct SystemTiming(string InstanceKey, string SystemName, int BodyInvocations,
    int BodyFailures, bool SkippedByCondition, long BodyElapsedTicks, int ConditionEvaluations,
    int ConditionFailures, long ConditionElapsedTicks)
{
    public TimeSpan BodyElapsed => TimeSpan.FromSeconds((double)BodyElapsedTicks / Stopwatch.Frequency);
    public TimeSpan ConditionElapsed => TimeSpan.FromSeconds((double)ConditionElapsedTicks / Stopwatch.Frequency);
}

public abstract class ConditionBody : SystemBody
{
    internal bool Result { get; private set; }
    protected abstract bool Evaluate(SystemRun run);
    protected sealed override void Run(SystemRun run) => Result = Evaluate(run);
}

public sealed class SystemExecutionException : Exception
{
    internal SystemExecutionException(string instanceKey, string systemName, int firstRow, int rowCount, Exception inner)
        : base($"System '{instanceKey}' failed.", inner)
    {
        InstanceKey = instanceKey;
        SystemName = systemName;
        FirstRow = firstRow;
        RowCount = rowCount;
    }

    public string InstanceKey { get; }
    public string SystemName { get; }
    public int FirstRow { get; }
    public int RowCount { get; }
}
