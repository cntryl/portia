using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cntryl.Portia;

/// <summary>
///     Verifies <see cref="JsonDomainEventSerializer" />'s two evolution paths: an upcaster chain
///     bridging a stored schema version forward to whatever the catalog currently has registered,
///     and an old CLR type staying directly registered (and so directly readable, no upcasting at
///     all) alongside its replacement.
/// </summary>
public sealed class EventSchemaEvolutionTests
{
    /// <summary>
    ///     Verifies a plain round trip using an explicit <see cref="DiscriminatorAttribute" />
    ///     to its CLR type name and schema version 1, and serializes/deserializes with no upcasting.
    /// </summary>
    [Fact]
    public void ShouldRoundTripEventGivenDefaultSchemaIdentity()
    {
        // Arrange
        var serializer =
            TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<WidgetNamed>(1, "WidgetNamed"));
        var original = Committed(new WidgetNamed("Sprocket"));

        // Act
        var deserialized = serializer.Deserialize(serializer.Serialize(original));

        // Assert
        var widget = Assert.IsType<WidgetNamed>(deserialized);
        Assert.Equal("Sprocket", widget.Name);
        Assert.Equal(original.Metadata.EventId, widget.Metadata.EventId);
    }

    /// <summary>
    ///     Verifies that an event stored at schema version 1, with only the version-2 replacement
    ///     type registered in the catalog, is upcast forward through a registered
    ///     <see cref="IJsonDomainEventUpcaster" /> before being deserialized into the current type.
    /// </summary>
    [Fact]
    public void ShouldUpcastEventGivenOnlyLaterSchemaVersionRegistered()
    {
        // Arrange
        var writer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<WidgetNamed>(1, "WidgetNamed"));
        var stored = writer.Serialize(Committed(new WidgetNamed("Sprocket")));

        var reader = TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<WidgetRenamed>(2, "WidgetNamed"),
            [new WidgetNamedToRenamedUpcaster()]);

        // Act
        var deserialized = reader.Deserialize(stored);

        // Assert
        var widget = Assert.IsType<WidgetRenamed>(deserialized);
        Assert.Equal("Sprocket", widget.DisplayName);
    }

    /// <summary>
    ///     Verifies that an event whose exact stored schema version is still registered in the
    ///     catalog deserializes directly into its own (superseded) CLR type — no upcasting runs, so
    ///     old and new versions can simply coexist forever with no upcaster written at all.
    /// </summary>
    [Fact]
    public void ShouldResolveDirectlyGivenExactSchemaVersionStillRegistered()
    {
        // Arrange
        var v1Writer =
            TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV1>(1, "OrderPlaced"));
        var v2Writer =
            TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV2>(2, "OrderPlaced"));
        var storedV1 = v1Writer.Serialize(Committed(new OrderPlacedV1(100)));
        var storedV2 = v2Writer.Serialize(Committed(new OrderPlacedV2(100, "USD")));

        // Act
        var reader = TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<OrderPlacedV1>(1, "OrderPlaced")
                .Register<OrderPlacedV2>(2, "OrderPlaced"));

        // Assert
        var deserializedV1 = Assert.IsType<OrderPlacedV1>(reader.Deserialize(storedV1));
        var deserializedV2 = Assert.IsType<OrderPlacedV2>(reader.Deserialize(storedV2));
        Assert.Equal(100, deserializedV1.AmountCents);
        Assert.Equal(100, deserializedV2.AmountCents);
        Assert.Equal("USD", deserializedV2.Currency);
    }

    /// <summary>
    ///     Verifies that a stored schema version with neither a catalog registration nor an upcaster
    ///     to bridge it forward fails loudly rather than silently dropping data.
    /// </summary>
    [Fact]
    public void ShouldThrowGivenNoRegistrationOrUpcasterForStoredVersion()
    {
        // Arrange
        var writer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<WidgetNamed>(1, "WidgetNamed"));
        var stored = writer.Serialize(Committed(new WidgetNamed("Sprocket")));

        // Act
        var reader = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<WidgetRenamed>(2, "WidgetNamed"));

        // Assert
        var exception = Assert.Throws<InvalidOperationException>(() => reader.Deserialize(stored));
        Assert.Contains("WidgetNamed", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>A reader distinguishes a newer version of a known event from an unrecognized event name.</summary>
    [Fact]
    public void ShouldIdentifyNewerSchemaGivenKnownEventName()
    {
        // Arrange
        var writer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV2>(2, "OrderPlaced"));
        var stored = writer.Serialize(Committed(new OrderPlacedV2(100, "USD")));
        var reader = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV1>(1, "OrderPlaced"));

        // Act
        var exception = Record.Exception(() => reader.Deserialize(stored));

        // Assert
        var failure = Assert.IsType<NewerEventSchemaVersionException>(exception);
        Assert.Equal("OrderPlaced", failure.EventName);
        Assert.Equal(2, failure.Version);
        Assert.Equal(1, failure.LatestReadableVersion);
    }

    /// <summary>A newer version does not hide metadata corruption shared by every schema.</summary>
    [Fact]
    public void ShouldRejectInvalidMetadataGivenNewerSchema()
    {
        // Arrange
        var writer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV2>(2, "OrderPlaced"));
        var stored = writer.Serialize(DomainEventSeed.Attach(new OrderPlacedV2(100, "USD"), Uuid.CreateVersion4(), 0));
        var reader = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV1>(1, "OrderPlaced"));

        // Act
        var failure = Record.Exception(() => reader.Deserialize(stored));

        // Assert
        Assert.Contains("advance the aggregate version", Assert.IsType<InvalidOperationException>(failure).Message,
            StringComparison.Ordinal);
    }

    /// <summary>A newer version still requires an event metadata envelope.</summary>
    [Fact]
    public void ShouldRejectMissingMetadataGivenNewerSchema()
    {
        // Arrange
        var writer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV2>(2, "OrderPlaced"));
        var complete = writer.Serialize(Committed(new OrderPlacedV2(100, "USD")));
        var envelope = JsonNode.Parse(complete.Span)!.AsObject();
        _ = envelope.Remove("metadata");
        var stored = Encoding.UTF8.GetBytes(envelope.ToJsonString());
        var reader = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV1>(1, "OrderPlaced"));

        // Act
        var failure = Record.Exception(() => reader.Deserialize(stored));

        // Assert
        _ = Assert.IsType<KeyNotFoundException>(failure);
    }

    /// <summary>The envelope requires an object payload even when the reader lacks the payload contract.</summary>
    [Fact]
    public void ShouldRejectNonObjectPayloadGivenNewerSchema()
    {
        // Arrange
        var writer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV2>(2, "OrderPlaced"));
        var complete = writer.Serialize(Committed(new OrderPlacedV2(100, "USD")));
        var envelope = JsonNode.Parse(complete.Span)!.AsObject();
        envelope["payload"] = new JsonArray();
        var stored = Encoding.UTF8.GetBytes(envelope.ToJsonString());
        var reader = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV1>(1, "OrderPlaced"));

        // Act
        var failure = Record.Exception(() => reader.Deserialize(stored));

        // Assert
        _ = Assert.IsType<JsonException>(failure);
    }

    /// <summary>A gap below the known maximum cannot be repaired by deploying the reader that already knows a later schema.</summary>
    [Fact]
    public void ShouldIdentifyHistoricalGapGivenKnownLaterVersion()
    {
        // Arrange
        var writer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<OrderPlacedV2>(2, "OrderPlaced"));
        var stored = writer.Serialize(Committed(new OrderPlacedV2(100, "USD")));
        var reader = TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<OrderPlacedV1>(1, "OrderPlaced").Register<OrderPlacedV2>(3, "OrderPlaced"));

        // Act
        var failure = Record.Exception(() => reader.Deserialize(stored));

        // Assert
        Assert.Contains("schema version 2 forward", Assert.IsType<InvalidOperationException>(failure).Message,
            StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that registering two upcasters for the same event name and source version fails
    ///     fast at construction.
    /// </summary>
    [Fact]
    public void ShouldThrowGivenDuplicateUpcasterForSameNameAndVersion() =>
        Assert.Throws<InvalidOperationException>(() => TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<WidgetRenamed>(2, "WidgetNamed"),
            [new WidgetNamedToRenamedUpcaster(), new WidgetNamedToRenamedUpcaster()]));

    /// <summary>Validates every declared chain without invoking application transformations.</summary>
    [Fact]
    public void ShouldValidateChainWithoutExecutingUpcastersGivenCompleteMultiHopChain()
    {
        // Arrange
        var first = new RecordingUpcaster("WidgetNamed", 1);
        var second = new RecordingUpcaster("WidgetNamed", 2);

        // Act
        _ = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<WidgetRenamed>(3, "WidgetNamed"),
            [first, second]);

        // Assert
        Assert.False(first.Executed);
        Assert.False(second.Executed);
    }

    /// <summary>Reports every missing prospective transition in deterministic order.</summary>
    [Fact]
    public void ShouldReportAllMissingTransitionsGivenGapsInUpcasterChains()
    {
        // Arrange
        // Act
        var thrown = Record.Exception(() => TestJson.DomainSerializer(
            new DomainEventTypeCatalog(), [new RecordingUpcaster("Zulu", 3), new RecordingUpcaster("Alpha", 1)]));

        // Assert
        var exception = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("Alpha' is missing an upcaster from schema version 2", exception.Message,
            StringComparison.Ordinal);
        Assert.Contains("Zulu' is missing an upcaster from schema version 4", exception.Message,
            StringComparison.Ordinal);
        Assert.True(exception.Message.IndexOf("Alpha", StringComparison.Ordinal) <
                    exception.Message.IndexOf("Zulu", StringComparison.Ordinal));
    }

    /// <summary>A staged chain is validated even while its source CLR version remains readable.</summary>
    [Fact]
    public void ShouldValidateStagedUpcasterGivenSourceTypeStillRegistered() =>
        _ = TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<OrderPlacedV1>(1, "OrderPlaced")
                .Register<OrderPlacedV2>(2, "OrderPlaced"),
            [new RecordingUpcaster("OrderPlaced", 1)]);

    /// <summary>Rejects identities that cannot represent a valid next transition.</summary>
    [Theory]
    [InlineData("", 1)]
    [InlineData("WidgetNamed", 0)]
    [InlineData("WidgetNamed", -1)]
    [InlineData("WidgetNamed", int.MaxValue)]
    public void ShouldRejectUpcasterGivenInvalidIdentity(string name, int version)
    {
        // Arrange
        // Act
        var thrown = Record.Exception(() => TestJson.DomainSerializer(
            new DomainEventTypeCatalog(), [new RecordingUpcaster(name, version)]));

        // Assert
        var exception = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("Invalid JSON domain-event upcaster registrations", exception.Message,
            StringComparison.Ordinal);
    }

    static T Committed<T>(T ev)
        where T : DomainEvent
    {
        ev.AttachMetadata(new DomainEventMetadata(
            Uuid.CreateVersion4(),
            Uuid.CreateVersion4(),
            1,
            DateTimeOffset.UtcNow));
        return ev;
    }
}
