# Evolve stored events

An event's discriminator identifies a committed business fact. Keep its logical name stable
across CLR renames and moves. Add a new logical name when the business fact changes. Increase
the schema version when older payloads need a transformation to fit the new contract.

For example, `widgets.widget_named` version 1 stores `name`. Version 2 stores the same business
fact with `display_name`. The serializer can read both CLR types if both are registered, or it
can upcast the version 1 payload to version 2 when only the new type is registered.

## Read historical payloads

Use [`IJsonDomainEventUpcaster`](../src/Portia.Core/Events/IJsonDomainEventUpcaster.cs) to move
one logical event name from `FromVersion` to the next version. Transform the business payload
and preserve fields you still need. Portia keeps the event's metadata and stream position.

```csharp
using System.Text.Json.Nodes;
using Cntryl.Portia;

public sealed class WidgetNamedV1ToV2 : IJsonDomainEventUpcaster
{
    public string EventName => "widgets.widget_named";
    public int FromVersion => 1;

    public JsonObject Upcast(JsonObject payload)
    {
        payload["display_name"] = payload["name"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Version 1 requires a widget name.");
        payload.Remove("name");
        return payload;
    }
}
```

Register the upcaster with `services.AddSingleton<IJsonDomainEventUpcaster, WidgetNamedV1ToV2>()`.
Give each retained schema either a registered CLR type or a complete upcaster chain to one.
Portia validates upcaster
registrations when it constructs the serializer. An exact registration takes precedence over an
upcaster for the same version. Keep a read path for every retained historical version and exercise
it using stored bytes from that version. [Schema evolution tests](../test/Portia.Tests/Events/EventSchemaEvolutionTests.cs)

Rebuild a projection when the derived schema or calculation changes and the original events still
carry the facts it needs. Use a new domain event to correct a recorded business decision. A JSON
upcaster can translate the evidence already present in a payload. [Projection rebuilds](projection-rebuild-design.md)

## Deploy readers before writers

1. Deploy code that can read and apply both versions while commands still emit version 1. If this
   release registers both CLR types, test both types in aggregate replay, projection handlers, and
   any reactors that consume the fact.
2. Verify that all API, MCP, worker, and replay hosts that read the affected streams have the new
   reader. Test a mixed-version deployment while the writer still emits version 1. Use this check
   as a deployment gate before enabling version 2 writes in a later release.
3. Switch commands to emit version 2. Verify that the upgraded readers replay streams containing
   both versions. Once a version 2 event has committed, roll back only to a release that can read
   version 2.

For `widgets.widget_named`, the first release registers the CLR records for `name` and
`display_name` and applies either to the same widget state. The command still raises the version 1
record, so hosts from the preceding release can continue to read the new writes. The next release
raises the version 2 record. A worker from the first release can now resume from its checkpoint
and apply either version.

If a unary request encounters a version above an event's highest registered version, the request
bus returns transient `Unavailable`. Reconcile any steps the application already committed and
reuse the original operation identity when retrying on a host with the required reader. An
unknown event name, invalid envelope, or missing reader for a historical version still fails
explicitly. [Command replay across versions](../test/Portia.Tests/Requests/EventSchemaDispatchTests.cs)

## Deploy queued request readers before publishers

Deploy workers that accept the new request schema before publishing it. Keep earlier contracts
readable for the lifetime of queued or scheduled requests already in flight.

An older worker that receives a recognized request name at a newer version releases the original
delivery for a compatible worker. It bypasses Portia's terminal-attempt callback at that point,
before dispatch. A configured positive retry delay applies. With the default or immediate retry
setting, Fitz uses the reservation-duration delay or lets the reservation expire on a broker
without delayed NACK support. The original request ID, broker retry policy, and expiry still apply.
After decoding, a compatible worker validates the actor, authorizes execution, and applies normal
handler failure policy using the transport's actual attempt count when available.
[Queue retry and crash recovery](fitz.md#queue-retry-limits)
