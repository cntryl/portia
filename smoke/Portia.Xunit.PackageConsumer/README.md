# Packed integration consumers

These two runnable examples use the xUnit fixture, a normally composed Portia host, real Fitz
streams and Cassie projection transactions. Docker must be running and able to pull the pinned
images. From the repository root, run either example:

```sh
dotnet run --project smoke/Portia.Xunit.PackageConsumer -- graph
dotnet run --project smoke/Portia.Xunit.PackageConsumer -- compliance
```

`graph` projects a fixed global directory stream into vertex and edge tables and queries a Cassie
property graph. `compliance` processes one global workload and a workload for each of two tenants;
the tenants use the same case value to verify their projection keys remain distinct. Both wait on
captured hosted-worker fences instead of sleeping. With no argument, both examples run.

CI packs the release packages first and passes `-p:PortiaSmokePackageVersion=<version>` so these
same examples run against the packed artifacts. They use test-owned whole-service isolation; this
example does not exercise application-specific authorization or business outcome choreography.
