# Packed integration consumers

These examples run `App/`, a small Portia application with Fitz event streams, Cassie projections,
and two authorized HTTP routes. The project references the host harness and the opt-in
`Cntryl.Portia.Testing.Fitz` and `Cntryl.Portia.Testing.Cassie` fixtures. Docker must be running
and able to pull the pinned images. Run a scenario from the repository root.

```sh
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- graph
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- compliance
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- http
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- database
dotnet run --project smoke/Portia.Testing.Xunit.PackageConsumer -- fitz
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

With no argument, all five run. CI packs the release packages first and passes
`-p:PortiaSmokePackageVersion=<version>`, so the same examples run against the packed artifacts.
