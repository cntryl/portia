// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

using System.Text.Json.Serialization;

namespace Cntryl.Portia;

static partial class ProcessorOutcomeFixture
{
    [Discriminator("processor-outcome.changed")]
    public sealed record Changed(int Value) : DomainEvent;

    public sealed class State : IProjectionStore, IProjectionCheckpointStore,
        IConditionalProjectionCheckpointStore
    {
        int _pending;
        readonly object _checkpointGate = new();
        public bool Projection { get; set; } = true;
        public RequestError? Error { get; set; }
        public Exception? Exception { get; set; }
        public Exception? DisposeException { get; set; }
        public bool ReturnDefault { get; set; }
        public ProjectionCheckpoint Checkpoint { get; set; }
        public int Value { get; private set; }
        public int Loads { get; private set; }
        public int Disposals { get; private set; }
        public List<int> Seen { get; } = [];
        public List<Uuid> EffectIds { get; } = [];
        public List<IProjectorContext<Changed>> Contexts { get; } = [];

        public Result Apply(IProjectorContext<Changed> context)
        {
            Contexts.Add(context);
            return Apply(context.Trigger.Value);
        }

        public Result Apply(int value)
        {
            Seen.Add(value);

            if (Projection)
                _pending += value;
            else
                Value += value;

            if (value != 2)
                return Result.Success;

            if (Exception is not null)
                throw Exception;


            if (ReturnDefault)
                return default;

            return Error is null ? Result.Success : Result.Failure(Error);
        }

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        )
        {
            Loads++;
            return ValueTask.FromResult(Checkpoint);
        }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            LoadCheckpointAsync(identity, ct);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
        {
            _pending = 0;
            return ValueTask.FromResult<IProjectionBatch>(new Batch(this));
        }

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            if (Projection)
                Value += _pending;

            _pending = 0;
            Checkpoint = checkpoint;
            return ValueTask.CompletedTask;
        }

        ValueTask IConditionalProjectionCheckpointStore.SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            lock (_checkpointGate)
            {
                if (Checkpoint != expected)
                {
                    throw new ProjectionConcurrencyException(
                        $"Checkpoint for '{identity.ComponentName}' changed from the expected value before save.");
                }

                Checkpoint = checkpoint;
            }

            return ValueTask.CompletedTask;
        }

        sealed class Batch(State state) : IProjectionBatch
        {
            public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default) =>
                state.SaveAsync(null!, checkpoint, ct);

            public ValueTask DisposeAsync()
            {
                state.Disposals++;
                state._pending = 0;

                if (state.DisposeException is not null)
                    throw state.DisposeException;

                return ValueTask.CompletedTask;
            }
        }
    }

    public sealed class GroupedProjection(State state) : IProjectorHandler<Changed>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("outcome-source");

        public ValueTask<Result> HandleAsync(IProjectorContext<Changed> context, CancellationToken ct) =>
            ValueTask.FromResult(state.Apply(context));
    }

    public sealed class BulkProjection(State state) : IBatchProjectorHandler<Changed>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("outcome-source");

        public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<Changed>> contexts, CancellationToken ct)
        {
            foreach (var context in contexts)
            {
                var result = state.Apply(context);

                if (!result.IsSuccess)
                    return ValueTask.FromResult(result);
            }

            return ValueTask.FromResult(Result.Success);
        }
    }

    public sealed class SingleReaction(State state) : IReactorHandler<Changed>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("outcome-source");

        public ValueTask<Result> HandleAsync(IReactorContext<Changed> context, CancellationToken ct) =>
            ValueTask.FromResult(state.Apply(context.Trigger.Value));
    }

    public sealed class GroupedReaction(State state) : IBatchReactorHandler<Changed>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("outcome-source");

        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Changed>> contexts, CancellationToken ct)
        {
            foreach (var context in contexts)
            {
                var result = state.Apply(context.Trigger.Value);

                if (!result.IsSuccess)
                    return ValueTask.FromResult(result);
            }

            return ValueTask.FromResult(Result.Success);
        }
    }

    public sealed class BulkReaction(State state) : IBatchReactorHandler<Changed>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("outcome-source");

        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Changed>> contexts, CancellationToken ct)
        {
            foreach (var context in contexts)
            {
                state.EffectIds.Add(context.CreateEffectId("apply"));
                var result = state.Apply(context.Trigger.Value);

                if (!result.IsSuccess)
                    return ValueTask.FromResult(result);
            }

            return ValueTask.FromResult(Result.Success);
        }
    }
}

[JsonSerializable(typeof(ProcessorOutcomeFixture.Changed))]
sealed partial class ProcessorOutcomeJson : JsonSerializerContext;
