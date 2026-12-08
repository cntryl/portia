using Acme.Accounts.Host;
using Acme.Accounts.Host.Telemetry;
using Acme.Accounts.Host.Worker;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);
_ = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment, projectBalances: true).AddWorkers();
builder.Services.AddAccountsTelemetry("portia.accounts.worker");

using var host = builder.Build();
var workerLogger = host.Services.GetRequiredService<ILoggerFactory>()
    .CreateLogger("Acme.Accounts.Host.Worker");
host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.Register(() =>
    AccountWorkerLog.Started(workerLogger));
await host.RunAsync();
