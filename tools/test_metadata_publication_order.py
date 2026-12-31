"""Guard the four Alpha.281 publication call sites against lazy source I/O under admission.

The Windows UI methods cannot run in portable-core CI. Check the actual source
order here; the core metadata tests exercise the shared revision/receipt logic.
No simulated NAS timings or production fault-injection hooks are needed.
"""
from pathlib import Path
import re

root = Path(__file__).resolve().parents[1] / "src" / "PCasa.App"
sites = {
    "MainWindow.PortableDerivations.cs": [
        ("var after=new FileInfo(path);", "after"),
        ("var info=new FileInfo(path);", "info"),
        ("var after=new FileInfo(output.LocalPath);", "after"),
    ],
    "MainWindow.FaceRegionWrites.cs": [
        ("var after=new FileInfo(path);", "after"),
    ],
}
for filename, entries in sites.items():
    source = (root / filename).read_text(encoding="utf-8-sig")
    for declaration, variable in entries:
        assert source.count(declaration) == 1, (filename, declaration)
        after = source.split(declaration, 1)[1]
        admission = re.search(r"using\s+var\s+admission\s*=\s*_database\.EnterCatalogWrite\(", after)
        assert admission, (filename, "Missing write admission", declaration)
        before = after[:admission.start()]
        # FileInfo.Length materializes the same cached stat used by size,
        # modification and creation time. Match the existing metadata convention.
        assert re.search(r"\b_\s*=\s*" + variable + r"\.Length\s*;", before), (
            filename, declaration, "FileInfo attributes must be materialized before admission"
        )
print("All four metadata publication snapshots are materialized before catalog admission.")
