using System.Text.Json.Serialization;

namespace Portia.Accounts.Host.Persistence;

/// <summary>JSON metadata for balances and source evidence persisted by the projection adapters.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AccountReadModel))]
[JsonSerializable(typeof(DomainEventPosition))]
[JsonSerializable(typeof(AccountProjectionHistory))]
[JsonSerializable(typeof(AccountProjectionEntry))]
public sealed partial class AccountsJsonContext : JsonSerializerContext;
