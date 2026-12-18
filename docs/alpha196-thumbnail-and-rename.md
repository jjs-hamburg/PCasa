# Alpha.196
- Catalogue and import use a single presentation tier (384 px for the default profile, or the largest tier in a previously configured profile).
- Existing smaller cache rows are retired in a transactional, marked migration, only when the current largest packed preview has a valid local span. No original file is opened for this step.
- If the largest preview is missing, the last local fallback survives. The normal cache builder retires it after a successful current-preview commit. The existing durable cache-maintenance worker reclaims unreferenced pack bytes; no second cleanup service.
- Follow-up: Alpha.197 may remove the version-specific transition after confirming all relevant catalog/restore paths still handle skipped releases safely. Cache completion and ordinary reclaim invariants are not an additional migration.
- Direct folder rename: two slow clicks on the same name, or the existing Rename context action. Text selection, normal clipboard commands, Enter and Escape. Empty, invalid and already present targets are rejected without a rename dialog. Existing durable folder rename preserves catalogue identity. The existing case-only rename restriction is unchanged.
- Readex Pro is inherited from the Alpha.195 typography work.
