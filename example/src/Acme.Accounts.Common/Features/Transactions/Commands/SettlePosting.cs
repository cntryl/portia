namespace Acme.Accounts.Common.Features.Transactions.Commands;

/// <summary>Asks the ledger to finish a posting backed by a committed intent.</summary>
/// <param name="Tenant">The tenant that owns the posting.</param>
/// <param name="TransactionId">The stable identity of the pending posting.</param>
/// <param name="Source">The committed event that caused this request.</param>
/// <param name="RequestId">The stable identity of the reconciliation effect.</param>
[Discriminator("transactions.settle_posting", 1)]
public sealed record SettlePosting(TenantId Tenant, Uuid TransactionId, DomainEventPosition Source, Uuid RequestId)
    : IRequest, IIdentifiedRequest, ISystemRequest, ITenantRequest;
