using Microsoft.Extensions.Logging;
using Portia.Accounts.Host;
using Portia.Accounts.Host.Telemetry;
using Portia.Accounts.Host.Worker;

var builder = Host.CreateApplicationBuilder(args);
_ = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment, projectBalances: true).AddWorkers();
builder.Services.AddAccountsTelemetry("portia.accounts.worker");

using var host = builder.Build();
var workerLogger = host.Services.GetRequiredService<ILoggerFactory>()
    .CreateLogger("Portia.Accounts.Host.Worker");
host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.Register(() =>
    AccountWorkerLog.Started(workerLogger));
await host.RunAsync();
