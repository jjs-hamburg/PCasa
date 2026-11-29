"""Configure the native loader for the pinned CI-only OpenVINO wheel."""
import os
import platform
from pathlib import Path
import openvino

libs = Path(openvino.__file__).resolve().parent / "libs"
if not libs.is_dir():
    raise RuntimeError(f"OpenVINO native library directory missing: {libs}")

if platform.system() == "Windows":
    if not (libs / "openvino_c.dll").is_file():
        raise RuntimeError("OpenVINO C ABI DLL missing")
    with open(os.environ["GITHUB_PATH"], "a", encoding="utf-8") as out:
        out.write(f"{libs}\n")
elif platform.system() == "Linux":
    target = libs / "libopenvino_c.so"
    if not target.exists():
        candidates = sorted(libs.glob("libopenvino_c.so.*"))
        if not candidates:
            raise RuntimeError("OpenVINO C ABI shared library missing")
        target.symlink_to(candidates[0].name)
    existing = os.environ.get("LD_LIBRARY_PATH", "")
    with open(os.environ["GITHUB_ENV"], "a", encoding="utf-8") as out:
        out.write(f"LD_LIBRARY_PATH={libs}" + (f":{existing}" if existing else "") + "\n")
else:
    raise RuntimeError("Unsupported CI runtime host")

print(f"OpenVINO C library directory: {libs}")
