namespace Cntryl.Portia;

/// <summary>Proves that a store's composition ports share one scoped registration.</summary>
public sealed class ProjectionCompositionTests
{
    /// <summary>Both ports resolve the same store within one scope.</summary>
    [Fact]
    public async Task ShouldShareScopedStoreGivenTwoProjectionPorts()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();
        _ = builder.AddProjectionStore(static _ => new Store(), typeof(IRows), typeof(IDirectory));
        await using var provider = services.BuildServiceProvider();
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();

        // Act
        var rows = first.ServiceProvider.GetRequiredService<IRows>();
        var directory = first.ServiceProvider.GetRequiredService<IDirectory>();
        var other = second.ServiceProvider.GetRequiredService<IRows>();

        // Assert
        Assert.Same(rows, directory);
        Assert.Same(rows, first.ServiceProvider.GetRequiredService<Store>());
        Assert.NotSame(rows, other);
        Assert.True(builder.HasPort<IDirectory>());
        Assert.False(builder.HasPort<IDisposable>());
    }

    /// <summary>An existing unkeyed port prevents a second store registration.</summary>
    [Fact]
    public void ShouldRejectDuplicateGivenAnotherStoreOwnsThePort()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();
        _ = builder.AddProjectionStore(static _ => new Store(), typeof(IRows));

        // Act
        var error = Record.Exception(() => builder.AddProjectionStore(static _ => new OtherStore(), typeof(IDirectory), typeof(IRows)));

        // Assert
        Assert.Contains(nameof(IRows), Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.False(builder.HasPort<IDirectory>());
        Assert.False(builder.HasPort<OtherStore>());
    }

    interface IRows;
    interface IDirectory;
    sealed class Store : InMemoryProjectionStore, IRows, IDirectory;
    sealed class OtherStore : InMemoryProjectionStore, IRows, IDirectory;
}
