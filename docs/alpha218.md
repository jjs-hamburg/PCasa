# Alpha.218

- Gallery property filter: exact whole-file SHA-256 or exact full-resolution
  decoded pixel samples, each for the entire catalog or selected subtree.
- Whole-source hashes are reused from the catalog, except absent hashes are
  read on demand and pending metadata hash verification is not treated as proof.
- Pixel identity is computed on demand from the original stream using WIC,
  without profiles, resizing or previews. Single-frame images only; RAW, PSD,
  videos and unsupported decoders are unverified in pixel mode. Unverified
  entries are counted rather than classified as unique. Orientation metadata
  is not part of the stored pixel samples. No perceptual matching.
- Verified digests live in memory during the application session. The first
  pixel scan can take substantial time and original-source I/O. Subsequent
  scans reuse SHA-256-keyed digests. No database migration or cache files.
- Duplicate results are read-only groups over the existing index and preserve
  catalog image and folder IDs. Manual selection and deletion use the existing
  operations; hidden selections are removed before the projection is used.
  Scanner-driven gallery publication is deferred while this cross-folder
  filter is open; reselecting it or clearing it updates the catalog snapshot.
- Single-image rotation shares the durable gallery rotation recipe and
  original-file guards. It is disabled while editing or comparing.
- Previous/next are stronger vector chevrons at the existing button size.
- Windows smoke coverage checks pixel identity, cross-format and DPI metadata,
  a differing pixel, exact catalog hashes without original reads, multi-copy
  grouping, savings and navigation.
