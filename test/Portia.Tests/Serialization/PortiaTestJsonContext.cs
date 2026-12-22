using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DomainEventValidationTests.ValidationEvent))]
[JsonSerializable(typeof(OrderPlacedV1))]
[JsonSerializable(typeof(OrderPlacedV2))]
[JsonSerializable(typeof(AllocationProbeAction))]
[JsonSerializable(typeof(AllocationProbeQuery))]
[JsonSerializable(typeof(SerializerTestRequest))]
[JsonSerializable(typeof(SerializerTestUuidRequest))]
[JsonSerializable(typeof(RequestEnvelopeContextTests.EnvelopeCommand))]
[JsonSerializable(typeof(RequestPipelineBehaviorTests.MixedShape))]
[JsonSerializable(typeof(TenantScopedCommand))]
[JsonSerializable(typeof(RequireAuthorizationTests.UnprotectedCommand))]
[JsonSerializable(typeof(RequireAuthorizationTests.UnprotectedQuery))]
[JsonSerializable(typeof(RequireAuthorizationTests.UnprotectedStream))]
[JsonSerializable(typeof(RequireAuthorizationTests.AnonymousQuery))]
[JsonSerializable(typeof(RequireAuthorizationTests.AuthorizedCommand))]
[JsonSerializable(typeof(RequireAuthorizationTests.FamilyCommand))]
[JsonSerializable(typeof(RequireAuthorizationTests.PermissionCommand))]
[JsonSerializable(typeof(AuthorizedAction))]
[JsonSerializable(typeof(GetOrder))]
[JsonSerializable(typeof(GuardedAction))]
[JsonSerializable(typeof(GuardedAndAuthorizedAction))]
[JsonSerializable(typeof(GuardedQuery))]
[JsonSerializable(typeof(TieredRequest))]
[JsonSerializable(typeof(ClockProbe))]
[JsonSerializable(typeof(RequestPipelineBehaviorTests.PipelineAction))]
[JsonSerializable(typeof(RequestPipelineBehaviorTests.PipelineQuery))]
[JsonSerializable(typeof(RequestPipelineBehaviorTests.PipelineStream))]
[JsonSerializable(typeof(RequestPipelineBehaviorTests.InvalidPipelineAction))]
[JsonSerializable(typeof(RequestPipelineBehaviorTests.NestedConcurrentAction))]
[JsonSerializable(typeof(RequestGuardTests.GuardedCommand))]
[JsonSerializable(typeof(RequestGuardTests.GuardedQuery), TypeInfoPropertyName = "RequestGuardTestsGuardedQuery")]
[JsonSerializable(typeof(RequestGuardTests.FailingQuery))]
[JsonSerializable(typeof(RequestGuardTests.FamilyQuery))]
[JsonSerializable(typeof(RequestGuardTests.GuardedStream))]
[JsonSerializable(typeof(RequestGuardQueueTests.RetryCommand))]
[JsonSerializable(typeof(CreateUser))]
[JsonSerializable(typeof(JwtActorParityTests.ObserveJwtActor))]
[JsonSerializable(typeof(JwtActorParityTests.JwtActorObservation))]
[JsonSerializable(typeof(JwtActorParityTests.JwtActorRecorded))]
[JsonSerializable(typeof(CustomTransportRequest))]
[JsonSerializable(typeof(UnhandledEvent))]
[JsonSerializable(typeof(QueueRunnerTests.InvalidChangeValue))]
[JsonSerializable(typeof(RunnerFaultVisibilityTests.RunnerFaultAction))]
[JsonSerializable(typeof(TransportExecutionContextTests.TransportCommand))]
[JsonSerializable(typeof(OperationalValidationAuthorityTests.StockOffered))]
[JsonSerializable(typeof(OperationalValidationAuthorityTests.ReservationAccepted))]
[JsonSerializable(typeof(OperationalValidationAuthorityTests.OrderPlaced))]
[JsonSerializable(typeof(OperationalValidationAuthorityTests.OrderRejected))]
[JsonSerializable(typeof(OperationalValidationAuthorityTests.OrderConfirmed))]
sealed partial class PortiaTestJsonContext : JsonSerializerContext;

/// <summary>Adds this assembly's generated metadata to the shared <see cref="TestJson" /> helpers.</summary>
static class PortiaTestJsonContextRegistration
{
    [ModuleInitializer]
    internal static void Register() => TestJson.Register(PortiaTestJsonContext.Default);
}
