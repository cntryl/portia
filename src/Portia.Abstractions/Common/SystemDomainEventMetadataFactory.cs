namespace Cntryl.Portia;

static class SystemDomainEventMetadataFactory
{
    public static DomainEventMetadata Create(Uuid aggregateId, ulong aggregateVersion, TimeProvider clock) =>
        new(Uuid.CreateVersion4(), aggregateId, aggregateVersion, clock.GetUtcNow().ToUniversalTime());
}
