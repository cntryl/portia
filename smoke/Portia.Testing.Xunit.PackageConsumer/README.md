# Packed integration consumers

These examples run `App/`, a small Portia application with Fitz event streams, Cassie projections,
and two authorized HTTP routes. The project references the host harness and the opt-in
`Cntryl.Portia.Testing.Fitz` and `Cntryl.Portia.Testing.Cassie` fixtures. Docker must be running
and able to pull the latest images. Run a scenario from the repository root.

```sh
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- graph
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- compliance
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- http
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- database
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- fitz
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- transports
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- aws
```

- `graph` boots the application's real `Program`, projects a global directory stream into vertex and
  edge tables, and queries a Cassie property graph.
- `compliance` processes one global workload and one per tenant for two tenants, which share a case
  value, to verify their projection keys stay distinct.
- `http` boots the application on TestServer. An anonymous request is rejected, a request as a test
  user is accepted, and the projected count is read back over HTTP.
- `database` gives two tests their own databases with the application's schema and verifies that
  they are isolated. It checks the Cassie catalog after disposing a database containing a property graph.
- `fitz` composes an application on a ready Fitz SDK client and waits for the value it wrote to
  become visible through a read.
- `transports` runs a producer and two workers on one Fitz broker. It checks actor and request
  identity across typed RPC, queues, notices, direct and broadcast schedules, and a single schedule
  handed off to a queue. The scheduled cases wait for the same broker firing minute.
- `aws` runs the AWS secrets reader and data protection key ring through the AWS SDK against its own
  Sqrzl container (`SQRZL_TEST_IMAGE`): host restart, key rotation and retirement, and redacted failures.

With no argument, all seven run. CI packs the release packages first and passes
`-p:PortiaSmokePackageVersion=<version>`, so the same examples run against the packed artifacts.
