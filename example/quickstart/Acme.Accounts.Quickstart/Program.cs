using System;
using Acme.Accounts.Adapters.Fitz.Features.Accounts.Repositories;
using Acme.Accounts.Adapters.Fitz.Hosting;
using Acme.Accounts.Common.Features.Accounts.Commands;
using Acme.Accounts.Common.Features.Accounts.Models;
using Acme.Accounts.Common.Features.Accounts.Queries;
using Acme.Accounts.Common.Features.Transactions.Commands;
using Acme.Accounts.Common.Features.Transactions.Models;
using Acme.Accounts.Common.Features.Transactions.Queries;
using Acme.Accounts.Core.Features.Accounts;
using Acme.Accounts.Core.Features.Accounts.Repositories;
using Acme.Accounts.Core.Features.Transactions;
using Acme.Accounts.Support.Host.Authentication;
using Acme.Accounts.Support.Host.Persistence;
using Cntryl.Fitz;
using Cntryl.Portia;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using var role = new ConfigurationManager();
_ = role.AddEnvironmentVariables().AddCommandLine(args);

if (role.GetValue<bool>("Accounts:Worker"))
{
    var worker = Host.CreateApplicationBuilder(args);
    _ = AddAccounts(worker).AddWorkers();
    using var host = worker.Build();
    await host.RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);
_ = AddAccounts(builder).AddHttp();
_ = builder.Services.AddAccountsAuthentication(builder.Environment);

await using var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapPortiaProbes(readinessPath: "/healthz").AllowAnonymous();
app.MapPortiaPost<OpenAccount, PortiaCreateOutcome>("/tenants/{tenant}/accounts/{account_id}/open",
    endpoint => endpoint.Created("/tenants/{tenant}/accounts/{account_id}", includePayload: false));
app.MapPortiaPost<DepositFunds>("/tenants/{tenant}/accounts/{account_id}/deposits");
app.MapPortiaPost<WithdrawFunds>("/tenants/{tenant}/accounts/{account_id}/withdrawals");
app.MapPortiaGet<GetPostingStatus, PostingStatus>("/tenants/{tenant}/accounts/{account_id}/postings/{transaction_id}");
app.MapPortiaGet<GetAccount, AccountReadModel>("/tenants/{tenant}/accounts/{account_id}");
await app.RunAsync();

static PortiaBuilder AddAccounts(IHostApplicationBuilder host)
{
    var settings = host.Configuration;
    var configuredTenant = settings["Accounts:Tenant"] ?? (host.Environment.IsDevelopment()
        ? "demo"
        : throw new InvalidOperationException("Accounts:Tenant is required outside Development."));
    var tenant = new TenantId(configuredTenant);
    var services = host.Services;
    var projection = new CheckpointIdentity(AccountsPortiaExtensions.ProjectorName,
        EventStreamPattern.ForTenant(AccountsPortiaExtensions.StreamArea));
    _ = services.Configure<PortiaStartupOptions>(settings.GetSection("Portia:Startup"));
    _ = services.AddPortiaProbes();
    _ = services.AddFitzAccountRepositories("kv://portia/accounts-quickstart/read-model");
    _ = services.AddScoped<IAccountReadRepository>(scope => new AccountProjectionReader(
        scope.GetRequiredService<IDomainEventReader>(),
        () => scope.GetRequiredService<IAccountProjectionView>(),
        scope.GetRequiredService<ProjectionFreshnessObserver>(), projection, null, null));
    return services.AddPortia()
        .AddAccountsFeature(tenant, settings)
        .AddTransactionsFeature()
        .AddAccountProjection(projection)
        .ExposeProjectionStore<FitzAccountRepository>(
            typeof(IAccountProjectionRepository), typeof(IAccountProjectionView))
        .AddFitz(settings.GetSection("Fitz"), fitz => fitz.DisableRequestWorkers()
            .UseKvCheckpoints("kv://portia/accounts-quickstart/reconciliation", KvDurability.Sync));
}
