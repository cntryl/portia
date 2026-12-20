# Contract attributes

Portia compiles standard .NET model annotations into metadata shared by request execution, OpenAPI,
and MCP. Model projects need standard .NET and Portia abstractions; they do not need ASP.NET Core,
Microsoft.OpenApi, or the MCP SDK to describe their requests.

```csharp
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Cntryl.Portia;

[Description("Creates a catalog item.")]
[DisplayName("Create catalog item")]
public sealed record CreateItem(
    [Required, StringLength(120), Display(Name = "Item name")]
    string? Name,
    [Range(1, 100)] int Quantity = 1) : IRequest<Item>;
```

Matching constructor-parameter annotations describe and validate the corresponding member. A positional
record can use this syntax without repeating the same facts in property attributes and endpoint
configuration. Ordinary property and field annotations are supported too.

The planned split between serializer facts and application validation is recorded in
[JSON contract ownership](json-contract-ownership.md). The reference below describes the
current released attributes and host capabilities.

## Value validation and presence

`[Required]` validates an existing value. It rejects null and, by default, empty or whitespace-only
strings. `AllowEmptyStrings = true` permits empty and whitespace strings. It accepts non-null value
types, including integer zero and boolean false.

`[JsonRequired]` requires a JSON property to appear. An explicit null satisfies presence; nullability
and value rules determine whether that value is legal. Use `property:` when placing this JSON attribute
on a positional record property:

```csharp
using System.Text.Json.Serialization;

public sealed record UpdateItem(
    [property: JsonRequired] string? Note,
    [Required] string? Name = "Untitled") : IRequest;
```

Here JSON must contain `note`, which may be null. Omitting `name` supplies a valid constructor default;
providing null or whitespace for it fails value validation. JSON presence is separate from query/form
binding. See [System.Text.Json required properties](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/required-properties).

Authorization runs first. Standard value validation then runs before request behaviors, guards, and
handlers, including local dispatch, queued worker dispatch, streams, and acceptance preflight.
A failed rule produces a non-transient `Validation` outcome. A stream fails with
`RequestGuardException` before producing an item. These structural checks do not replace aggregate
invariants or authoritative participant outcomes; see [validation authority](validation-authority.md).

Every contract carries generated JSON metadata; no request needs a serializer root or context.

## Conditional input requirements

Use `RequiredWhen` on a readable constructor-bound nullable input whose omitted value is null.
The selector is a separate constructor-bound string with no default. The match is ordinal.

```csharp
public sealed record ScheduleJob(
    string Mode,
    [RequiredWhen(nameof(ScheduleJob.Mode), "scheduled")] DateTimeOffset? SendAt = null)
    : IRequest;
```

A scheduled job must supply `SendAt`. For strings, the requirement also rejects empty and
whitespace-only values. Other selector values leave the property optional. HTTP keeps both members
in the generated JSON body. The generated input schema uses each member's effective JSON name in
`if` and `then`.

## Supported facts

| Annotation | Meaning |
| --- | --- |
| `Description`, literal `Display.Description` | Shared type/member description |
| Literal `Display.Name`, `DisplayName` | Friendly title |
| `Obsolete` | Deprecation marker and explanation |
| `Required` | Non-null/non-empty value validation |
| `Range` with numeric bounds | BCL range validation, including exclusive bounds |
| `MinLength`, `MaxLength`, `StringLength` | String or supported collection length validation |
| `RegularExpression` | Whole-value .NET regex validation; null/empty remain valid without another rule |
| `EmailAddress`, `Url` | BCL value validation and informative schema formats |
| `DefaultValue` with a literal value | Documentation default; it does not initialize the member |
| Constructor defaults and known literal initializers | Effective defaults used when documenting omission |
| `JsonIgnore` conditions and live serializer access | Separate JSON input/output projections |

A known `DefaultValue` that contradicts the constructor default is rejected. A default rejected by
value validation is not advertised as an accepted schema default. Invalid declarations and rules
without accessible generated value access fail configuration or compilation; rules are never
silently skipped.

Validation traverses generated model paths, collection elements, and dictionary values, including
interface-typed collections. Recursive references are visited once. Traversal observes cancellation
and limits depth, graph size, and collected errors. It does not enumerate or inspect members through
reflection.

`ReadOnly` and `Editable` are UI hints. They do not grant or remove permission to write a value.
JSON direction follows the serializer's actual access and ignore/population configuration.

## Portable schemas

Some .NET rules have no exactly equivalent portable JSON Schema keyword:

- .NET string length counts UTF-16 code units; JSON Schema counts Unicode characters. Portia emits
  conservative Unicode lower bounds and uses the standard `maxLength` for the upper bound. Exact
  UTF-16 lower-bound metadata is retained as `x-utf16-minLength` where Unicode code points cannot
  express the .NET rule without rejecting valid astral characters. The upper bound is intentionally
  permissive: `maxLength` never rejects a value .NET accepts, but a string with astral characters
  can pass it and still exceed the UTF-16 limit, so the server rejects it. No exact-maximum
  extension is published; the server remains the authority for the upper bound.
- Integer `Range` bounds use BCL integer conversion. Prefer `[Range(1D, 10D)]` for fractional values.
  Conversion details are retained in `x-range` only when standard numeric bounds cannot describe
  the accepted values faithfully. Numeric bounds use `minimum`, `maximum`, `exclusiveMinimum`,
  and `exclusiveMaximum` directly otherwise. Double conversion can also lose decimal or large
  64-bit integer precision, and `float` uses a shorter JSON representation than its converted
  double value. These cases retain the exact range extension without stronger literal bounds.
- Portable regex patterns preserve whole-value matching and the BCL's optional empty value. Other
.NET patterns remain in `x-dotnet-pattern`, without a misleading ECMA-262 pattern.
- The non-whitespace part of the default `Required` string rule uses the standard `pattern`
keyword. Formats remain informative; runtime validation enforces the BCL rule.

See [JSON Schema string validation](https://json-schema.org/draft/2020-12/json-schema-validation#section-6.3)
and [.NET Range implementation](https://source.dot.net/System.ComponentModel.Annotations/System/ComponentModel/DataAnnotations/RangeAttribute.cs.html).

Type-converter overloads such as `Range(Type, string, string)` and `DefaultValue(Type, string)`, and
resource-backed validation messages, require explicit typed application validation instead of
reflection-dependent conversion. `PORTIA031` reports these declarations on Portia contracts.
Literal `ErrorMessage` is supported. Resource-backed display text remains application-owned.

## Exact decimal strings

Declare a `DecimalString` when a decimal must travel without binary floating-point conversion.
JSON carries a quoted base-ten decimal. Route and query values use the same invariant parser.
The syntax permits a leading minus, an integer, and an optional decimal point followed by digits.
The value must fit in `decimal` exactly. Exponents, grouping, leading integer zeros, and values
that would round are rejected. The scalar exposes its `decimal Value` to the application.

```csharp
public sealed record SetRate(
    [DecimalStringRange("0", "1", MinimumIsExclusive = true)] DecimalString Rate)
    : IRequest;

public sealed record SetDepositLimits(
    [DecimalStringRange("0", MinimumIsExclusive = true)] DecimalString OpeningDeposit,
    [DecimalStringRange(maximum: "100.25")] DecimalString Adjustment)
    : IRequest;
```

Supply at least one bound. Bounds are inclusive by default. OpenAPI and MCP publish the string
pattern and the supplied bounds with their exclusivity flags in `x-range`. Monetary units,
arithmetic, and rounding belong to the application.

To move a bound into application policy, keep the property typed as `DecimalString` and compare
its `Value` in a typed request guard. For an optional bound, keep the nullable property and its
null default. Describe the bound and whether it is inclusive on the property with `Description`
so the OpenAPI and MCP descriptions share the same wording. The string schema represents the
wire syntax. The application guard enforces the exact numeric bound after authorization.
The [Accounts balance directory](../example/src/Acme.Accounts.Core/Features/Accounts/Execution/ListAccountBalancesGuard.cs)
uses this approach for its optional nonnegative filter.

## Typed examples

Register a non-null typed value once in host composition. Portia serializes it with the configured
JSON naming, converters, and input/output access rules. Named examples are shared with HTTP media
examples; their values populate JSON Schema `examples` for OpenAPI and MCP.

```csharp
builder.Services.AddPortia()
    .AddExample("standard", new Item("Example", 1), use: PortiaContractUse.Output);

app.MapPortiaPost<CreateItem, Item>("/items", c => c
    .RequestExample("create", new CreateItem("Example", 1))
    .ResponseExample(200, "standard", new Item("Endpoint example", 1))
    .ResponseHeader<string>(200, "ETag", "Current version token."))
    .WithName("createItem").WithTags("Items")
    .WithSummary("Create an item").WithDescription("Creates an **active** item.");
```

Choose `Input`, `Output`, or `Both` when serializer direction differs. Duplicate names are rejected
within the same type and direction. Values rejected by compiled annotations fail document/tool
creation with the example's name and validation details. HTTP request examples project route and
query values into parameter examples and include only body-bound members in the JSON body.
Enum parameter examples follow the advertised numeric or compatible string representation rather than
forcing CLR names into numeric schemas. JSON aliases that the default scalar parser cannot read need
an explicit HTTP binder/schema contract. Endpoint examples override a shared name locally. Response examples and headers must refer to an
emitted status and content type; their declarations do not emit a header or change the response.
Host code must implement that response behavior. Input examples use generated member binding or
the explicitly declared `Accepts<T>` body of a custom binder.

## HTTP document and security

HTTP-specific configuration belongs in the host, using standard ASP.NET endpoint metadata and
Microsoft.OpenApi objects. Model projects remain independent of both.

```csharp
builder.Services.AddPortia().AddHttp(options =>
{
    options.OpenApi.ConfigureDocument = document =>
    {
        document.Info.Title = "Items API";
        document.Info.Version = "1.0.0";
        document.Info.Description = "Item operations.";
        document.Servers = [new() { Url = "https://api.example.com" }];
    };
    options.OpenApi.SecuritySchemes["Bearer"] = new()
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer"
    };
    options.OpenApi.SecurityPolicy("catalog-reader", "Bearer");
});

app.MapPortiaGet<ListItems, Item[]>("/items")
    .RequireAuthorization("catalog-reader");
```

The document version identifies the application's API. `ConfigureDocument` can also set contact,
license, terms of service, and external documentation.
`WithName` controls the operation ID; duplicates fail document generation. Component names retain
readable type names and a structural identity independent of description/title/example edits. Input
and output contracts have distinct identities, so shared shapes retain their own directional examples.

Security mappings document credentials; they never install authentication or change authorization.
Named policies require explicit `SecurityPolicy` mappings. Standard default/fallback policies use
their actual authentication schemes or the application's default authenticate scheme when they
explicitly require an authenticated user. Custom assertions do not imply credentials: use
`SecurityDefault` or `SecurityFallback` for custom default/fallback policies, or name the policy and
use `SecurityPolicy`. These advanced methods take the same OR/AND dictionaries, including an
explicitly empty dictionary when anonymous callers are permitted. Scheme names
must have a security definition. `AllowAnonymous` suppresses ASP.NET policy documentation only;
`SecurityFor<TRequest>` documents an independently enforced Portia authorizer and still applies.
Portia permission names are never converted into OAuth scopes. Scopes must be supplied explicitly
and belong to OAuth2 or OpenID Connect definitions. Resource checks and business outcomes remain
runtime responsibilities.

Advanced `SecurityPolicy` / `SecurityFor` overloads accept dictionaries: schemes within one
dictionary are ANDed, while separate dictionaries are OR alternatives. ASP.NET combines selected
authentication handlers and evaluates policy requirements against the merged principal; selecting
two handlers does not require both credentials. For combined plain authenticated-user policies,
map each policy's selected handlers as scope-free alternatives and Portia documents the combined
handler alternatives. For composed custom requirements or scoped mappings, consolidate authorization
into one named composite policy and use `SecurityPolicy` to describe its complete credential contract.
Ambiguous combinations fail document generation. An independently enforced `SecurityFor<TRequest>`
mapping is combined with ASP.NET credentials using AND. An explicitly empty dictionary represents
an anonymous alternative. OpenAPI cannot infer arbitrary policy assertions.

Output requiredness is conservative when a custom `ShouldSerialize` predicate can omit a property.
The serializer remains authoritative for conditional omission.

## Typed PUT body cases

Map one operation when several typed updates share a PUT route. Each case declares its permission
on its request type and uses the ordinary request authorizers and handler.

```csharp
[RequiresPermission("assets:rename")]
public sealed record RenameAsset(Uuid AssetId, string Name) : IRequest;

[RequiresPermission("assets:archive")]
public sealed record ArchiveAsset(Uuid AssetId) : IRequest;

// In the HTTP host:
app.MapPortiaPutByBody("/assets/{asset_id}", "updateAsset", "mode")
    .Case<RenameAsset>("rename")
    .Case<ArchiveAsset>("archive")
    .RequireAuthorization("asset-editor");
```

Describe a shared credential scheme with the existing security configuration. OpenAPI references
each case schema in `oneOf` and publishes its generated static permission as
`x-authorization.permission` when `IncludeRequestAuthorization` is enabled. The selector value is
required on the wire. Its value is compared ordinally.
A typed map such as `MapPortiaPutByBody<AssetUpdate>` requires every case to return `AssetUpdate`.
Use an ordinary map for a single request contract.
