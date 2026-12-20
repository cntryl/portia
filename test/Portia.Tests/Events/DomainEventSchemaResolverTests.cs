using System.Text.Json.Nodes;

namespace Cntryl.Portia;

/// <summary>
///     Verifies <see cref="DomainEventSchemaResolver" /> — the upcast-until-resolvable walk extracted
///     out of <see cref="JsonDomainEventSerializer" /> so that class only handles JSON envelope
///     (de)serialization, not schema-evolution policy.
/// </summary>
public sealed class DomainEventSchemaResolverTests
{
    /// <summary>
    ///     Verifies a name/version already registered in the catalog resolves directly, with the
    ///     payload unchanged.
    /// </summary>
    [Fact]
    public void ShouldResolveDirectlyGivenExactVersionRegistered()
    {
        // Arrange
        var resolver = new DomainEventSchemaResolver(
            new DomainEventTypeCatalog().Register<WidgetNamed>(1, "WidgetNamed"),
            new Dictionary<(string, int), IJsonDomainEventUpcaster>());
        var payload = new JsonObject { ["name"] = "Sprocket" };

        // Act
        var (type, resolvedPayload) = resolver.Resolve("WidgetNamed", 1, payload);

        // Assert
        Assert.Equal(typeof(WidgetNamed), type);
        Assert.Same(payload, resolvedPayload);
    }

    /// <summary>
    ///     Verifies an unregistered version is walked forward through a registered upcaster until it
    ///     reaches a version the catalog has.
    /// </summary>
    [Fact]
    public void ShouldWalkForwardThroughUpcasterGivenVersionUnresolvedByCatalog()
    {
        // Arrange
        var upcaster = new WidgetNamedToRenamedUpcaster();
        var resolver = new DomainEventSchemaResolver(
            new DomainEventTypeCatalog().Register<WidgetRenamed>(2, "WidgetNamed"),
            new Dictionary<(string, int), IJsonDomainEventUpcaster>
            { [(upcaster.EventName, upcaster.FromVersion)] = upcaster });
        var payload = new JsonObject { ["name"] = "Sprocket" };

        // Act
        var (type, resolvedPayload) = resolver.Resolve("WidgetNamed", 1, payload);

        // Assert
        Assert.Equal(typeof(WidgetRenamed), type);
        var displayName = Assert.IsType<JsonValue>(resolvedPayload["display_name"], false);
        Assert.Equal("Sprocket", displayName.GetValue<string>());
    }

    /// <summary>
    ///     Verifies a version with neither a catalog registration nor an upcaster fails loudly.
    /// </summary>
    [Theory]
    [InlineData("WidgetNamed", 1)]
    [InlineData("UnknownEvent", 3)]
    public void ShouldThrowGivenNoRegistrationOrUpcasterForVersion(string name, int version)
    {
        // Arrange
        var resolver = new DomainEventSchemaResolver(
            new DomainEventTypeCatalog().Register<WidgetRenamed>(2, "WidgetNamed"),
            new Dictionary<(string, int), IJsonDomainEventUpcaster>());

        // Act
        var exception = Record.Exception(() => resolver.Resolve(name, version, []));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(exception);
    }
}
