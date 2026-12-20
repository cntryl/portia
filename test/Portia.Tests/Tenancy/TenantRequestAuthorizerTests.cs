using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>
///     Verifies the framework's tenant-scope authorization: one selected <see cref="TenantRequestAuthorizer" />
///     denies every <see cref="ITenantRequest" /> whose tenant is not the actor's, resolved by the
///     application's <see cref="IActorTenantResolver" />, and hosted startup refuses to run without that
///     resolver rather than letting every tenant request fail or pass by accident.
/// </summary>
public sealed class TenantRequestAuthorizerTests
{
    static readonly TenantId Acme = new("acme");

    /// <summary>An actor acting in its own tenant is authorized and handled.</summary>
    [Fact]
    public async Task ShouldAuthorizeActorGivenOwnTenant()
    {
        // Arrange
        await using var app = CreateApplication();

        // Act
        var result = await app.SendAsync(new TenantScopedCommand(Acme), Actor("acme"), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
    }

    /// <summary>An actor whose tenant differs, has no tenant, or has a malformed tenant claim is denied.</summary>
    /// <param name="claim">The actor's tenant claim, or null for none.</param>
    [Theory]
    [InlineData("beta")]
    [InlineData(null)]
    [InlineData("a/b")]
    public async Task ShouldDenyActorGivenActorOutsideRequestTenant(string? claim)
    {
        // Arrange
        await using var app = CreateApplication();

        // Act
        var result = await app.SendAsync(new TenantScopedCommand(Acme), Actor(claim), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Forbidden, result.Error?.Kind);
    }

    /// <summary>An actor with two tenant claims belongs to no single tenant and is denied.</summary>
    [Fact]
    public async Task ShouldDenyActorGivenAmbiguousTenant()
    {
        // Arrange
        await using var app = CreateApplication();
        var actor = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "user"), new Claim("tenant_id", "acme"), new Claim("tenant_id", "beta")], "Tests"));

        // Act
        var result = await app.SendAsync(new TenantScopedCommand(Acme), actor, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Forbidden, result.Error?.Kind);
    }

    /// <summary>A system actor acts in any tenant, so reactions and schedules are not blocked.</summary>
    [Fact]
    public async Task ShouldExemptActorGivenSystemActor()
    {
        // Arrange
        await using var app = CreateApplication();

        // Act
        var result = await app.SendAsync(new TenantScopedCommand(Acme), RequestActor.System, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
    }

    /// <summary>Trusted system dispatch still requires the application to serve the request tenant.</summary>
    [Fact]
    public async Task ShouldRejectSystemDispatchGivenInactiveTenant()
    {
        // Arrange
        var directory = new FixedTenantDirectory(new TenantId("other"));
        await using var app = CreateApplication(directory);

        // Act
        var result = await app.SendAsync(new TenantScopedCommand(Acme), RequestActor.System, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Validation, result.Error?.Kind);
    }

    /// <summary>HTTP handoff authorization checks the directory before enqueueing work.</summary>
    [Fact]
    public async Task ShouldRejectPreflightGivenInactiveTenant()
    {
        // Arrange
        await using var app = CreateApplication(new FixedTenantDirectory());
        var bus = app.Services.GetRequiredService<IRequestBus>();
        var context = bus.CreateContext(RequestActor.System);

        // Act
        var result = await bus.AuthorizeAsync(new TenantScopedCommand(Acme), context, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Validation, result.Error?.Kind);
    }

    /// <summary>A hosted tenant request requires the same directory used by tenant workloads.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenTenantHandlerWithoutDirectory()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia().AddRequestHandler<TenantScopedCommandHandler>();
        using var host = builder.Build();

        // Act
        var error = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(nameof(ITenantDirectory), failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(TenantScopedCommand), failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Partial membership evidence leaves admission unknown until a complete lookup succeeds.</summary>
    [Fact]
    public async Task ShouldDeferThenResumeDispatchGivenInterruptedSnapshot()
    {
        // Arrange
        var directory = new SnapshotDirectory { Interrupted = true };
        await using var app = CreateApplication(directory);
        var ct = TestContext.Current.CancellationToken;
        var request = new TenantScopedCommand(Acme);

        // Act
        var interrupted = await app.SendAsync(request, RequestActor.System, ct);
        directory.Interrupted = false;
        var active = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, interrupted.Error?.Kind);
        Assert.True(interrupted.Error?.IsTransient);
        Assert.True(active.IsSuccess);
    }

    /// <summary>Composition refuses two competing tenant directory registrations.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenCompetingDirectories()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(Acme));
        _ = builder.Services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory());
        _ = builder.Services.AddPortia().AddRequestHandler<TenantScopedCommandHandler>();
        using var host = builder.Build();

        // Act
        var error = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("Found 2 unkeyed registrations", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Hosted startup fails when the authorizer is selected but no resolver is registered.</summary>
    [Fact]
    public async Task ShouldRequireResolverAtStartupGivenTenantScopedHandlerWithoutResolver()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia().AddRequestHandler<TenantScopedCommandHandler>()
            .AddRequestAuthorizer<TenantRequestAuthorizer>();

        // Act
        using var host = builder.Build();

        // Assert
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.StartsWith("IActorTenantResolver is required by TenantRequestAuthorizer.", failure.Message,
            StringComparison.Ordinal);
    }

    /// <summary>A registered resolver satisfies hosted startup.</summary>
    [Fact]
    public async Task ShouldStartGivenRegisteredResolver()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton<IActorTenantResolver>(new ClaimTenantResolver("tenant_id"));
        _ = builder.Services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(Acme));
        _ = builder.Services.AddPortia().AddRequestHandler<TenantScopedCommandHandler>()
            .AddRequestAuthorizer<TenantRequestAuthorizer>();
        using var host = builder.Build();

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.Null(exception);
    }

    static ApplicationFixture CreateApplication(ITenantDirectory? directory = null) => new(builder =>
    {
        _ = builder.Services.AddSingleton<ITenantDirectory>(directory ?? new FixedTenantDirectory(Acme));
        _ = builder.Services.AddSingleton<IActorTenantResolver>(new ClaimTenantResolver("tenant_id"));
        _ = builder.AddRequestHandler<TenantScopedCommandHandler>().AddRequestAuthorizer<TenantRequestAuthorizer>();
    });

    sealed class SnapshotDirectory : ITenantDirectory
    {
        internal bool Interrupted { get; set; }

        public async IAsyncEnumerable<TenantId> GetActiveTenantsAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            yield return Acme;
            await Task.Yield();

            if (Interrupted)
                throw new IOException("snapshot interrupted");
        }

        public async IAsyncEnumerable<TenantLifecycleChange> WatchAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield break;
        }
    }

    static ClaimsPrincipal Actor(string? tenant) => new(new ClaimsIdentity(
        tenant is null ? [new Claim("sub", "user")] : [new Claim("sub", "user"), new Claim("tenant_id", tenant)],
        "Tests"));
}
