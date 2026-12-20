# JSON contract ownership

Use System.Text.Json's source-generated `JsonTypeInfo` as the wire contract. Keep Portia's
generated request dispatch, standard annotation validation and schema annotations. They
describe authorization, typed request shape, and runtime validation that the serializer
does not own. Use the actual configured serializer metadata for JSON member names,
direction and requiredness. A converter that presents an opaque shape can supply explicit
schema information.

Choose metadata mode in an application-declared `JsonSerializerContext`. One context can
root the request, results, events, and persisted read-model values that share its
configuration. Keep separate contexts where storage and ingress deliberately have different
wire formats. Do not rely on a separate generator's ordinary output being visible to the
SDK generator during the same compilation. Qualify any future stable compiler capability
for supplying roots before replacing explicit declarations.
[System.Text.Json source generation](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/source-generation)
· [Roslyn incremental generator inputs](https://github.com/dotnet/roslyn/blob/main/docs/features/incremental-generators.cookbook.md)

## Differential qualification

| Input exercised on SDK 11.0.101 | Portia vs. standard serializer | Evidence |
| --- | --- | --- |
| The smoke assembly's annotated string payload, explicitly supplied number, omitted default and empty request | Equivalent read and write results between Portia and an explicit SDK source-generated context | [Smoke JSON parity tests](../test/Portia.Consumer.Tests/Serialization/SmokeJsonParityTests.cs) |
| Required properties and constructor defaults, ignored and renamed properties, polymorphism, extension data, populated collections, custom converters, private included members and configured public fields | Matching read, write and rejection behavior against reflection on the existing parity matrix | [Generated JSON metadata tests](../test/Portia.Consumer.Tests/Serialization/PortiaJsonMetadataGeneratorTests.cs) |
| A private `[JsonInclude]` property and a public read-only witness | Reflection, Portia generation and SDK source generation all read the included property on this SDK | A standalone SDK probe read `{"secret":"supplied"}` and every resolver wrote that value for the witness. |
| A private one-parameter constructor annotated with `[JsonConstructor]` and a competing public default constructor | Reflection and SDK source generation used the annotated constructor. Portia used the public default constructor. | A standalone SDK probe read `{"name":"supplied"}`. Both standard resolvers wrote `{"name":"supplied"}`; Portia wrote `{"name":"fallback"}`. [Portia constructor selection](../src/Portia.Generators/Json/JsonShapeReader.cs) |

The matching cases are evidence for adopting the SDK's resolver. The constructor case shows
that switching can change a deployed wire outcome. Qualify native metadata against reference
and packed consumers, including SDK versions in the supported matrix, inherited members,
accessors, constructor binding, defaults, converter direction, and serialized event
envelopes. Where an existing accepted input changes meaning, document the application
migration and require an explicit contract version transition.

Remove the redundant Portia JSON contract compiler once the native metadata path covers the
supported generated and AOT paths. This is a **001.000** breaking migration. Applications
declare their roots where Portia formerly discovered them. Persisted models can share those
declarations where appropriate. Generated descriptors and schema validation still need
explicit compile-time or configured metadata for facts without a standard JSON equivalent.
Qualify source-generated metadata availability at startup and reject a missing root or
unsupported schema clearly. Preserve the warning-free packed NativeAOT qualification.

## Contract annotations

| Mechanism | Observed use and cost to the application | Decision |
| --- | --- | --- |
| Standard DataAnnotations plus serializer attributes | Used by Accounts, annotated smoke contracts and consumer tests. Standard annotations give the application one declaration for validation and schema. | Keep shared metadata and use the configured serializer for JSON-specific facts. Preserve distinct value and presence semantics. |
| `RequiredWhen` | Documented with the scheduled input example and tested in consumer cases. The sample and smoke application sources contain no usage. An application can use a typed request case, a validation rule, or a guard and supply matching schema. | Retire the Portia-specific validation attribute after migrating its examples. Retain support for a truthful schema when the rule is application-owned. |
| `DecimalStringRange` | Documented and tested for exact inclusive and exclusive decimal bounds. The sample and smoke application sources contain no usage. An application can express numeric policy in a value type or typed validator. | Retire the range attribute. Keep the exact `DecimalString` scalar and invariant parser. Preserve exact string representation and describe application-owned bounds without requiring a floating-point approximation. |
| Typed examples | Used by packed HTTP and MCP consumers. An application could produce spec-only examples, which need separate maintenance when converters or naming change. | Keep typed registration and use the same serializer metadata for the example and the live operation. |
| Typed PUT body cases | Used by the native HTTP smoke consumer. Manual dispatch on a selector would require the same authorization and per-case schema coordination. | Keep explicit host composition and per-case bus authorization. Publish each case's schema from the actual configured request contract. |
| Portable schema extensions | Current tests cover BCL range conversion, .NET regex differences and UTF-16 lengths. An application could add descriptions, but simple portable limits can overstate or understate acceptance. | Keep truthful standard schema facets and bounded extensions where needed to represent the retained validation rules. |

The scope removals change contract declarations and the generated descriptions in **001.000**.
Migrate examples and smoke and test consumers in the same change. Inventory external uses
before removal. Ensure validation still runs through local and transported requests and that
a deprecated rule cannot silently disappear from the application's effective validation.
