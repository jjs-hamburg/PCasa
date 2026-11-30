# OpenVINO 2025.4.0 CPU/IR and Intel Open Model Zoo 2023.0 FP32

Version-specific PCasa redistribution review, November 30, 2026.

The approved payload is precisely the eight unmodified Windows x64 DLLs
and six unmodified Intel FP32 model files listed in the adjacent manifests.
The wheel itself, Python, unrelated frontends, GPU/NPU plugins and development
tools are not redistributed. The source wheel is the pinned PyPI
openvino 2025.4.0 distribution; SHA-256, byte sizes and original notice
hashes are recorded in the manifest. The original OpenVINO Apache-2.0
license and the three original runtime/oneDNN/oneTBB notice files are
installed verbatim under face-runtime/licenses. Model license is under
face-models/LICENSE.txt. All source/notice references remain available offline
in this document. PCasa does not claim ownership of Intel models or binaries.

## Review result and limits

Apache-2.0, BSD, MIT and similar permissive terms in the supplied notices
permit binary distribution with the appropriate attribution and are
compatible with GPLv3. The oneTBB notice also includes GPLv3 with GCC
Runtime Library Exception 3.1 for a libstdc++ exception-propagation
workaround. The tagged OpenVINO Windows x64 dependency recipe specifies
a Visual Studio/MSVC build rather than GCC. There is no identified GPL
incompatibility with PCasa; preserve the complete notice regardless.
The runtime notice mentions RapidJSON's historical JSON-license checker,
which is not part of this CPU/IR DLL payload; the notice explicitly
describes excluding bin/jsonchecker. OpenVINO's pinned source uses
nlohmann/json for its JSON submodule. No source modification is made.
The exact binary-to-every-source mapping is not independently proven.

Each exact model's upstream 2023.0.0 model.yml specifies Apache-2.0 and
the same upstream URL, SHA-384 and size as the PCasa manifest. Intel
copyright (c) 2023 Intel Corporation. The original training datasets
are not all public; the license grant for the published model weights
does not establish the provenance of every training record. No
training datasets are redistributed. No concrete incompatible license
condition has been identified for this exact payload. This is a
documented engineering redistribution assessment, not legal certification
or a guarantee of rights beyond the published licenses.

## Original source and build references

- OpenVINO 2025.4.0: https://github.com/openvinotoolkit/openvino/tree/7a975177ff432c687e5619e8fb22e4bf265e48b7
- Full source checkout with recursive submodules: git clone --recursive --branch 2025.4.0 https://github.com/openvinotoolkit/openvino.git
- Windows dependency selection: https://github.com/openvinotoolkit/openvino/blob/7a975177ff432c687e5619e8fb22e4bf265e48b7/cmake/dependencies.cmake
- Wheel: https://pypi.org/project/openvino/2025.4.0/#files
- oneDNN CPU source submodule: https://github.com/openvinotoolkit/oneDNN/tree/a4ed4a789b6e0869e4f651bbfeff6878e91d388e
- oneTBB Windows recipe specifies oneapi-tbb-2021.2.6-win.zip; upstream source/releases: https://github.com/uxlfoundation/oneTBB/releases (the recipe is not proof of the wheel's exact oneTBB source revision).
- GCC runtime exception: https://gcc.gnu.org/onlinedocs/libstdc++/manual/license.html
- Intel model license: https://github.com/openvinotoolkit/open_model_zoo/blob/2023.0.0/models/intel/LICENSE
- Detector: https://github.com/openvinotoolkit/open_model_zoo/blob/2023.0.0/models/intel/face-detection-retail-0004/model.yml
- Landmarks: https://github.com/openvinotoolkit/open_model_zoo/blob/2023.0.0/models/intel/landmarks-regression-retail-0009/model.yml
- Embedding: https://github.com/openvinotoolkit/open_model_zoo/blob/2023.0.0/models/intel/face-reidentification-retail-0095/model.yml

Any binary, model or license drift requires a new review. The release
audit validates the actual payload; installer tests verify exact bytes
and execute the models from both installed program directories.
