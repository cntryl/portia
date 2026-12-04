; Unshipped analyzer release
;
; Rules are listed in ID order. The 0xx band reports contracts the compiler must enforce for a
; build to be sound; the 1xx band reports general design warnings and the 2xx band reports
; opt-in application structure warnings.
;
; Retired IDs, never to be reused: PORTIA001, PORTIA003, PORTIA004, PORTIA006, PORTIA007,
; PORTIA008, PORTIA009, PORTIA010, PORTIA014, PORTIA025, PORTIA030, PORTIA032, PORTIA103, PORTIA107, PORTIA208. Reusing one would make an old suppression in a
; consumer's code silently apply to an unrelated rule.

### New Rules

 Rule ID   | Category | Severity | Notes
-----------|----------|----------|------
 PORTIA034 | Portia | Error | Read-only request handlers cannot hold write dependencies.
 PORTIA035 | Portia | Error | GET mappings require a read-only request or an explicit side-effect allowance.
 PORTIA215 | PortiaStructure | Warning | A host calls the hosting extensions of every Core layer it references.
 PORTIA216 | PortiaStructure | Warning | A feature belongs to one Core project; layers do not split a feature.

### Removed Rules

 Rule ID   | Category | Severity | Notes
-----------|----------|----------|------
 PORTIA025 | Portia | Error | Portia generates JSON metadata for every contract; no context registration exists to check.
 PORTIA030 | Portia | Error | Portia JSON contexts no longer exist; applications need no context declarations.
 PORTIA107 | Portia | Warning | Request scenarios were replaced by direct application dispatch.
