using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cntryl.Portia;

static class SmokeServerSentEvents
{
    internal static async Task VerifyDisconnectAsync(HttpClient client, SmokeSseProbe probe)
    {
        // Arrange
        using var streamingClient = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 })
        {
            BaseAddress = client.BaseAddress
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/smoke-events")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.Accept.ParseAdd("text/event-stream");
        var timeout = TimeSpan.FromSeconds(10);
        using var openDeadline = new CancellationTokenSource(timeout);
        using var response = await streamingClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, openDeadline.Token);
        _ = response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new InvalidOperationException("The generated NativeAOT route did not return an SSE stream.");

        using (var reader = new StreamReader(await response.Content.ReadAsStreamAsync(openDeadline.Token), leaveOpen: true))
        {
            if (await reader.ReadLineAsync(openDeadline.Token) != "data: first" ||
                await reader.ReadLineAsync(openDeadline.Token) != "")
            {
                throw new InvalidOperationException("The NativeAOT SSE stream did not send its first complete event.");
            }

            if (await reader.ReadLineAsync(openDeadline.Token) != ":" ||
                await reader.ReadLineAsync(openDeadline.Token) != "")
            {
                throw new InvalidOperationException("The idle NativeAOT SSE stream did not send a complete keepalive.");
            }

            await probe.Waiting.Task.WaitAsync(openDeadline.Token);
        }

        openDeadline.CancelAfter(Timeout.InfiniteTimeSpan);

        if (probe.Canceled.Task.IsCompleted || probe.Disposed.Task.IsCompleted)
            throw new InvalidOperationException("The SSE handler stopped before the client disconnected.");

        // Act
        response.Dispose();

        // Assert
        try
        {
            await Task.WhenAll(probe.Canceled.Task, probe.Disposed.Task).WaitAsync(timeout);
        }
        catch (TimeoutException failure)
        {
            throw new InvalidOperationException(
                $"NativeAOT SSE disconnect cleanup timed out. Canceled: {probe.Canceled.Task.IsCompleted}, scope disposed: {probe.Disposed.Task.IsCompleted}.",
                failure);
        }

        using var unaryDeadline = new CancellationTokenSource(timeout);
        var body = await client.GetStringAsync("/smoke?name=after-sse", unaryDeadline.Token);
        using var payload = JsonDocument.Parse(body);

        if (payload.RootElement.GetProperty("display_name").GetString() != "after-sse")
            throw new InvalidOperationException("The generated unary route did not return its expected payload after SSE disconnect.");
    }
}

sealed class SmokeSseProbe
{
    internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[Discriminator("portia.smoke.native-aot.events")]
[RequestRoute("portia-smoke", "requests", "native-aot", "events")]
sealed record SmokeSseRequest : IStreamRequest<string>, ICallable, IReadOnlyRequest;

sealed class SmokeSseHandler(SmokeSseProbe probe) : IStreamRequestHandler<SmokeSseRequest, string>, IDisposable
{
    public async IAsyncEnumerable<string> HandleAsync(
        IRequestContext<SmokeSseRequest> context,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        yield return "first";
        probe.Waiting.SetResult();

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            probe.Canceled.SetResult();
            throw;
        }
    }

    public void Dispose() => probe.Disposed.SetResult();
}
