using BenchmarkDotNet.Running;
using Cntryl.Portia;

if (args is ["accounts", var provider, var artifact])
    return await AccountsBenchmark.RunAsync(provider, artifact);

if (args is ["pattern-scale", .. var scaleArgs])
    return await PatternScaleBenchmark.RunAsync(scaleArgs);

if (args is ["pattern-scale-worker", .. var workerArgs])
    return await PatternScaleFleet.WorkerAsync(workerArgs);

if (Environment.GetEnvironmentVariable("PORTIA_OPERATIONAL_WORKER") is "run" or "smoke")
    await OperationalWorkerBenchmark.RunAsync();
else if (Environment.GetEnvironmentVariable("PORTIA_OPERATIONAL_BASELINE_DIRECT") == "1")
    await OperationalJournalBaselineBenchmarks.RunDirectAsync();
else
    BenchmarkSwitcher.FromAssembly(typeof(UuidV5Benchmarks).Assembly).Run(args);

return 0;
