using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

public sealed class ExplicitRegistrationConsumerTests
{
    [Fact]
    public void ShouldRegisterComponentsGivenGenericHelperAndMethodGroupsAcrossAssemblies()
    {
        // Arrange
        var assembly = GeneratorCompilation.Compile("""
            using System;
            using System.Linq;
            using Cntryl.Portia;
            using Cntryl.Portia.Consumer;
            using Microsoft.Extensions.DependencyInjection;
            public static class Scenario
            {
                static PortiaBuilder AddHandler<T>(PortiaBuilder portia) where T : class =>
                    portia.AddRequestHandler<T>();

                public static bool Run()
                {
                    var services = new ServiceCollection();
                    var portia = services.AddPortia();
                    Func<PortiaBuilder> addHandler = portia.AddRequestHandler<FeatureTwoHandler>;
                    Func<PortiaBuilder> addAuthorizer =
                        portia.AddRequestAuthorizer<FeatureOneAuthorizer>;
                    AddHandler<FeatureOneHandler>(portia);
                    addHandler();
                    addAuthorizer();
                    if (services.Any(s => s.ServiceType == typeof(RequestGuardRegistration))) return false;
                    Func<PortiaBuilder> addGuard = portia.AddRequestGuard<FeatureOneAuthorizer>;
                    addGuard();
                    if (services.Select(s => s.ImplementationInstance).OfType<RequestAuthorizerRegistration>().Single().AuthorizerType
                        != typeof(FeatureOneAuthorizer)) return false;
                    if (services.Select(s => s.ImplementationInstance).OfType<RequestGuardRegistration>().Single().GuardType
                        != typeof(FeatureOneAuthorizer)) return false;
                    return services.Select(s => s.ImplementationInstance).OfType<RequestTransportRegistration>()
                        .Select(registration => registration.RequestType)
                        .ToHashSet().SetEquals(new[] { typeof(FeatureOneRequest), typeof(FeatureTwoRequest) });
                }
            }
            """, new RegistrationCallInterceptorGenerator());

        // Act
        var registered = assembly.GetType("Scenario")!.GetMethod("Run")!.CreateDelegate<Func<bool>>()();

        // Assert
        Assert.True(registered);
    }

    [Fact]
    public async Task ShouldFailHostedStartupGivenGuardedHandlerWithoutPermissionEvaluator()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia();
        _ = builder.Services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<FeatureTwoRequest, FeatureTwoHandler, int>(_ => "features:two:read"));

        // Act
        using var host = builder.Build();

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains(nameof(IPermissionEvaluator), error.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(FeatureTwoRequest).FullName!, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldInferRequestTransportsGivenStronglyTypedOutboundCalls()
    {
        // Arrange
        const string source = """
                              using System.Linq;
                              using System.Threading.Tasks;
                              using Cntryl.Portia;
                              using Cntryl.Portia.Testing;
                              using Microsoft.Extensions.DependencyInjection;
                              [RequestRoute("app", "accounts", "*", "deposit")]
                              [Discriminator("app.accounts.call")]
                              [RequestTransport("callable")]
                              public sealed record CallAccount(int Amount) : IRequest;
                              [RequestRoute("app", "accounts", "*", "queue")]
                              [Discriminator("app.accounts.queue")]
                              [RequestTransport("queue")]
                              public sealed record QueueAccount(int Amount) : IRequest;
                              [RequestRoute("app", "accounts", "*", "notice")]
                              [Discriminator("app.accounts.notice")]
                              [RequestTransport("notice")]
                              public sealed record NoticeAccount(int Amount) : IRequest;
                              [RequestRoute("app", "accounts", "*", "schedule")]
                              [Discriminator("app.accounts.schedule")]
                              [RequestTransport("schedule")]
                              public sealed record ScheduleAccount(int Amount) : IRequest;
                              public static class Scenario
                              {
                                  public static ValueTask<RemoteRequestOutcome> Call(IRemoteRequestSender sender)
                                      => sender.SendAsync(new CallAccount(10));
                                  public static ValueTask Queue(IRequestQueuePublisher sender)
                                      => sender.EnqueueAsync(new QueueAccount(10));
                                  public static ValueTask Notice(INoticeRequestSender sender)
                                      => sender.PublishAsync(new NoticeAccount(10));
                                  public static ValueTask<string> Schedule(IRequestScheduler sender, RequestScheduleSpec spec)
                                      => sender.ScheduleAsync(new ScheduleAccount(10),
                                          new RequestScheduleOptions(spec, RequestActor.System));

                                  public static bool Run()
                                  {
                                      var services = new ServiceCollection();
                                      services.AddPortia();
                                      var requests = services.OfType<ServiceDescriptor>()
                                          .Select(descriptor => descriptor.ImplementationInstance)
                                          .OfType<RequestTransportRegistration>()
                                          .Select(registration => registration.RequestType)
                                          .ToArray();
                                      return requests.Length == 4
                                          && requests.Contains(typeof(CallAccount))
                                          && requests.Contains(typeof(QueueAccount))
                                          && requests.Contains(typeof(NoticeAccount))
                                          && requests.Contains(typeof(ScheduleAccount));
                                  }
                              }
                              """;
        var assembly = GeneratorCompilation.Compile(source, new RegistrationCallInterceptorGenerator());

        // Act
        var passed = assembly.GetType("Scenario")!.GetMethod("Run")!.CreateDelegate<Func<bool>>()();

        // Assert
        Assert.True(passed);
    }

    [Fact]
    public void ShouldKeepHandlersAndAuthorizersIndependentGivenSelectedRegistrations()
    {
        // Arrange
        const string source = """
                              using System;
                              using System.Linq;
                              using System.Security.Claims;
                              using System.Threading;
                              using System.Threading.Tasks;
                              using Cntryl.Portia;
                              using Cntryl.Portia.Testing;
                              using Microsoft.Extensions.DependencyInjection;
                              public sealed record Request : IRequest;
                              public class Selected : IRequestHandler<Request>, IRequestAuthorizer<Request>
                              {
                                  public ValueTask<Result> HandleAsync(IRequestContext<Request> c, CancellationToken ct) => ValueTask.FromResult(Result.Success);
                                  public ValueTask<Result> AuthorizeAsync(IRequestContext<Request> c, CancellationToken ct) => ValueTask.FromResult(Result.Success);
                              }
                              public class Unselected : IRequestHandler<Request>, IRequestAuthorizer<Request>
                              {
                                  public ValueTask<Result> HandleAsync(IRequestContext<Request> c, CancellationToken ct) => throw new Exception();
                                  public ValueTask<Result> AuthorizeAsync(IRequestContext<Request> c, CancellationToken ct) => throw new Exception();
                              }
                              public static class Scenario
                              {
                                  public static bool Run()
                                  {
                                      var services = new ServiceCollection();
                                      var portia = services.AddPortia().AddRequestHandler<Selected>();
                                      if (services.Any(s => s.ServiceType == typeof(RequestAuthorizerRegistration))) return false;
                                      portia.AddRequestHandler<Selected>();
                                      portia.AddRequestAuthorizer<Selected>();
                                      if (!services.Any(s => s.ServiceType == typeof(RequestAuthorizerRegistration))) return false;
                                      var count = services.Count;
                                      try { portia.AddRequestHandler<Unselected>(); return false; }
                                      catch (InvalidOperationException) { }
                                      return services.Count == count && !services.Any(s => s.ServiceType == typeof(Unselected));
                                  }
                              }
                              """;
        var assembly = GeneratorCompilation.Compile(source, new RegistrationCallInterceptorGenerator());

        // Act
        var passed = assembly.GetType("Scenario")!.GetMethod("Run")!.CreateDelegate<Func<bool>>()();

        // Assert
        Assert.True(passed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldContributeDispatchEventsAndTransportsGivenBothFeatures(bool reverse)
    {
        // Arrange
        var services = ConsumerHost.CreateServices();

        if (reverse)
        {
            _ = services.AddReporting();
            _ = services.AddAccounts();
        }
        else
        {
            _ = services.AddAccounts();
            _ = services.AddReporting();
        }


        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = provider.CreateAsyncScope();

        // Act
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Assert
        Assert.Equal(11, (await bus.SendAsync(new FeatureOneRequest(10), RequestActor.System, ct: TestContext.Current.CancellationToken)).Value);
        Assert.Equal(12, (await bus.SendAsync(new FeatureTwoRequest(10), RequestActor.System, ct: TestContext.Current.CancellationToken)).Value);
        var transports = provider.GetServices<RequestTransportRegistration>().ToArray();
        Assert.Equal(4, transports.Length);
        Assert.Contains(transports, registration => registration.RequestType == typeof(FeatureOneRequest));
        Assert.Contains(transports, registration => registration.RequestType == typeof(FeatureTwoRequest));
        var serializer = provider.GetRequiredService<IDomainEventSerializer>();
        var id = Uuid.CreateVersion4();
        DomainEvent[] events = [new Deposited(1), new FeatureOneObserved(2), new FeatureTwoObserved(3)];

        foreach (var ev in events)
        {
            _ = DomainEventSeed.Attach(ev, id, 1);
            Assert.Equal(ev.GetType(), serializer.Deserialize(serializer.Serialize(ev)).GetType());
        }
    }

    [Fact]
    public void ShouldFailWithoutPartialRegistrationGivenConflictingHandlersWhenRegistering()
    {
        // Arrange
        var assembly = GeneratorCompilation.Compile("""
                                                    using System;
                                                    using System.Threading;
                                                    using System.Threading.Tasks;
                                                    using Cntryl.Portia;
                                                    using Cntryl.Portia.Testing;
                                                    using Cntryl.Portia.Consumer;
                                                    using Microsoft.Extensions.DependencyInjection;
                                                    public static class Scenario
                                                    {
                                                        static PortiaBuilder AddHandler<T>(PortiaBuilder builder) where T : class =>
                                                            builder.AddRequestHandler<T>();

                                                        public static bool Run()
                                                        {
                                                            var services = new ServiceCollection();
                                                            services.AddAccounts();
                                                            var count = services.Count;
                                                            try { AddHandler<Conflict>(services.AddPortia()); return false; }
                                                            catch (InvalidOperationException exception) { return services.Count == count && exception.Message.Contains("conflicting"); }
                                                        }
                                                    }
                                                    public sealed record NewRequest : IRequest;
                                                    public class Conflict : IRequestHandler<NewRequest>, IRequestHandler<FeatureOneRequest, int>
                                                    {
                                                        public ValueTask<Result> HandleAsync(IRequestContext<NewRequest> c, CancellationToken ct)
                                                            => ValueTask.FromResult(Result.Success);
                                                        public ValueTask<Result<int>> HandleAsync(IRequestContext<FeatureOneRequest> c, CancellationToken ct)
                                                            => ValueTask.FromResult(Result<int>.Success(0));
                                                    }
                                                    """, new RegistrationCallInterceptorGenerator(),
            new PortiaServiceRegistrationGenerator());

        // Act
        var run = assembly.GetType("Scenario")!.GetMethod("Run")!.CreateDelegate<Func<bool>>();

        // Assert
        Assert.True(run());
    }

    [Fact]
    public void ShouldComposeIdempotentlyGivenExplicitFeaturesThroughPublicApi()
    {
        // Arrange
        var assembly = GeneratorCompilation.Compile("""
                                                    using Cntryl.Portia;
                                                    using Cntryl.Portia.Testing;
                                                    using Cntryl.Portia.Consumer;
                                                    using Microsoft.Extensions.DependencyInjection;
                                                    public static class Scenario
                                                    {
                                                        public static int Run()
                                                        {
                                                            var services = new ServiceCollection();
                                                            services.AddAccounts();
                                                            services.AddReporting();
                                                            var count = services.Count;
                                                            services.AddAccounts();
                                                            services.AddReporting();
                                                            return services.Count - count;
                                                        }
                                                    }
                                                    """);

        // Act
        var run = assembly.GetType("Scenario")!.GetMethod("Run")!.CreateDelegate<Func<int>>();

        // Assert
        Assert.Equal(0, run());
    }
}
