# Audit of analyzers that infer intent

These rules examine source patterns and known framework APIs. They can help review a
boundary, and their absence does not prove purity, authority, or correct failure handling.
The scope recommendations apply after the optional layout package is available.

| Rule | What it observes | A permitted pattern it can flag | An unintended pattern it can miss | Decision |
| --- | --- | --- | --- | --- |
| PORTIA100 | A projector constructor takes a known effect-capable Portia, HTTP, mail, Stripe, database, or provider type. An interface that is itself the projection port is exempt. | A constructor takes a concrete client exclusively for a local read or accepts an unused or non-effectful substitute. | A custom wrapper, static service access or indirect method hides the actual effect dependency. | Keep as a warning about the declared capability. Keep the known list finite and use business review for actual purity. |
| PORTIA104 | A request handler implementation takes a bare or unfiltered `System.Exception` catch and directly returns a recognized failed `Result` from that catch. | A catch rethrows unrecognized errors in a conditional statement before its direct return of a failure. | A narrow exception type used to disguise unknown outcomes, a broad filter, or a helper hides the same loss of failure information. | Remove. Keep typed transient translation and unknown-commit handling documented at their authoritative boundaries. |
| PORTIA105 | A request guard takes a known Portia effect API, including dispatch, aggregate and event writes, or projection-store contracts. | The object implements more than the narrowed capability the guard uses. | An application port, static call or provider client mutates state outside the recognized interfaces. | Keep the warning for declared Portia effect capabilities. Keep the documentation explicit about its finite scope. |
| PORTIA106 | A request authorizer takes the same known Portia effect capability. | An implementation receives a combined interface and uses only its read surface. | An indirect state change through a provider or application port is unrecognized. | Keep the same narrow warning. It must not be interpreted as proof that an authorization policy is otherwise sound. |
| PORTIA108 | A registered `On<TEvent>` lambda or recognized method contains a throw or call returning `Result`. The rule does not analyze arbitrary call trees. | A replay handler rejects invalid historical data, or a pure parser uses a typed result inside event application. | An indirectly called void method makes a business decision or raises a failure. | Make informational. Explain the difference between historical data validation and a new business decision. |
| PORTIA211 | In a configured application project, a handler for a contract in `Commands` has a throw expression or one throw statement of static type `NotImplementedException`. | A deliberately unsupported operation is represented by a placeholder behind composition that does not expose it in production. | The same placeholder calls a throwing helper or returns a faulted task. | Move into the optional layout analyzer as a convention about application completeness. |
| PORTIA212 | In Core, a query handler for a contract in `Queries` or a reactor reaches known aggregate reader/executor APIs through statically bound calls in the same compilation. | A reactor performs an advisory read or rechecks a committed authoritative outcome while keeping downstream validation and authorization. | A dependency passes through an external assembly, an unresolvable dispatch, or an application port. | Make informational and describe the actual API reachability. Keep direct effects and replay authority in architecture review. |

No rule-specific pragma, severity override, or `NoWarn` was found for these seven IDs
in the checked-in Accounts sample, smoke projects or test fixtures. Analyzer tests contain
deliberate positive and negative fixtures, which were inspected separately from suppressions.
The source audit and fixtures supply examples of the limits above. They do not provide a
production false-positive rate. A repository without a suppression can still have unreported
effects or a warning that its authors have tolerated.

Track the changes in [#643](https://github.com/cntryl/portia/issues/643) for PORTIA104,
[#644](https://github.com/cntryl/portia/issues/644) for PORTIA211, and
[#645](https://github.com/cntryl/portia/issues/645) for PORTIA108 and PORTIA212.

Keep diagnostic IDs stable when changing severity or moving a rule. Retire the removed ID
without reusing it. Qualify each change with narrow positive and negative cases and packed
core-only and opt-in consumers. Scope the analyzer change to build guidance. The underlying
failure, authorization, and validation authority contracts still govern application behavior.
