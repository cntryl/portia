namespace Cntryl.Portia;

[Discriminator("test.value.incremented")]
public sealed record ValueIncremented(int Amount) : DomainEvent;
