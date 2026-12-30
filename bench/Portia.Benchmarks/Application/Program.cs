using BenchmarkDotNet.Running;
using Cntryl.Portia;

if (args is ["accounts", "compare", var directory])
    return AccountsLatencyQualification.Compare(directory);

if (args is ["accounts", var provider, var artifact])
    return await AccountsBenchmark.RunAsync(provider, artifact);

if (args is ["pattern-scale", .. var scaleArgs])
    return await PatternScaleBenchmark.RunAsync(scaleArgs);

if (args is ["pattern-scale-worker", .. var workerArgs])
    return await PatternScaleFleet.WorkerAsync(workerArgs);

BenchmarkSwitcher.FromAssembly(typeof(UuidV5Benchmarks).Assembly).Run(args);

return 0;
