# PCasa development rules

## Mandatory database schema upgrade gate

For every change to a table, column, index, trigger or other persistent schema object:

1. Implement additive/idempotent migration of existing catalogs, not just fresh database creation. Preserve image IDs, metadata, recognized faces, person assignments and durable job identities.
2. Advance the application schema generation in `LocalDatabase.CurrentSchemaKey` and update `HasCurrentSchema` to validate the required new objects (including columns and indexes where relevant). SQLite's schema cookie alone does not detect a new application release.
3. Add a regression test that simulates the previous release's schema and its **matching** ready marker, reopens it using the new initializer, and exercises the affected application operation. Test an incorrectly stamped current database missing a required object as well.
4. Verify repeat initialization is safe and existing data and queued requests survive. Do not solve migration faults by deleting or rebuilding the catalog.
5. Review the migration, fast-path guard, upgrade test and release identity together before publishing. A fresh-catalog test alone is insufficient.

CI enforces this policy through `tools/test_catalog_schema_upgrade.py` in the mandatory portable-core workflow. It executes the actual previous tagged release and the candidate, compares persistent schema definitions and generations, and verifies migration, forged-marker recovery and preserved catalog data. Do not skip the gate or replace the released fixture with a fresh current catalog. Only `.github/workflows/release-windows.yml` may publish an installer, after every mandatory workflow succeeds at the exact candidate revision. A failing schema gate blocks publication.

This rule is required after the recurring missing-table upgrade errors, including Alpha.146 (`face_analysis_request`).

## Mandatory typography and shadow rule

- Never apply drop shadows, bitmap effects or any shadow-bearing ancestor effect to text or icons. This applies to every UI surface, including buttons, toolbars, menus and Scheduler rows.
- Shadows may decorate background or frame visuals only. Render text and icon content separately as unaffected siblings, not descendants of the shadowed visual. Preserve native text rendering and legibility.
- Verify new or modified templates against this rule and keep regression tests for shadow isolation. Do not trade text sharpness for decorative depth.
