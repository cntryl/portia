namespace Cntryl.Portia;

[Discriminator("Gadget", 2)]
public sealed record GadgetRenamed(string DisplayName) : DomainEvent;
