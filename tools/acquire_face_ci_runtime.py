"""Acquire the same CI-only wheel, preserving its exact license evidence.

This is NOT the release payload or an approval baseline. Do not distribute
the wheel or its libraries in PCasa until each native component is reviewed.
"""
import csv
import hashlib
from pathlib import Path
import subprocess
import sys
import zipfile

root = Path("face-runtime-evidence")
root.mkdir(exist_ok=True)
downloads = root / "download"
downloads.mkdir(exist_ok=True)
subprocess.run([sys.executable, "-m", "pip", "download", "--disable-pip-version-check",
                "--only-binary=:all:", "--no-deps", "--dest", str(downloads),
                "openvino==2025.4.0"], check=True)
wheels = list(downloads.glob("*.whl"))
if len(wheels) != 1:
    raise RuntimeError("Expected exactly one OpenVINO wheel")
wheel = wheels[0]
with wheel.open("rb") as stream:
    digest = hashlib.file_digest(stream, "sha256").hexdigest()
(root / "wheel-sha256.txt").write_text(f"{digest}  {wheel.name}\n", encoding="utf-8")
with zipfile.ZipFile(wheel) as archive, (root / "wheel-files.csv").open(
        "w", encoding="utf-8", newline="") as inventory:
    writer = csv.writer(inventory)
    writer.writerow(["path", "size", "sha256", "native", "notice"])
    notices = 0
    for entry in archive.infolist():
        if entry.is_dir():
            continue
        name = entry.filename
        lower = name.lower()
        basename = Path(lower).name
        native = (basename.endswith((".dll", ".pyd", ".dylib", ".so", ".lib", ".exe"))
                  or ".so." in basename)
        notice = (any(x in basename for x in ("license", "licence", "notice", "copying", "copyright"))
                  or "/licenses/" in lower or basename in ("metadata", "wheel"))
        with archive.open(entry) as stream:
            checksum = hashlib.file_digest(stream, "sha256").hexdigest()
        writer.writerow([name, entry.file_size, checksum, native, notice])
        if notice:
            dest = root / "notices" / name
            if not dest.resolve().is_relative_to((root / "notices").resolve()):
                raise RuntimeError("Invalid wheel notice path")
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_bytes(archive.read(entry))
            notices += 1
    if not notices:
        raise RuntimeError("Wheel notices missing")
if sys.platform == "win32":
    # Test only the hash-locked native subset. Do not install the full wheel
    # on Windows: an accidental dependency on an omitted DLL must fail.
    import json
    import os
    baseline = json.loads(Path("assets/face-models/openvino-win-x64-candidate.json").read_text(encoding="utf-8"))
    if wheel.name != baseline["wheel"] or digest != baseline["sha256"]:
        raise RuntimeError("OpenVINO wheel differs from reviewed evidence")
    destination = Path(os.environ["RUNNER_TEMP"]) / "pcasa-face-runtime"
    destination.mkdir()
    with zipfile.ZipFile(wheel) as archive:
        for item in baseline["files"]:
            data = archive.read("openvino/libs/" + item["name"])
            if len(data) != item["size"] or hashlib.sha256(data).hexdigest() != item["sha256"]:
                raise RuntimeError("Native component mismatch: " + item["name"])
            (destination / item["name"]).write_bytes(data)
        licenses = destination / "licenses"
        for name in baseline["notices"]:
            data = archive.read("openvino-2025.4.0.dist-info/licenses/" + name)
            target = licenses / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
    with open(os.environ["GITHUB_PATH"], "a", encoding="utf-8") as out:
        out.write(str(destination) + "\n")
    with open(os.environ["GITHUB_ENV"], "a", encoding="utf-8") as out:
        out.write("PCASA_FACE_RUNTIME_TEST_DIR=" + str(destination) + "\n")
    print("Testing CPU/IR native subset:", ", ".join(item["name"] for item in baseline["files"]))
else:
    subprocess.run([sys.executable, "-m", "pip", "install", "--disable-pip-version-check",
                    str(wheel.resolve())], check=True)
# Evidence only: do not upload the runtime binaries as project artifacts.
wheel.unlink()
downloads.rmdir()
