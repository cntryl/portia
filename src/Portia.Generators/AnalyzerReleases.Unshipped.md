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
 PORTIA112 | Portia | Warning | Projectors, reactors and request handlers depend on application port interfaces, not concrete projection store classes.
