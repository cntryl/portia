namespace Cntryl.Portia;

[Discriminator("test.scenario.user-created")]
public sealed record UserCreated(Uuid UserId) : DomainEvent;
