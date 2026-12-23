// The test project links this file and has global usings the worker lacks.
#pragma warning disable IDE0005
using System;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Cntryl.Portia;

// Registers as many real components as a large application, from closed generic types.
static class LargeApplication
{
    internal const int RequestCount = 2197;
    internal const int ProjectionCount = 280;
    internal const int ReactorCount = 490;
    internal const int AreaCount = 10;
    internal const string Realm = "large";

    static readonly Type[] Parts =
    [
        typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
        typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal), typeof(char)
    ];

    internal static PortiaBuilder AddLargeRequestCatalog(this PortiaBuilder application)
    {
        var add = typeof(LargeApplication).GetMethod(nameof(AddRequest), BindingFlags.Static | BindingFlags.NonPublic)!;

        foreach (var first in Parts)
        {
            foreach (var second in Parts)
            {
                foreach (var third in Parts)
                    _ = add.MakeGenericMethod(first, second, third).Invoke(null, [application]);
            }
        }

        return application;
    }

    // Idle reactors on a source nothing writes to: they add to the topology without adding attempts.
    internal static PortiaBuilder AddIdleReactors(this PortiaBuilder application, EventStreamPattern source, int count)
    {
        var add = typeof(LargeApplication).GetMethod(nameof(AddReactor), BindingFlags.Static | BindingFlags.NonPublic)!;

        for (var index = 0; index < count; index++)
        {
            _ = add.MakeGenericMethod(Parts[index / Parts.Length], Parts[index % Parts.Length])
                .Invoke(null, [application, source, "idle" + index.ToString(CultureInfo.InvariantCulture)]);
        }

        return application;
    }

    // Every processor follows one area of the shared history, as a feature follows its own aggregates.
    internal static PortiaBuilder AddLargeProcessors(
        this PortiaBuilder application,
        Type source,
        int projections,
        int reactors
    )
    {
        var projector = typeof(LargeApplication).GetMethod(nameof(AddProjector), BindingFlags.Static | BindingFlags.NonPublic)!;
        var reactor = typeof(LargeApplication).GetMethod(nameof(AddObserver), BindingFlags.Static | BindingFlags.NonPublic)!;

        for (var index = 0; index < reactors; index++)
        {
            var types = new[]
            {
                Parts[index / (Parts.Length * Parts.Length)], Parts[index / Parts.Length % Parts.Length],
                Parts[index % Parts.Length]
            };
            _ = reactor.MakeGenericMethod(types).Invoke(null, [application, index, source]);

            if (index < projections)
                _ = projector.MakeGenericMethod(types).Invoke(null, [application, index]);
        }

        return application;
    }

    internal static EventStreamPattern Area(int index) => EventStreamPattern.ForPattern(Realm,
        "area" + (index % AreaCount).ToString(CultureInfo.InvariantCulture));

    internal static CheckpointIdentity Projection(string model) =>
        CheckpointIdentity.ForVersion(model, Area(int.Parse(model.AsSpan(5), CultureInfo.InvariantCulture)), 1);

    internal static string ModelName(int index) => "model" + index.ToString(CultureInfo.InvariantCulture);

    internal static string ReactorName(int index) => "observer" + index.ToString(CultureInfo.InvariantCulture);

    static void AddProjector<TFirst, TSecond, TThird>(PortiaBuilder application, int index)
    {
        ProjectorDispatch<LargeProjector<TFirst, TSecond, TThird>>.Register(static async (handler, batch, _, ct) =>
        {
            foreach (var item in batch)
                await handler.ApplyAsync(item, ct);

            return Result.Success;
        }, "portia.durability.changed");
        _ = application.AddProjector<LargeProjector<TFirst, TSecond, TThird>, ILargeProjection>(Projection(ModelName(index)));
    }

    static void AddObserver<TFirst, TSecond, TThird>(PortiaBuilder application, int index, Type source)
    {
        // The generator's registration, which batches single-event reactors, cannot see closed generic types.
        ReactorDispatch<LargeReactor<TFirst, TSecond, TThird>>.RegisterGenerated(
            static (_, _, _) => ValueTask.FromResult(Result.Success), false, (source, "portia.durability.changed"));
        _ = application.AddReactor<LargeReactor<TFirst, TSecond, TThird>>(ReactorName(index), Area(index));
    }

    static void AddRequest<TFirst, TSecond, TThird>(PortiaBuilder application) => application.AddGeneratedHandler(
        new RequestRegistration<LargeRequest<TFirst, TSecond, TThird>, LargeRequestHandler<TFirst, TSecond, TThird>>());

    static void AddReactor<TFirst, TSecond>(PortiaBuilder application, EventStreamPattern source, string name)
    {
        ReactorDispatch<IdleReactor<TFirst, TSecond>>.Register(
            static (_, _, _) => ValueTask.FromResult(Result.Success), false, "portia.large.idle");
        _ = application.AddReactor<IdleReactor<TFirst, TSecond>>(name, source);
    }
}

sealed record LargeRequest<TFirst, TSecond, TThird> : IRequest;

// A record, because the generator rejects generic handler classes and these are registered by closed type.
sealed record LargeRequestHandler<TFirst, TSecond, TThird> : IRequestHandler<LargeRequest<TFirst, TSecond, TThird>>
{
    public ValueTask<Result> HandleAsync(
        IRequestContext<LargeRequest<TFirst, TSecond, TThird>> context,
        CancellationToken ct
    ) => ValueTask.FromResult(Result.Success);
}

sealed class IdleReactor<TFirst, TSecond> : IReactor;

interface ILargeProjection
{
    ValueTask AddAsync(int value, CancellationToken ct);
}

sealed class LargeProjector<TFirst, TSecond, TThird>(ILargeProjection projection) : IProjector
{
    internal ValueTask ApplyAsync(DomainEventRecord record, CancellationToken ct) => projection.AddAsync(1, ct);
}

sealed class LargeReactor<TFirst, TSecond, TThird> : IReactor;
