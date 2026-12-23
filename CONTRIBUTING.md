# Contributing

Install the .NET 11 SDK and [configure package access](docs/getting-started.md#configure-package-access).
Run these checks from the repository root. The build treats warnings as errors.

```sh
dotnet format Portia.slnx --verify-no-changes
dotnet format example/Account.slnx --verify-no-changes
dotnet test --solution Portia.slnx -c Release \
  --filter-not-trait Category=BrokerIntegration --filter-not-trait Category=StorageIntegration \
  --filter-not-trait Category=CassieIntegration --filter-not-trait Category=DurabilityIntegration \
  --filter-not-trait Category=FleetQualification
dotnet test --solution example/Account.slnx -c Release --filter-not-trait Category=DockerIntegration
```

## Provider and host tests

Run the group affected by your change. The project names and traits match the
[CI workflow](.github/workflows/ci.yml).

| Trait | Test projects under `test/` | Providers |
| --- | --- | --- |
| `BrokerIntegration` | `Portia.Fitz.Tests`, `Portia.Consumer.Tests`, `Portia.Tests` | Fitz |
| `CassieIntegration` | `Portia.Cassie.Tests` | Cassie and Fitz |
| `StorageIntegration` | `Portia.Storage.Tests`, `Portia.Communications.Tests` | Sqrzl |
| `DurabilityIntegration` | `Portia.Tests`, `Portia.Testing.Tests` | Isolated containers started by the tests |
| `FleetQualification` | `Portia.Tests`, `Portia.Fitz.Tests` | Isolated Fitz, Cassie, and 3-, 6-, or 9-worker containers. The cloud case adds Sqrzl. |

For example, start Fitz, wait for readiness, and run its tests:

```sh
docker compose up -d fitz
curl --fail --silent --show-error --retry 30 --retry-delay 1 --retry-connrefused http://127.0.0.1:4090/readyz
FITZ_TEST_ENDPOINT=ws://127.0.0.1:4090/ws \
  dotnet test --project test/Portia.Fitz.Tests -c Release --filter-trait Category=BrokerIntegration
```

For Cassie, use `docker compose up -d fitz cassie` and wait for
`http://127.0.0.1:8080/readyz` as well. Set `FITZ_TEST_ENDPOINT` as above and
`CASSIE_TEST_CONNECTION_STRING='Host=127.0.0.1;Port=5432;Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable;Timeout=15'`.
Run projects sharing these providers sequentially. Port overrides and Sqrzl credentials are
in [Compose](compose.yaml). Stop the local services with `docker compose down`.

Durability tests use their own persistent volumes and test worker processes to exercise broker
recreation. [Executable qualification](docs/operations.md#executable-qualification)

The durability suite kills a worker before its synchronous checkpoint save and after commit
but before the reply, with and without broker recreation. The filtering tests alternate full
and filtered readers and verify model writes, effects, checkpoints and source evidence.

Run the constrained fleet qualification when changing workload admission, ownership or
recovery. It runs with 3, 6, and 9 workers capped at 0.5 CPU and 512 MB each, keeps
each fleet running for over six minutes, and verifies durable progress after ownership loss. That
test reports the provider image digests. A separate case cold-starts an application with 280
projections, 490 reactors, and 2,197 requests on three such workers. Another stops a worker with
`SIGTERM` while one of its handlers is slow to finish.

```sh
for project in Portia.Tests Portia.Fitz.Tests; do
  dotnet test --project "test/$project" -c Release --filter-trait Category=FleetQualification --output Detailed
done
```

To run them on GitHub instead, start the
[fleet qualification workflow](.github/workflows/fleet-qualification.yml) on your branch. It runs only
when someone starts it, and no merge or release waits for it.

The [pattern-scale qualification](docs/performance-and-scaling.md#qualify-worker-memory) runs
in a manually dispatched GitHub Actions workflow. It requires Docker with
cgroup v2, the Fitz image, and the .NET 11 ASP.NET runtime image. Run from the repository root.

```sh
dotnet build bench/Portia.Benchmarks -c Release
dotnet bench/Portia.Benchmarks/bin/Release/net11.0/Portia.Benchmarks.dll pattern-scale --qualify --probe 30
```

Run the full [Accounts suite](example/README.md#build-and-test) to exercise the
application's behavior with real providers. To verify a changed package boundary, run the
consumer with a fresh local package version so restore cannot reuse an earlier build.

```sh
portia_version="$(dotnet msbuild src/Portia.Abstractions -getProperty:PackageVersion -nologo)-local.$(date -u +%Y%m%d%H%M%S)"
dotnet pack Portia.slnx -c Release --output artifacts/packages -p:PackageVersion="$portia_version"
dotnet test --solution example/Account.slnx -c Release \
  -p:PortiaSmokePackageVersion="$portia_version"
```

## Public API and conventions

Projects under `src/` opt into packaging. For packages with runtime APIs, record new symbols in
`PublicAPI.Unshipped.txt` and move them to `PublicAPI.Shipped.txt` at release. Document public
symbols for the generated XML documentation. Keep [application structure](docs/project-structure.md)
enforcement in analyzers and test their observable diagnostics and code fixes.

In an issue or pull request, describe the application use case, affected contract, and verification.
