namespace Portia.Accounts;

/// <summary>Shared account identity carried by account commands and queries.</summary>
public interface IAccountRequest : ITenantRequest
{
    /// <summary>Gets the account identity.</summary>
    Uuid AccountId { get; }
}

/// <summary>Opens an account for one tenant.</summary>
/// <param name="Tenant">The tenant that owns the account.</param>
/// <param name="AccountId">The stable account identity.</param>
/// <param name="InitialBalanceCents">The nonnegative starting balance in cents.</param>
public sealed record OpenAccount(TenantId Tenant, Uuid AccountId, long InitialBalanceCents)
    : IRequest<PortiaCreateOutcome>, IAccountRequest;

/// <summary>Deposits money into an existing account.</summary>
/// <param name="Tenant">The tenant that owns the account.</param>
/// <param name="AccountId">The account identity.</param>
/// <param name="AmountCents">The positive deposit amount in cents.</param>
/// <param name="DepositId">The caller's stable identity for this deposit.</param>
public sealed record DepositFunds(TenantId Tenant, Uuid AccountId, long AmountCents, Uuid DepositId)
    : IRequest, IAccountRequest, IIdentifiedRequest
{
    Uuid IIdentifiedRequest.RequestId => DepositId;
}

/// <summary>Reads one account's projected balance.</summary>
/// <param name="Tenant">The tenant that owns the account.</param>
/// <param name="AccountId">The account identity.</param>
public sealed record GetAccount(TenantId Tenant, Uuid AccountId)
    : IRequest<AccountReadModel>, IReadOnlyRequest, IAccountRequest;

/// <summary>The simple account data contract returned by repository queries.</summary>
/// <param name="AccountId">The account identity.</param>
/// <param name="BalanceCents">The projected balance in cents.</param>
public sealed record AccountReadModel(Uuid AccountId, long BalanceCents);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AccountReadModel))]
[JsonSerializable(typeof(DomainEventPosition))]
[JsonSerializable(typeof(AccountProjectionHistory))]
public sealed partial class AccountsJsonContext : JsonSerializerContext;
