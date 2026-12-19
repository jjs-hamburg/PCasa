# Alpha.199

- External program configuration: hatched drop area for one executable or a Windows shortcut. Only the executable path is applied; nothing is launched or moved. Existing path entry and Browse remain available.
- Explicit external Save Copy: ordinary single and batch results use `-Kopie`, `-Kopie-2`, etc. with the actual output extension, without a name-conflict prompt. Existing files are not overwritten. RAW development and panorama output policies remain unchanged.
- Regression coverage: executable and real Windows shortcut, invalid targets, empty/selected configuration, explicit copy with format conversion and occupied names, durable gallery publication.
- Windows build and smoke tests: release workflow; not run locally.
