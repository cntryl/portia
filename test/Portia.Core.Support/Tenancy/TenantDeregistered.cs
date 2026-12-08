namespace Cntryl.Portia;

[Discriminator("test.tenant.deregistered")]
public sealed record TenantDeregistered(string TenantId) : DomainEvent;
