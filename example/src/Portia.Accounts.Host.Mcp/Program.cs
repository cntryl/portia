using Cntryl.Portia;
using Microsoft.AspNetCore.Builder;
using Portia.Accounts.Common.Features.Accounts.Queries;
using Portia.Accounts.Host;
using Portia.Accounts.Host.Authentication;
using Portia.Accounts.Host.Telemetry;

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
