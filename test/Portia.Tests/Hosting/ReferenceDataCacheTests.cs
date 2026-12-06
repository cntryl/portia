namespace Cntryl.Portia;

/// <summary>Demonstrates retained caching in a scoped repository for stale-tolerant reference data.</summary>
public sealed class ReferenceDataCacheTests
{
    const string CacheName = "reference.country-labels";

    /// <summary>Each host, tenant, and visible label uses its own entry within the configured capacity.</summary>
    [Fact]
    public async Task ShouldUseTenantAndVisibilityGivenRetainedReferenceData()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var north = new CountryLabelKey(new TenantId("north"), "US", "en");
        var south = north with { Tenant = new TenantId("south") };
        var french = north with { Language = "fr" };
        var catalog = new CountryLabelSource();
        await using var firstHost = CreateHost(catalog);
        await using var secondHost = CreateHost(catalog);
        await using var firstScope = firstHost.CreateAsyncScope();
        await using var secondScope = secondHost.CreateAsyncScope();
        var first = firstScope.ServiceProvider.GetRequiredService<CountryLabelRepository>();
        var second = secondScope.ServiceProvider.GetRequiredService<CountryLabelRepository>();
        var original = await first.GetAsync(north, ct);
        catalog.Revision++;

        // Act
        var retained = await first.GetAsync(north, ct);
        var independent = await second.GetAsync(north, ct);
        var otherTenant = await first.GetAsync(south, ct);
        var otherLanguage = await first.GetAsync(french, ct);
        var reloadedAfterEviction = await first.GetAsync(north, ct);

        // Assert
        Assert.Same(original, retained);
        Assert.NotEqual(retained, independent);
        Assert.Equal(new CountryLabel("north/US/en/1"), independent);
        Assert.Equal(new CountryLabel("south/US/en/1"), otherTenant);
        Assert.Equal(new CountryLabel("north/US/fr/1"), otherLanguage);
        Assert.Equal(independent, reloadedAfterEviction);
        Assert.Equal(5, catalog.Loads);
    }

    static ServiceProvider CreateHost(CountryLabelSource data)
    {
        var services = new ServiceCollection();
        _ = services.AddScoped<CountryLabelRepository>();
        _ = services.AddSingleton(data);
        _ = services.AddPortia().AddLocalReadCache<CountryLabelKey, CountryLabel>(CacheName,
            new LocalReadCacheOptions(sizeLimit: 2, pendingLimit: 4, maximumAge: TimeSpan.FromSeconds(30)),
            static (scope, key, ct) => scope.GetRequiredService<CountryLabelSource>().LoadAsync(key, ct));
        return services.BuildServiceProvider(validateScopes: true);
    }

    readonly record struct CountryLabelKey(TenantId Tenant, string Country, string Language);

    sealed record CountryLabel(string Text);

    sealed class CountryLabelRepository([FromKeyedServices(CacheName)] LocalReadCache<CountryLabelKey, CountryLabel> labels)
    {
        internal ValueTask<CountryLabel?> GetAsync(CountryLabelKey key, CancellationToken ct) => labels.GetAsync(key, ct);
    }

    sealed class CountryLabelSource
    {
        internal int Revision { get; set; }
        internal int Loads { get; private set; }

        internal ValueTask<CountryLabel?> LoadAsync(CountryLabelKey key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Loads++;
            return ValueTask.FromResult<CountryLabel?>(new CountryLabel($"{key.Tenant.Value}/{key.Country}/{key.Language}/{Revision}"));
        }
    }
}
