using Acme.Accounts.Common.Features.Accounts.Queries;
using Acme.Accounts.Host;
using Acme.Accounts.Host.Persistence;
using Acme.Accounts.Host.Telemetry;
using Acme.Accounts.Support.Host.Authentication;
using Cntryl.Portia;
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAccountsAuthentication(builder.Environment);
builder.Services.AddAccountsTelemetry("portia.accounts.mcp");
var portia = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment)
    .AddMcpTool<GetAccount>(tool => tool.Authenticated())
    .AddMcpHttp();

if (portia.HasAccountBalanceDirectory())
    _ = portia.AddMcpTool<ListAccountBalances>(tool => tool.Authenticated());

await using var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapPortiaMcp();
app.MapPortiaProbes(readinessPath: "/healthz").AllowAnonymous();
await app.RunAsync();
