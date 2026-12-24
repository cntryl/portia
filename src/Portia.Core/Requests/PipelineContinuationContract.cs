namespace Cntryl.Portia;

static class PipelineContinuationContract
{
    // A nested dispatch can have a different result type, or bypass behaviors entirely.
    // All shapes must therefore share the same ambient invocation boundary.
    internal static readonly AsyncLocal<object?> Current = new();

    internal static void BeginDispatch()
    {
        // The async bus entry point restores the caller's execution context when it returns.
        if (Current.Value is not null)
            Current.Value = null;
    }

    internal const string SingleUseMessage =
        "A request pipeline continuation may be invoked at most once and only during its behavior invocation.";
}
