namespace Cntryl.Portia;

/// <summary>Wraps enumeration of a matching streaming request handler.</summary>
/// <typeparam name="TRequest">The concrete request or request-family interface this behavior wraps.</typeparam>
/// <typeparam name="TOut">The type of the values produced.</typeparam>
public interface IStreamRequestPipelineBehavior<in TRequest, TOut> where TRequest : IStreamRequest<TOut>
{
    /// <summary>Returns a stream that wraps the remainder of the pipeline.</summary>
    /// <param name="context">The request context for this enumeration.</param>
    /// <param name="continuation">
    ///     The rest of the pipeline; invoke it at most once during this enumeration, or skip it to
    ///     short-circuit. Enumerate the returned sequence at most once within this behavior.
    /// </param>
    /// <param name="ct">A token that can cancel enumeration.</param>
    /// <returns>The values yielded to the caller, whether produced here or by the continuation.</returns>
    IAsyncEnumerable<TOut> HandleAsync(
        IRequestContext<TRequest> context,
        StreamRequestPipelineNext<TOut> continuation,
        CancellationToken ct
    );
}
