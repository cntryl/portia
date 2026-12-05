using Cntryl.Portia;
using Microsoft.AspNetCore.Builder;
using OpenTelemetry.Trace;
using Portia.Accounts.Common.Features.Accounts.Commands;
using Portia.Accounts.Common.Features.Accounts.Models;
using Portia.Accounts.Common.Features.Accounts.Queries;
using Portia.Accounts.Common.Features.Transactions.Commands;
using Portia.Accounts.Host;
using Portia.Accounts.Host.Authentication;
using Portia.Accounts.Host.Telemetry;

var builder = WebApplication.CreateBuilder(args);
var portia = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment, projectBalances: false);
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
app.MapPortiaGet<GetAccount, AccountReadModel>("/tenants/{tenant}/accounts/{account_id}");
app.MapPortiaOpenApi();
await app.RunAsync();
