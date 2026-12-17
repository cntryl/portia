namespace Cntryl.Portia;

/// <summary>Runs application startup work on the assigned worker.</summary>
public interface IBootstrapHandler
{
    /// <summary>Runs the startup operation in the worker's bootstrap scope.</summary>
    /// <param name="ct">Cancels the startup attempt.</param>
    /// <returns>The application outcome. The worker retries eligible transient failures while this assignment remains owned.</returns>
    /// <remarks>
    ///     Each attempt runs in a fresh scope. A terminal failure is logged and leaves the assignment idle until
    ///     a new assignment begins. Reuse stable business identities and reconcile uncertain commits before replay.
    /// </remarks>
    ValueTask<Result> HandleAsync(CancellationToken ct);
}

/// <summary>A scoped prerequisite checked before an assigned bootstrap handler runs.</summary>
public interface IBootstrapPrerequisite
{
    /// <summary>Checks whether this bootstrap's declared prerequisite is ready.</summary>
    ValueTask<BootstrapPrerequisiteResult> CheckAsync(CancellationToken ct);
}

/// <summary>The result of checking an assigned bootstrap prerequisite.</summary>
public enum BootstrapPrerequisiteState
{
    /// <summary>The worker waits and checks again. This is the default until readiness is explicit.</summary>
    Pending,

    /// <summary>The prerequisite is ready and the handler may run.</summary>
    Ready,

    /// <summary>The prerequisite failed permanently and requires intervention.</summary>
    Failed
}

/// <summary>A prerequisite readiness decision and its safe operator-facing reason.</summary>
public readonly struct BootstrapPrerequisiteResult
{
    /// <summary>Creates a prerequisite result.</summary>
    /// <param name="state">The readiness state.</param>
    /// <param name="reason">An optional safe reason for pending or failed states.</param>
    public BootstrapPrerequisiteResult(BootstrapPrerequisiteState state, string? reason = null)
    {
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state), state, "Choose a defined prerequisite state.");

        State = state;
        Reason = reason;
    }

    /// <summary>Gets the readiness state.</summary>
    public BootstrapPrerequisiteState State { get; }

    /// <summary>Gets an optional safe reason for pending or failed states.</summary>
    public string? Reason { get; }

    /// <summary>Gets a ready prerequisite result.</summary>
    public static BootstrapPrerequisiteResult Ready { get; } = new(BootstrapPrerequisiteState.Ready);

    /// <summary>Creates a pending prerequisite result.</summary>
    public static BootstrapPrerequisiteResult Pending(string? reason = null) =>
        new(BootstrapPrerequisiteState.Pending, reason);

    /// <summary>Creates a failed prerequisite result.</summary>
    public static BootstrapPrerequisiteResult Failed(string? reason = null) =>
        new(BootstrapPrerequisiteState.Failed, reason);
}
