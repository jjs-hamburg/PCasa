# Alpha.200

- Viewer previous/next controls are centered over the photo workspace (clamped to available toolbar space). Existing comparison controls remain left-aligned.
- Gallery: retain and reuse drawing groups for unchanged rows; page-ready notifications repaint only when a rendered row's bitmap identities change. Identical scroll offsets do not invalidate the surface. Directional prefetch adapts to viewport page count; eviction prefers nonvisible pages. Actual catalog/layout/selection changes still repaint as necessary. Existing 512 MiB decoded cache limit retained.
- External editors: checkbox selection from the catalog's actual still/video formats; existing RAW/PSD capability flags and unchanged legacy filters preserved. Apply saves without closing; cancel discards subsequent unsaved edits only.
- Windows Start menu: support Shell IDList and single virtual .lnk payloads, resolve only existing executable targets; no execution or file move. Windows items without a filesystem executable target are not configurable.
- Regression coverage added for row reuse, real Shell PIDL and virtual shortcut, format selection/Apply, navigation positioning. Windows build/tests run through the existing release workflow; not executable locally.
