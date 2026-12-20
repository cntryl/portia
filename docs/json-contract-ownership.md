# JSON contract ownership

Portia generates System.Text.Json metadata for supported application contracts. Standard
request, result, and event registrations use that metadata without requiring the application
to declare a `JsonSerializerContext`. Application-owned contexts and converters remain
available for shapes or configuration the application controls.

Keep generated request dispatch, standard validation annotations, and truthful schema
facets. Use the configured serializer metadata for JSON member names, direction, and
requiredness. A converter with an opaque wire shape can supply explicit schema information.

## Differential qualification

| Input exercised on SDK 11.0.101 | Portia vs. standard serializer | Evidence |
| --- | --- | --- |
| The smoke assembly's annotated string payload, explicitly supplied number, omitted default and empty request | Equivalent read and write results between Portia and an explicit SDK source-generated context | [Smoke JSON parity tests](../test/Portia.Consumer.Tests/Serialization/SmokeJsonParityTests.cs) |
| Required properties and constructor defaults, ignored and renamed properties, polymorphism, extension data, populated collections, custom converters, private included members and configured public fields | Matching read, write and rejection behavior against reflection on the existing parity matrix | [Generated JSON metadata tests](../test/Portia.Consumer.Tests/Serialization/PortiaJsonMetadataGeneratorTests.cs) |
| A private `[JsonInclude]` property and a public read-only witness | Reflection, Portia generation and SDK source generation all read the included property on this SDK | A standalone SDK probe read `{"secret":"supplied"}` and every resolver wrote that value for the witness. |
| A private one-parameter constructor annotated with `[JsonConstructor]` and a competing public default constructor | Reflection and SDK source generation used the annotated constructor. Portia used the public default constructor. | A standalone SDK probe read `{"name":"supplied"}`. Both standard resolvers wrote `{"name":"supplied"}`; Portia wrote `{"name":"fallback"}`. [Portia constructor selection](../src/Portia.Generators/Json/JsonShapeReader.cs) |

Use this parity matrix to verify changes to Portia's metadata generator across source and
packed NativeAOT consumers. The private-constructor case shows that changing constructor
selection can alter a deployed wire outcome. Preserve application-owned contract version
transitions wherever a previously accepted input changes meaning.

## Contract annotations

| Mechanism | Observed use and cost to the application | Decision |
| --- | --- | --- |
| Standard DataAnnotations plus serializer attributes | Used by Accounts, annotated smoke contracts and consumer tests. Standard annotations give the application one declaration for validation and schema. | Keep shared metadata and use the configured serializer for JSON-specific facts. Preserve distinct value and presence semantics. |
| `RequiredWhen` | Documented with the scheduled input example and tested in consumer cases. The sample and smoke application sources contain no usage. An application can use a typed request case, a validation rule, or a guard and supply matching schema. | Keep the attribute so one declaration can enforce input presence and describe it in the schema. |
| `DecimalStringRange` | Documented and tested for exact inclusive and exclusive decimal bounds. The sample and smoke application sources contain no usage. An application can express numeric policy in a value type or typed validator. | Keep the range attribute, exact scalar, and invariant parser. Represent bounds without a floating-point approximation. |
| Typed examples | Used by packed HTTP and MCP consumers. An application could produce spec-only examples, which need separate maintenance when converters or naming change. | Keep typed registration and use the same serializer metadata for the example and the live operation. |
| Typed PUT body cases | Used by the native HTTP smoke consumer. Manual dispatch on a selector would require the same authorization and per-case schema coordination. | Keep explicit host composition and per-case bus authorization. Publish each case's schema from the actual configured request contract. |
| Portable schema extensions | Current tests cover BCL range conversion, .NET regex differences and UTF-16 lengths. An application could add descriptions, but simple portable limits can overstate or understate acceptance. | Keep truthful standard schema facets and bounded extensions where needed to represent the retained validation rules. |
