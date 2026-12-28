; Unshipped analyzer release
;
; Rules are listed in ID order. The 0xx band reports contracts the compiler must enforce for a
; build to be sound; the 1xx band reports general design warnings and the 2xx band reports
; opt-in application structure diagnostics.
;
; Retired IDs, never to be reused: PORTIA001, PORTIA002, PORTIA003, PORTIA004, PORTIA005, PORTIA006,
; PORTIA007, PORTIA008, PORTIA009, PORTIA010, PORTIA014, PORTIA017, PORTIA025, PORTIA030, PORTIA032,
; PORTIA103, PORTIA104, PORTIA107, PORTIA109, PORTIA110, PORTIA111, PORTIA208. Reusing one would make an old suppression in a consumer's code
; silently apply to an unrelated rule.
;
; 0.24.1 behavior changes preserve the category and severity of the existing rules.
; PORTIA204 accepts Core policies and codecs in their role folders and follows aggregate helper chains.
; PORTIA209 scopes exemptions to nested Common values, event catalogs, and designated JSON types.
; PORTIA210 permits existing wire discriminators when a contract moves features.
; PORTIA212 traces hydration from the actual query or reactor entry point.
; PORTIA018 checks request group membership. PORTIA207 and PORTIA214 recognize feature-owned group activation.

### New Rules

 Rule ID   | Category | Severity | Notes
-----------|----------|----------|------
 PORTIA112 | Portia | Warning | Projectors, reactors and request handlers depend on application port interfaces, not concrete projection store classes.
 PORTIA217 | PortiaStructure | Warning | Shared Host setup owns application port bindings and projector identities.
 PORTIA218 | PortiaStructure | Error | A command execution path reaches multiple aggregate saves.
 PORTIA219 | PortiaStructure | Warning | A Core feature requests a commit on another feature's aggregate.
 PORTIA220 | PortiaStructure | Warning | A Core feature appends directly or a unary handler opens raw event replay.
 PORTIA221 | PortiaStructure | Warning | A unary command handler dispatches another command through the request bus.
 PORTIA222 | PortiaStructure | Warning | Core feature code ignores an awaited command or aggregate execution result.
 PORTIA223 | PortiaStructure | Error | A command can reach the same aggregate save again in a loop.
 PORTIA224 | PortiaStructure | Warning | A command can save twice on one path if a conditional save succeeds.
 PORTIA225 | PortiaStructure | Warning | A loop can repeat a successful conditional save in one command.

### Removed Rules

 Rule ID   | Category | Severity | Notes
-----------|----------|----------|------
 PORTIA002 | Portia | Error | Projectors are typed handlers and no longer subclass a Portia base, so they need not be partial.
 PORTIA005 | Portia | Error | Reactors are typed handlers and no longer subclass a Portia base, so they need not be partial.
 PORTIA017 | Portia | Error | Batch handlers no longer require a batch processor base; any projector or reactor may implement them.
 PORTIA104 | Portia | Warning | Catch syntax cannot establish whether a request failure is expected or its commit outcome is known.
 PORTIA109 | Portia | Disabled | Command names cannot establish a shared lifecycle or ordering requirement.
 PORTIA110 | Portia | Disabled | Reactors may use gateways to own external delivery.
 PORTIA111 | Portia | Disabled | Reactors may invoke application code and own direct effects.
