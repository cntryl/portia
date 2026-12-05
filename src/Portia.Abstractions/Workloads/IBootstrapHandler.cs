namespace Cntryl.Portia;

/// <summary>Runs application startup work on the assigned worker.</summary>
public interface IBootstrapHandler
{
    /// <summary>Runs the startup operation in the worker's bootstrap scope.</summary>
    /// <param name="ct">Cancels the startup attempt.</param>
    /// <returns>The application outcome. The worker retries eligible transient failures up to three total attempts.</returns>
    /// <remarks>
    ///     Each attempt runs in a fresh scope. A terminal failure is logged and leaves the assignment idle until
    ///     a new assignment begins. Reuse stable business identities and reconcile uncertain commits before replay.
    /// </remarks>
    ValueTask<Result> HandleAsync(CancellationToken ct);
}
