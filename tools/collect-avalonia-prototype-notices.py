"""Collect resolved package notices for prototype test artifacts (not release audit)."""
import json
import pathlib
import re
import shutil
import sys
import xml.etree.ElementTree as ET

assets = json.loads(pathlib.Path(sys.argv[1]).read_text(encoding="utf-8-sig"))
destination = pathlib.Path(sys.argv[2])
destination.mkdir(parents=True, exist_ok=True)
roots = [pathlib.Path(p) for p in assets["packageFolders"]]
inventory = []
for key, info in sorted(assets["libraries"].items()):
    if info["type"] != "package":
        continue
    root = next((p / info["path"] for p in roots if (p / info["path"]).is_dir()), None)
    if root is None:
        raise FileNotFoundError(key)
    out = destination / "Packages" / key.replace("/", "-")
    out.mkdir(parents=True, exist_ok=True)
    metadata = next(root.glob("*.nuspec"))
    shutil.copy2(metadata, out / metadata.name)
    xml = ET.parse(metadata)
    license_element = xml.find(".//{*}license")
    files = []
    for path in root.rglob("*"):
        if not path.is_file():
            continue
        if re.match(r"^(license|licence|notice|copying|third[-_ ]?party)", path.name, re.I):
            target = out / path.relative_to(root)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(path, target)
            files.append(str(path.relative_to(root)))
    if license_element is not None and license_element.get("type") == "file":
        path = root / (license_element.text or "")
        if not path.is_file():
            raise FileNotFoundError(f"{key}: {path}")
        target = out / path.relative_to(root)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, target)
    inventory.append({"package": key, "license": license_element.text if license_element is not None else None,
                      "notice_files": files})
(destination / "prototype-nuget-notices.json").write_text(json.dumps(inventory, indent=2), encoding="utf-8")
