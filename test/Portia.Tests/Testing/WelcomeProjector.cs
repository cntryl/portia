namespace Cntryl.Portia;

sealed class WelcomeProjector(List<Uuid> users) : IProjectorHandler<UserCreated>
{
    public const string Name = "welcome-projector";

    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "users");

    public static EventStreamPattern TenantSource { get; } = EventStreamPattern.ForTenant("users");

    public List<string> StreamResources { get; } = [];

    public ValueTask<Result> HandleAsync(IProjectorContext<UserCreated> context, CancellationToken ct)
    {
        StreamResources.Add(context.Source.Stream.Resource);
        users.Add(context.Trigger.UserId);
        return ValueTask.FromResult(Result.Success);
    }
}
