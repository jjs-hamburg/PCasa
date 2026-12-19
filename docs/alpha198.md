# Alpha.198

- Folder rename/move: the durable P0 package now includes publication of the committed gallery and folder tree, including restart recovery. Physical directory operations and the exclusion of empty parent folders from the ordinary catalog tree remain unchanged.
- Accepted background file receipts, paths, progress and task controls follow same-owner renames as well as moves; coalesced destination notices preserve their reasons and invalidate old revisions. Live scheduler placements are refreshed from the durable ledger.
- Drive/share-root removal receipts have an exact package scope even when there is no parent path (the null-parent path through background grouping).
- Folder-only drag and drop: time-based edge scrolling accelerates toward the upper and lower boundaries. Ordinary wheel scrolling and image drag scrolling are unchanged.
- Regressions cover root receipt grouping, collision-safe same-owner rebasing and retained holds, and edge acceleration.
- The reported physical re-creation of empty folders was traced by the user to BestSync; no automatic deletion or workaround has been introduced.
