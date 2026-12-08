namespace Cntryl.Portia;

[Discriminator("test.value.changed")]
public sealed record ValueChanged(int Value) : DomainEvent;
