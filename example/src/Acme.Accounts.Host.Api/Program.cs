using Acme.Accounts.Common.Features.Accounts.Commands;
using Acme.Accounts.Common.Features.Accounts.Models;
using Acme.Accounts.Common.Features.Accounts.Queries;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Common.Features.Transactions.Queries;
using Acme.Accounts.Host;
using Acme.Accounts.Host.Api;
using Acme.Accounts.Host.Persistence;
using Acme.Accounts.Host.Telemetry;
using Acme.Accounts.Support.Host.Authentication;
using Cntryl.Portia;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
var conditionalBalance = builder.Configuration.GetValue<bool>("Accounts:BalanceConditionalRequests");
var portia = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment);
builder.Services.AddAccountsTelemetry("portia.accounts.api",
    tracing => tracing.AddAspNetCoreInstrumentation());
builder.Services.AddAccountsAuthentication(builder.Environment);
_ = portia.AddHttp();

await using var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapPortiaProbes(readinessPath: "/healthz").AllowAnonymous();
app.MapPortiaPost<OpenAccount, PortiaCreateOutcome>("/tenants/{tenant}/accounts/{account_id}/open",
    endpoint => endpoint.Created("/tenants/{tenant}/accounts/{account_id}", includePayload: false));
app.MapPortiaPost<DepositFunds>("/tenants/{tenant}/accounts/{account_id}/deposits");
app.MapPortiaPost<WithdrawFunds>("/tenants/{tenant}/accounts/{account_id}/withdrawals");
app.MapPortiaGet<GetPostingStatus, PostingStatus>("/tenants/{tenant}/accounts/{account_id}/postings/{transaction_id}");
var balance = app.MapPortiaGet<GetAccount, AccountReadModel>("/tenants/{tenant}/accounts/{account_id}", endpoint =>
{
    if (conditionalBalance)
        _ = endpoint.OnResult(AccountBalanceConditional.Apply);
});

if (conditionalBalance)
    balance.Add(static endpoint => endpoint.Metadata.Add(new ProducesResponseTypeMetadata(StatusCodes.Status304NotModified, typeof(void), [])));

if (portia.HasAccountBalanceDirectory())
    app.MapPortiaGet<ListAccountBalances, Page<AccountReadModel>>("/tenants/{tenant}/accounts/balances");

app.MapPortiaOpenApi();
await app.RunAsync();
