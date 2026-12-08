using System.Runtime.CompilerServices;
using Cntryl.Portia;
using Cntryl.Portia.Testing;
using Microsoft.Extensions.DependencyInjection;

static class ApplicationDispatchQualification
{
    public static async Task RunAsync()
    {
        await using var app = new ApplicationFixture(builder =>
        {
            builder.Services.AddScoped<Handler>();
            builder.Services.AddSingleton<RequestHandlerRegistration>(new RequestRegistration<Command, Handler>());
            builder.Services.AddSingleton<RequestHandlerRegistration>(new RequestRegistration<Query, Handler, int>());
            builder.Services.AddSingleton<RequestHandlerRegistration>(new StreamRequestRegistration<Stream, Handler, int>());
        });
        var actor = RequestActor.System;
        var command = await app.SendAsync(new Command(), actor);
        var query = await app.SendAsync(new Query(), actor);

        if (!command.IsSuccess || query.Value != 1)
            throw new InvalidOperationException("Application command or query dispatch returned the wrong result.");

        var first = await CollectAsync(app.StreamAsync(new Stream(), actor), limit: 1);
        var all = await CollectAsync(app.StreamAsync(new Stream(), actor));

        if (!first.SequenceEqual([1]) || !all.SequenceEqual([1, 2]))
            throw new InvalidOperationException("Application stream dispatch returned the wrong items.");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await ExpectCanceledAsync(() => app.SendAsync(new Command(), actor, cancellation.Token).AsTask());
        await ExpectCanceledAsync(() => app.SendAsync(new Query(), actor, cancellation.Token).AsTask());
        await ExpectCanceledAsync(() => CollectAsync(app.StreamAsync(new Stream(), actor, cancellation.Token)));
    }

    static async Task<List<int>> CollectAsync(IAsyncEnumerable<int> source, int limit = int.MaxValue)
    {
        var items = new List<int>();

        await foreach (var item in source)
        {
            items.Add(item);

            if (items.Count == limit)
                break;
        }

        return items;
    }

    static async Task ExpectCanceledAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        throw new InvalidOperationException("Application dispatch swallowed caller cancellation.");
    }

    internal sealed record Command : IRequest;
    internal sealed record Query : IRequest<int>;
    internal sealed record Stream : IStreamRequest<int>;
    internal sealed class Handler : IRequestHandler<Command>, IRequestHandler<Query, int>, IStreamRequestHandler<Stream, int>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<Command> context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Result.Success);
        }
        public ValueTask<Result<int>> HandleAsync(IRequestContext<Query> context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Result<int>.Success(1));
        }
        public async IAsyncEnumerable<int> HandleAsync(IRequestContext<Stream> context, [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            yield return 1;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return 2;
        }
    }
}
