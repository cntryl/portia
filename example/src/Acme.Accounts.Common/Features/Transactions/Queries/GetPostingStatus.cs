using Acme.Accounts.Common.Features.Accounts.Commands;
using Acme.Accounts.Common.Features.Transactions.Models;

namespace Acme.Accounts.Common.Features.Transactions.Queries;

/// <summary>Reads the committed status of an account posting.</summary>
/// <param name="Tenant">The tenant that owns the account.</param>
/// <param name="AccountId">The account that owns the posting.</param>
/// <param name="TransactionId">The original posting identity.</param>
[Discriminator("transactions.get_posting_status", 1)]
public sealed record GetPostingStatus(TenantId Tenant, Uuid AccountId, Uuid TransactionId)
    : IRequest<PostingStatus>, IReadOnlyRequest, IAccountRequest, ICallable;
