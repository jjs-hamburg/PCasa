# Alpha.195 typography

- Replace the shared Segoe UI Light family with application-embedded Readex Pro. Default normal weight is 400; the 600 and 700 instances retain existing semibold and bold emphasis. Segoe UI remains a glyph fallback. WPF controls, folder tree and directly drawn gallery share the family. Explicit symbol families, native Windows title bars/dialogs and the embedded web map retain their existing typography.
- The Alpha.194 largest-thumbnail presentation experiment is unchanged. No cache files, settings schema, tier profile, size constants or loading paths are modified.
- WPF smoke tests require the bundled regular, semibold and bold faces to resolve, and verify real controls and explicit symbol-font preservation.
