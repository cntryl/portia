# Application work

Start from the business promise, the owner of the decision, and how to verify the outcome.
Use the [developer journey](docs/getting-started.md) to trace the runnable Accounts feature
and the [agent recipes](docs/agent-recipes.md) to add a rule, query, or cross-aggregate workflow.
Explain what commits, what can be replayed, and what the caller sees on failure.

# Aggregate boundaries

When adding an aggregate or extending its history, name the invariant that needs one atomic write,
the stable identity that owns it, and the business lifecycle or rollover that bounds replay. Account
for exact retries, distinct refusals, and child activity. Independently committed actions get their
own identities. Keep a shared invariant with its atomic owner and use authoritative choreography when
other participants are required.

Prove the bound through the command path. Exercise independent operations and replay, then assert
the facts and stream length for each owner. Use [Accounts posting history](example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs)
as a starting point. An open-ended history calls for a boundary review. [Snapshot decision](docs/design-decisions.md#aggregates-stay-bounded-snapshots-are-not-supported)

# Validation authority

Apply the user's validation model in design, implementation, review, tests, and examples. The
full architectural explanation is in [validation authority](docs/validation-authority.md).

- An aggregate guarantees only invariants it can enforce within its atomic consistency boundary.
- Cross-aggregate reads are allowed as advisory validation. They may reject predictable failures
  proactively; a successful read is not a cross-aggregate consistency guarantee.
- When an operation relies on cross-aggregate business assumptions, choreography must subsequently
  obtain authoritative outcomes from the participants, such as a committed inventory reservation
  or reservation rejection.
- A successful advisory check must never eliminate authoritative outcome validation.
- Failed outcome validation must have an explicit business resolution: reject, compensate, or flag
  for intervention. Preserve pending and unknown states until the outcome is resolved.
- Exercise races where an advisory check succeeds and the participant later refuses the operation.
  Verify explicit resolution, replay/idempotency, and that completion requires the authoritative outcome.

An expected business rejection is a domain outcome to record. A failed projector/reactor `Result`
means processing is incomplete and prevents checkpoint advancement; retry or worker failure does
not replace the required business outcome. Projectors build derived data; reactors and commands
perform outcome-validation choreography.

For delivery reviews, apply the settled contracts for
[Fitz queue acceptance](docs/design-decisions.md#fitz-queues-provide-best-effort-delivery-across-crashes)
and [reactor replay](docs/design-decisions.md#reactors-model-effects-not-only-commands).

# Compatibility during refinement

Portia is pre-1.0 and does not require backward compatibility. Do not retain compatibility aliases,
obsolete APIs, old Portia-format readers, or migration-only switches for prior Portia releases.
Reject unsupported formats explicitly. Application event-schema evolution and intentionally supported
provider protocols remain current features. Preserve correctness, authorization, fencing, cancellation,
replay, and recovery guarantees when pruning code. Applications own business deduplication and
send/delivery tracking; Portia owns the general contracts and provider implementations.

# Repository contents

The repository holds the framework, its tests, samples, smoke consumers and benchmarks, all in C#.
Do not add shell, Python, JavaScript or other script files, or side tools such as
repository-maintenance CLIs, editor harnesses or qualification scripts. A check worth keeping is an
xUnit test; anything else does not belong here.

# Tests

- Structure every test as `// Arrange`, `// Act`, `// Assert` sections, in that order.
- Act performs exactly the behavior under test. When an exception is the expected outcome, capture it
  in Act with `Record.Exception`/`Record.ExceptionAsync` and assert its type and details in Assert.
- Work for red→green: write the failing test first and confirm it fails for the expected reason.
