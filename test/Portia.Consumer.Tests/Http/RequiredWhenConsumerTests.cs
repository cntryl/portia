namespace Cntryl.Portia.Consumer;

public sealed class RequiredWhenConsumerTests
{
    [Theory]
    [InlineData("""{"plan":"scheduled"}""", 400)]
    [InlineData("""{"plan":"scheduled","send_at":"  "}""", 400)]
    [InlineData("""{"plan":"scheduled","send_at":"later"}""", 200)]
    [InlineData("""{"plan":"SCHEDULED"}""", 200)]
    [InlineData("""{"plan":"manual"}""", 200)]
    public async Task ShouldRequireValueGivenMatchingOrdinalSelector(string json, int expected)
    {
        // Arrange
        var assembly = CompileGuarded(binding: "", services: "");

        // Act
        var (status, _) = await HttpConsumerScenario.RunAsync(assembly, "/jobs", json);

        // Assert
        Assert.Equal(expected, status);
    }

    [Fact]
    public async Task ShouldAuthorizeFirstGivenUnmetConditionalRequirement()
    {
        // Arrange
        var assembly = CompileGuarded("[RequiresPermission(\"jobs:schedule\")]", """
            builder.Services.AddSingleton<IPermissionEvaluator, Permissions>();
            """, """
            public sealed class Permissions : IPermissionEvaluator
            {
                public ValueTask<Result> EvaluateAsync(System.Security.Claims.ClaimsPrincipal actor, string permission,
                    CancellationToken ct = default) => ValueTask.FromResult(actor.Identity?.IsAuthenticated == true
                        ? Result.Success
                        : Result.Failure(RequestError.Unauthorized("Authentication required.")));
            }
            """);

        // Act
        var (status, _) = await HttpConsumerScenario.RunAsync(assembly, "/jobs", """{"plan":"scheduled"}""");

        // Assert
        Assert.Equal(401, status);
    }

    static System.Reflection.Assembly CompileGuarded(string binding, string services, string declarations = "") =>
        HttpConsumerScenario.Compile(
            $$"""
            {{binding}}
            public sealed record Binding([property: JsonPropertyName("plan")] string Mode,
                [property: JsonPropertyName("send_at")] string? SendAt = null) : IRequest<string>;

            public sealed class ScheduleGuard : IRequestGuard<Binding>
            {
                public ValueTask<Result> GuardAsync(IRequestContext<Binding> context, CancellationToken ct) =>
                    ValueTask.FromResult(context.Request.Mode == "scheduled" && string.IsNullOrWhiteSpace(context.Request.SendAt)
                        ? Result.Failure(RequestError.Validation("A schedule time is required."))
                        : Result.Success);
            }

            {{declarations}}
            """,
            "request.Mode",
            "app.MapPortiaPost<Binding, string>(\"/jobs\");",
            "builder.Services.AddPortia().AddRequestGuard<ScheduleGuard>(); " + services);
}
