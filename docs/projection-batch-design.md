# Projection batch writer

A projector handler receives a batch-scoped write capability through its context. It uses that
capability to obtain a writer for a table declared by its projection store. The runner retains
ownership of commit and disposal. A durable batch commits the model updates and checkpoint
together, along with any required source evidence.

A handler's call site after #568 can take this shape:

```csharp
var rows = context.Batch.Writer(accountBalances);
await rows.PutAsync(accountId, balance, cancellationToken);
```

The table declaration supplies key and value encoding and any value validator. It does not
offer `PutAsync` directly. The writer joins only the exact context batch that issued it, and a
batch rejects a table that belongs to another store, bound tenant, or generation. Read-only snapshot calls
continue to resolve a specific checkpoint identity. Reads through the writer can observe
changes staged in that batch. A saved writer expires at commit, cancellation or disposal.

The existing handler context provides the event and processor identity. It has no batch
capability. The Fitz store's `ActiveBatch` resolves a transaction from private mutable state
while the runner owns `IProjectionBatch`. Adding typed write methods to a store or table in
**000.025** would either use that ambient state or require handlers to obtain a capability
they cannot receive yet. A parameter carrying the checkpoint identity would name the owner but
would not establish which live transaction the writer may use.

Ship the explicit handler batch and typed Fitz KV table together in **000.026**, followed
by the same in-memory batch writer contract. [#568](https://github.com/cntryl/portia/issues/568)
owns context composition and provider conformance. [#567](https://github.com/cntryl/portia/issues/567)
owns typed Fitz rows and [#598](https://github.com/cntryl/portia/issues/598) owns the matching
test store. The prior qualification for unsupported value formats and new rebuild generations
still applies.

Require compile-time rejection of writes through the table declaration alone. Qualify a
mixed batch with staged reads, cancellation before commit, confirmed and unknown commit
responses, stale writer use, wrong-store and wrong-generation writers, and generator and
manual handler paths. Keep checkpoint and event formats through the API migration, except
for the explicitly versioned typed table's values.
