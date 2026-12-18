# Alpha.197

- Progress presenter: fixed dimensions; workspace top/bottom and right edge; gallery scrollbar clearance only if no right sidebar.
- Normal GPS/Tags/Info share an adjustable, persisted absolute width; GPS expansion/fullscreen remain separate.
- EXIF date fields are editable directly. Copy/Paste transfers exactly the three EXIF dates, and saving remains explicit and durable. Refreshes of the same photo preserve the draft.
- Existing tag search supports exact quoted tag identities.
- Retire Alpha.196 cache cleanup; ordinary successful preview replacement still retires obsolete fallbacks.
- RAW viewer: reduced IFD dimensions must not limit the actual original. Prefer sufficient native or camera preview; when insufficient, use dynamically linked LibRaw sensor decoding with temporary local output, not the gallery cache or original files. The new bridge is built from pinned upstream source and its source/licenses are included. Regression fixture contains an RGB 160x120 IFD and 800x600 CFA sensor data. Windows acceptance tests must decode through the actual viewer even when the catalog reads 160x120.
- The supplied private NEF and DNG were decoded locally using LibRaw 0.21.4: 4284x2844 and 2916x2178 respectively. No private originals are in the repository. Windows ships 0.22.3 and is verified in the Windows build.
