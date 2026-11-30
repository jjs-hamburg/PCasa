# OpenVINO Windows x64 evidence, 2025.4.0

**Alpha.86 supersedes the earlier candidate-only and manual-installation
decisions below.** The exact subset is approved for the PCasa build based
on the version-specific [redistribution review](../assets/face-models/REDISTRIBUTION.md).
The single ordinary installer now includes the verified native DLLs,
models, notices and source references. The following sections preserve
the historical evidence and previous Alpha.85 workflow.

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

## Private native loader and distribution evidence

The Windows application now looks for the eight components exclusively in
`face-runtime` next to the executable; no ambient PATH fallback. The six
models remain in `face-models`. SHA-256 verification is deferred until first
inference, as is native initialization. The CI test uses the same loader,
with a separate absolute test directory and no addition to PATH. It logs
individual inference milestones and checks actual module paths. This is
not a distribution approval. The normal public installer remains unchanged.

Reinspection of the original Windows evidence archive (artifact 15361956807)
confirmed these exact notice digests:

| Original wheel notice | Bytes | SHA-256 |
| --- | ---: | --- |
| LICENSE | 11357 | c71d239df91726fc519c6eb72d318ec65820627232b2f796219e87dcf35d0ab4 |
| licensing/onetbb_third-party-programs.txt | 46979 | b10997cc50652ba6ab365e3bc43e13057681cd4a56533b46171529bd249749f3 |
| licensing/onednn_third-party-programs.txt | 28475 | f1b16991dfe8488f3f5f07cccba575c31c91175a9f2c8d9e1569665f86e0b2f6 |
| licensing/runtime-third-party-programs.txt | 98131 | 7a8dce1367db91f163881aac0476e6e565dd47a22601ce58f4dc883c78cdb8e5 |

Open Model Zoo publishes a dedicated Apache-2.0 license in its Intel
models directory (https://github.com/openvinotoolkit/open_model_zoo/blob/master/models/intel/LICENSE).
The exact model manifest for the embedding network identifies the pinned
2023.0 binaries (https://github.com/openvinotoolkit/open_model_zoo/blob/master/models/intel/face-reidentification-retail-0095/model.yml).
The upstream dataset document identifies LFW as **evaluation** data for
that network, not proof of training provenance
(https://github.com/openvinotoolkit/open_model_zoo/blob/master/data/datasets.md).
The oneTBB notice describes the GCC/libstdc++ exception-propagation workaround
under GPLv3 plus GCC runtime exception; it does not demonstrate that the code
is present in the exact Windows DLL. Keep the notice and investigate actual
Windows binary/source mapping before redistribution. No additional inference
runtime packages or external providers are introduced.

## Explicit local installation for the practical test

The next ordinary setup ships only the acquisition script and pinned manifests
under `face-setup`. Close PCasa, right-click `Install-PCasaFaceRuntime.cmd`,
choose Run as administrator, then start PCasa again. The script downloads the
original pinned wheel from PyPI, extracts only eight approved-for-testing DLLs
and the four original notice files, and downloads the six original Intel
model files directly from Intel. It verifies all hashes before replacing any
existing files, retains the Intel model license, and leaves no wheel or staging
copy on successful completion. It does not install Python or change PATH.
Re-running an intact installation is an offline verification/no-op. Ordinary
upgrades preserve the optional directories; uninstall removes them.

Windows native CI uses the same script in the shipped directory layout and
runs it twice before native inference. The public release audit explicitly
rejects bundled native/model payloads. This is local acquisition, not an
assertion of legal clearance for redistribution or of training-data rights.
No automatic download on startup, no new upgrade prompts. The actual user
machine still needs the upcoming release and a real-world inference test.
