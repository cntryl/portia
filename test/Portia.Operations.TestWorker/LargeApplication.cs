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
