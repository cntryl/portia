namespace Cntryl.Portia;

[Discriminator("test.tenant.registered")]
public sealed record TenantRegistered(string TenantId) : DomainEvent;
