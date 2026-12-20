; Initial layout analyzer release

### New Rules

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
 PORTIA211 | PortiaStructure | Warning | Command handlers must implement their operation or remove its surface.
 PORTIA213 | PortiaStructure | Warning  | Application projects use Common, Core, Api, or Worker roles
 PORTIA215 | PortiaStructure | Warning | A host calls the hosting extensions of every Core layer it references.
 PORTIA216 | PortiaStructure | Warning | A feature belongs to one Core project; layers do not split a feature.
 PORTIA217 | PortiaStructure | Warning | Shared Host setup owns application port bindings and projector identities.
