using Acme.Accounts.Common.Features.Accounts.Queries;
using Acme.Accounts.Host;
using Acme.Accounts.Host.Authentication;
using Acme.Accounts.Host.Telemetry;
using Cntryl.Portia;
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAccountsAuthentication(builder.Environment);
builder.Services.AddAccountsTelemetry("portia.accounts.mcp");
_ = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment, projectBalances: false)
    .AddMcpTool<GetAccount>(tool => tool.ReadOnly().Authenticated())
    .AddMcpHttp();

await using var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapPortiaMcp();
app.MapPortiaProbes(readinessPath: "/healthz").AllowAnonymous();
await app.RunAsync();
