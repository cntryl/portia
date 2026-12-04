namespace Cntryl.Portia.Testing;

/// <summary>A reactor scenario's recorded dispatch to its scripted request bus.</summary>
public sealed class ReactorScenarioDispatch
{
    internal ReactorScenarioDispatch(IRequestBase request, RequestDispatchContext context)
    {
        Request = request;
        Context = context;
    }

    /// <summary>Gets the outgoing request.</summary>
    public IRequestBase Request { get; }

    /// <summary>Gets the dispatch actor, logical metadata, and execution attempt.</summary>
    public RequestDispatchContext Context { get; }
}
