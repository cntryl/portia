namespace Cntryl.Portia;

public interface ITestProjectionRepository : IProjectionStore
{
    TestProjection Projection { get; }
}
