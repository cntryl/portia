namespace Cntryl.Portia;

[Discriminator("WidgetNamed", 2)]
public sealed record WidgetRenamed(string DisplayName) : DomainEvent;
