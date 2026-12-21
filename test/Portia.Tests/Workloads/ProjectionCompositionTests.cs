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

    /// <summary>Forwards a custom scoped registration while preserving a keyed port.</summary>
    [Fact]
    public void ShouldExposeExistingFactoryGivenKeyedPort()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();
        var created = 0;
        _ = services.AddScoped(_ =>
        {
            created++;
            return new Store();
        });
        var keyed = new OtherStore();
        _ = services.AddKeyedSingleton<IRows>("other", keyed);
        var hasUnkeyed = builder.HasPort<IRows>();

        // Act
        _ = builder.ExposeProjectionStore<Store>(typeof(IRows), typeof(IDirectory));

        // Assert
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<Store>();
        Assert.False(hasUnkeyed);
        Assert.True(builder.HasPort<IRows>());
        Assert.Same(store, scope.ServiceProvider.GetRequiredService<IRows>());
        Assert.Same(store, scope.ServiceProvider.GetRequiredService<IDirectory>());
        Assert.Same(keyed, scope.ServiceProvider.GetRequiredKeyedService<IRows>("other"));
        Assert.Equal(1, created);
    }

    /// <summary>A previously supplied unkeyed port remains the application override.</summary>
    [Fact]
    public void ShouldPreserveExplicitPortGivenExistingOverride()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();
        var existing = new OtherStore();
        _ = services.AddSingleton<IRows>(existing);
        _ = services.AddScoped<Store>();

        // Act
        _ = builder.ExposeProjectionStore<Store>(typeof(IRows), typeof(IDirectory));

        // Assert
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.Same(existing, scope.ServiceProvider.GetRequiredService<IRows>());
        Assert.Same(scope.ServiceProvider.GetRequiredService<Store>(), scope.ServiceProvider.GetRequiredService<IDirectory>());
    }

    interface IRows;
    interface IDirectory;
    sealed class Store : InMemoryProjectionStore, IRows, IDirectory;
    sealed class OtherStore : InMemoryProjectionStore, IRows, IDirectory;
}
