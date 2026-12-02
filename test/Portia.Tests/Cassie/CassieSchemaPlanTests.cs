namespace Cntryl.Portia;

/// <summary>Checks the schema dependency plan used by Cassie startup and test provisioning.</summary>
public sealed class CassieSchemaPlanTests
{
    static readonly Func<IServiceProvider, CancellationToken, ValueTask> NoOp = static (_, _) => ValueTask.CompletedTask;

    /// <summary>Startup reports a missing dependency before attempting to connect to Cassie.</summary>
    [Fact]
    public async Task ShouldRejectMissingDependencyBeforeConnectingGivenApplicationComposition()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia()
            .AddCassie("Host=127.0.0.1;Port=1;Database=postgres;Username=root")
            .AddCassieSchema("orders", "v1", NoOp, "shared");
        await using var provider = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() => provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("shared", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Shared dependencies initialize before dependent projector schemas.</summary>
    [Fact]
    public void ShouldOrderDependenciesGivenProjectorSchema()
    {
        // Arrange
        CassieSchemaRegistration[] registrations =
        [
            new("orders", "v1", NoOp, ["shared"]),
            new("shared", "v1", NoOp, [])
        ];

        // Act
        var plan = CassieSchemaPlan.Create(registrations, ["orders"]);

        // Assert
        Assert.Equal(["shared", "orders"], plan.Select(static schema => schema.Name));
    }

    /// <summary>Missing application SQL is a startup error rather than an inferred schema.</summary>
    [Fact]
    public void ShouldRejectMissingSchemaGivenProjectorRequirement()
    {
        // Arrange
        CassieSchemaRegistration[] registrations = [];

        // Act
        var failure = Record.Exception(() => CassieSchemaPlan.Create(registrations, ["orders"]));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("orders", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A cyclic schema dependency cannot be initialized safely.</summary>
    [Fact]
    public void ShouldRejectCycleGivenSchemaDependencies()
    {
        // Arrange
        CassieSchemaRegistration[] registrations = [new("orders", "v1", NoOp, ["shared"]), new("shared", "v1", NoOp, ["orders"])];

        // Act
        var failure = Record.Exception(() => CassieSchemaPlan.Create(registrations, ["orders"]));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("cycle", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Ambiguous registrations are rejected even if their names agree.</summary>
    [Fact]
    public void ShouldRejectDuplicateSchemaGivenRegistrations()
    {
        // Arrange
        CassieSchemaRegistration[] registrations = [new("orders", "v1", NoOp, []), new("orders", "v1", NoOp, [])];

        // Act
        var failure = Record.Exception(() => CassieSchemaPlan.Create(registrations, ["orders"]));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("orders", error.Message, StringComparison.Ordinal);
    }
}
