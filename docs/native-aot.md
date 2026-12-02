# JSON and NativeAOT

Portia generates the JSON metadata for your types at compile time. You write no `JsonSerializerContext`, no
`[JsonSerializable]` list and no registration, and the same metadata serves JIT and NativeAOT builds without
reflection.

```csharp
[Discriminator("shop.orders.place")]
[RequestRoute("shop", "orders", "*", "place")]
public sealed record PlaceOrder(Uuid OrderId, string Customer, Line[] Lines) : IRequest<OrderView>;

[Discriminator("shop.orders.placed")]
public sealed record OrderPlaced([property: JsonRequired] Uuid OrderId, DecimalString Total) : DomainEvent;
```

That is the whole contract. Portia's generator describes it, and everything it reaches, to System.Text.Json.

## What gets metadata

Each assembly that references Portia's analyzers describes:

- every record, record struct and enum it declares;
- every Portia contract: requests, request results, stream items and `[Discriminator]` types;
- every plain class or struct that looks like data, meaning it has a System.Text.Json attribute, or it has a
  public parameterless constructor and a public settable property. Services take constructor dependencies and
  are left alone;
- every type those members reach: nested types, arrays, nullable values, closed generics, the standard
  collections (lists, sets, dictionaries, immutable arrays, the read-only and mutable collection interfaces,
  `IAsyncEnumerable<T>`), converter-backed types with their element types, and types used through
  `JsonSerializer` calls (below).

The metadata registers itself when the assembly loads. A referencing assembly resolves those types from the
declaring assembly instead of generating them again. Contracts from a library that does not run Portia's
generator are described by the assembly that references them.

## System.Text.Json does the work

Portia only supplies `JsonTypeInfo` metadata through System.Text.Json's public metadata API. Reading, writing,
converters, naming policies, required and nullable checks, polymorphism and error messages all come from
System.Text.Json itself. The output is the JSON reflection-based System.Text.Json produces with the same options.

All System.Text.Json attributes work: `[JsonPropertyName]`, `[JsonIgnore]` (every condition), `[JsonRequired]`
and `required`, `[JsonConstructor]`, `[JsonInclude]` (public or not), `[JsonConverter]` on types and members
(including factories and nullable members), `[JsonPolymorphic]`/`[JsonDerivedType]`, `[JsonPropertyOrder]`,
`[JsonNumberHandling]`, `[JsonObjectCreationHandling]`, `[JsonExtensionData]` and
`[JsonUnmappedMemberHandling]`. Nullable annotations and `[AllowNull]`, `[DisallowNull]`, `[MaybeNull]` and
`[NotNull]` are honored, as are constructor parameter defaults, init-only and private setters, fields
(`IncludeFields`) and structs.

## Your own `JsonSerializer` calls

Calls such as `JsonSerializer.Serialize(order)`, `JsonSerializer.Deserialize<Order>(json, options)`,
`element.Deserialize<Order>()`, the stream and `IAsyncEnumerable<T>` overloads, and the
`System.Net.Http.Json` helpers (`GetFromJsonAsync`, `PostAsJsonAsync`, `ReadFromJsonAsync`,
`JsonContent.Create`) are redirected at compile time to the overload that takes generated metadata:

- the serialized type gets metadata even if nothing else reaches it;
- the call keeps its own defaults: `JsonSerializer` uses System.Text.Json's defaults, and the HTTP helpers use
  `JsonSerializerOptions.Web`;
- options you pass keep their settings and converters, and are locked on first use, as System.Text.Json
  locks them;
- the trimming and AOT warnings (IL2026, IL3050) disappear from exactly those calls.

Metadata comes from what the compiler can see. A type declared in another assembly is described from its public
surface (or its internal one, with `InternalsVisibleTo`); internal constructors and `[JsonInclude]` members hidden
from the referencing assembly are invisible to it, exactly as for System.Text.Json's own source generator. Declare
such types in an assembly that references Portia's analyzers, and it describes them completely.

A call whose type is not known at compile time (an open generic `T`, an anonymous type or a runtime `Type`) is
left alone and keeps its warnings.

An API that takes a `JsonTypeInfo<T>` directly gets it from `PortiaJsonMetadata.For<T>()`, with System.Text.Json's
defaults, or `PortiaJsonMetadata.For<T>(options)` for your own options:

```csharp
static readonly KvDirectory<Team, Uuid> Teams = new(
    "teams", PortiaJsonMetadata.For<Team>(), static team => team.Id, static id => [id.ToGuid()]);
```

## Contract options

Portia's own transports (the request bus, events, HTTP and MCP) use Portia's composed options: Web defaults with
`SnakeCaseLower`, adjusted with `ConfigureJson`:

```csharp
services.AddPortia()
    .ConfigureJson(options => options.Converters.Add(new MoneyConverter()));
```

Portia composes the generated metadata with its built-in types and freezes the options. At host startup it
resolves metadata for every registered request, result, event and example; any it cannot resolve (for example a
private nested type) is reported together, sorted by name.

## Performance

Generated code is metadata plus, for each object type, a fast-path writer:

- **Writing** with Portia's contract options, or with System.Text.Json's defaults, uses the generated writer:
  strings, numbers, booleans, `Guid` and dates are written directly, collections are looped inline, and
  everything else is written through its own metadata. It performs and allocates like System.Text.Json's own
  generated fast path. When `ConfigureJson` or your own options differ from those profiles (another naming policy,
  added converters), System.Text.Json writes from the metadata instead, with the same output.
- **Reading** uses System.Text.Json's metadata-driven reader, exactly as System.Text.Json's own source generator
  does; there is no faster read path to generate.
- **Compiling** costs a fraction of System.Text.Json's source generator: the metadata is table-shaped, written
  once per type in the declaring assembly, with no per-context duplication.

## When you still want a context

A `JsonSerializerContext` remains an ordinary System.Text.Json feature, for example for options Portia's
defaults do not express. Calls that pass a context or a `JsonTypeInfo` are never intercepted, and the structure
analyzer accepts contexts in a feature's `Serialization` folder.

When an intercepted call receives a context's own `Options` and the context resolves the requested
type, the call uses that metadata with the original options. A composable context can still supply
nested metadata when Portia resolves the requested type.

## Proof

Portia's runtime packages set `IsAotCompatible=true` and are built with the trim and AOT analyzers. Tests compare
generated metadata with reflection-based System.Text.Json for every supported shape, including byte-identical
output and identical error messages, and run with JSON reflection disabled. CI packs the shipping packages,
publishes an external consumer with `PublishAot=true` for `linux-x64`, and runs the binary. Applications still
prove AOT compatibility of their own dependencies.

See [scope](scope.md).
