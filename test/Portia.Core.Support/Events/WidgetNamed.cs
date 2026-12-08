namespace Cntryl.Portia;

[Discriminator("WidgetNamed")]
public sealed record WidgetNamed(string Name) : DomainEvent;
