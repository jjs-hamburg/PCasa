# OpenVINO Windows x64 candidate, 2025.4.0

Evidence: [native CI run 46388540689](https://github.com/jjs-hamburg/PCasa/actions/runs/46388540689),
Windows artifact 15361956807, wheel SHA-256 recorded in
`assets/face-models/openvino-win-x64-candidate.json`.

The actual wheel contains Python extensions, numerous model frontends,
CPU/GPU/NPU plugins, import libraries and oneTBB. The candidate contains
only eight native DLLs (CPU, IR, C API, core and oneTBB), 58,020,736 bytes
before compression (the JSON inventory is authoritative), plus the
original four license/notice files. No Python extension, GPU/NPU driver
or other model frontend is part of the candidate.

The upstream wheel LICENSE is Apache-2.0; the runtime notice includes
oneDNN, TBB, OpenCL and other third-party terms. The separate oneDNN and
oneTBB notices contain BSD and other terms. The oneTBB notice specifically
identifies a libstdc++ workaround under GPLv3 with GCC Runtime Library
Exception 3.1, not a general proprietary or research-only restriction.
Retain all four original texts. The exact component-to-binary mapping,
the applicability of the runtime exception, any separate source obligations,
and the three model weights' provenance still need final distribution review.
No unconditional legal clearance is claimed.

Windows CI extracts only the pinned DLL subset from the exact wheel,
without installing the full Python package. Linux keeps its established
native test. Failure means the candidate needs investigation; the normal
installer must not pick up unreviewed files. A successful native test
establishes functional sufficiency on the runner, not legal clearance
or compatibility with every Windows machine.
