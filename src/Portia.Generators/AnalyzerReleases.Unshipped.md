; Unshipped analyzer release
;
; Rules are listed in ID order. The 0xx band reports contracts the compiler must enforce for a
; build to be sound; the 1xx band reports general design warnings and the 2xx band reports
; opt-in application structure warnings.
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
; PORTIA207 and PORTIA214 recognize request components selected in AddRequestFeature.

### New Rules

 Rule ID   | Category | Severity | Notes
-----------|----------|----------|------
 PORTIA112 | Portia | Warning | Projectors, reactors and request handlers depend on application port interfaces, not concrete projection store classes.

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
 PORTIA033 | Portia | Error | Request actor policies are validated in application composition.

### Removed Rules

 Rule ID   | Category | Severity | Notes
-----------|----------|----------|------
 PORTIA200 | PortiaStructure | Warning  | Application files declare one type
 PORTIA201 | PortiaStructure | Warning  | Application filenames identify their type, using OfT for generics
 PORTIA202 | PortiaStructure | Warning  | Application namespaces follow folders
 PORTIA203 | PortiaStructure | Warning  | Common and Core use closed feature roles with supported shared Core folders, feature Events, and nested role areas
 PORTIA204 | PortiaStructure | Warning  | Components belong in their feature role folders; Api/Worker contain composition, and each entity in Aggregates/Entities has exactly one same-feature aggregate owner
 PORTIA205 | PortiaStructure | Warning  | Each request handler handles one command or query
 PORTIA206 | PortiaStructure | Warning  | Application projects respect application and infrastructure dependency boundaries; Api and Worker do not reference each other
 PORTIA207 | PortiaStructure | Warning  | Core component registrations belong in one feature registration file
 PORTIA209 | PortiaStructure | Warning  | Common contracts do not declare executable behavior
 PORTIA211 | PortiaStructure | Warning  | The command-stub convention moved to the optional layout analyzer.
 PORTIA213 | PortiaStructure | Warning  | Application projects use Common, Core, Api, or Worker roles
 PORTIA215 | PortiaStructure | Warning | A host calls the hosting extensions of every Core layer it references.
 PORTIA216 | PortiaStructure | Warning | A feature belongs to one Core project; layers do not split a feature.


### Changed Rules

 Rule ID   | New Category | New Severity | Old Category | Old Severity | Notes
-----------|--------------|--------------|--------------|--------------|------
 PORTIA108 | Portia | Info | Portia | Warning | Reports throws and Result calls in replay handler bodies.
 PORTIA210 | PortiaContracts | Warning | PortiaStructure | Warning | The discriminator stays in the core analyzer.
 PORTIA212 | PortiaRequests | Info | PortiaStructure | Warning | Reports statically reachable aggregate access in query and reactor handlers.
 PORTIA214 | PortiaRequests | Warning | PortiaStructure | Warning | Registration stays in the core analyzer.
