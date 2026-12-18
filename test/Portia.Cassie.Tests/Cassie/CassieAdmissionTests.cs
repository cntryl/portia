using Cntryl.Cassie.Connection;

namespace Cntryl.Portia;

/// <summary>Cassie's configured pool bounds hosted projection admission.</summary>
public sealed class CassieAdmissionTests
{
    /// <summary>The projection budget starts no larger than Cassie's local connection pool.</summary>
    [Fact]
    public void ShouldUseCassiePoolLimitGivenWorkerAdmission()
    {
        // Arrange
        var services = new ServiceCollection();
        var connection = new CassieConnectionStringBuilder("Host=127.0.0.1;Port=1;Database=postgres;Username=root")
        {
            MaxPoolSize = 1
        };
        _ = services.AddPortia().AddCassie(connection.ConnectionString);
        using var provider = services.BuildServiceProvider();

        // Act
        var classifier = Assert.Single(provider.GetServices<CapacityClassifier>());
        var gate = WorkerAdmission.Create(provider);
        var budget = gate.Observe([WorkerAdmission.Projections]).Single();

        // Assert
        Assert.Equal(1, classifier.PoolSize);
        Assert.Equal(WorkerAdmission.Projections, classifier.Dependency);
        Assert.Equal(1, budget.Target);
        Assert.Equal("provider_pool", budget.Reason);
    }
}
