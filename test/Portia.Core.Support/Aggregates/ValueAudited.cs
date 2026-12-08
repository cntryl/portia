namespace Cntryl.Portia;

[Discriminator("test.value.audited")]
public sealed record ValueAudited(string Reason) : DomainEvent;
