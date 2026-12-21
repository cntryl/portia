namespace Acme.Accounts.Common.Features.Transactions.Commands;

/// <summary>Identifies internal posting reconciliation requests scoped to one tenant.</summary>
public interface IPostingReconciliationRequest : ISystemRequest, ITenantRequest;
