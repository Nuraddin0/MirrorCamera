# Third-Party Notices & License Attributions

MirrorCamera's own source code is licensed under the **MIT License** (see [LICENSE](LICENSE)).
This document lists the third-party libraries referenced by MirrorCamera as well as the **optional third-party AI models** downloaded at runtime by end users.

---

## 1. Third-Party Libraries & Runtime Dependencies

| Component / Package | Version | License | Usage & Attribution Notes |
| --- | --- | --- | --- |
| **OpenCvSharp4** (`OpenCvSharp4`, `OpenCvSharp4.runtime.win`, `OpenCvSharp4.WpfExtensions`) | `4.14.0.20261127` | **Apache-2.0** | .NET wrapper and Windows native OpenCV binaries (OpenCV is licensed under **Apache-2.0**) used for image transforms, video effects, and compositing. |
| **Microsoft.ML.OnnxRuntime.DirectML** | `1.24.4` | **MIT** | ONNX Runtime with DirectML GPU and CPU execution providers (Copyright © Microsoft Corporation). |
| **NAudio** | `2.2.1` | **MIT** | Windows WASAPI / audio capture, playback, and PCM format conversion (Copyright © Mark Heath). |
| **YellowDogMan.RRNoise.NET** | `0.1.9` | **MIT** | .NET bindings for RNNoise neural microphone noise suppression. |
| **RNNoise** *(bundled inside `YellowDogMan.RRNoise.NET`)* | — | **BSD-3-Clause** | Recurrent neural network audio noise suppression library by Jean-Marc Valin / Xiph.Org Foundation. Retain BSD-3-Clause copyright notice when redistributing binaries. |
| **DirectShowLib.Standard** | `2.1.0` | **LGPL-2.1** | .NET DirectShow COM interop library used unmodified via dynamic assembly linking (`DirectShowLib.dll`). Under LGPL-2.1, keep `DirectShowLib.dll` replaceable (avoid static/IL-merging it into proprietary binaries) and include the LGPL-2.1 license text in binary distributions. |
| **CommunityToolkit.Mvvm** | `8.4.0` | **MIT** | MVVM source generators and observable helpers (Copyright © .NET Foundation and Contributors). |
| **Microsoft.Extensions.DependencyInjection** | `8.0.1` | **MIT** | Dependency injection container (Copyright © Microsoft Corporation). |
| **MinGW-w64 / GCC C++ Runtime** *(build toolchain for `MirrorCameraVCam.dll`)* | UCRT64 | **ZPL-2.1 / GPL-3.0 with GCC Runtime Library Exception 3.1** | `MirrorCameraVCam.dll` links `libgcc`/`libstdc++` statically under the **GCC Runtime Library Exception v3.1**, which permits distribution under MIT/proprietary terms without triggering GPL obligations on MirrorCamera's C++ filter code. |

### Test-Only Dependencies (`tests/MirrorCamera.Tests`)

| Package | Version | License |
| --- | --- | --- |
| **xUnit** (`xunit`, `xunit.runner.visualstudio`) | `2.9.2` / `2.8.2` | **Apache-2.0** |
| **Microsoft.NET.Test.Sdk** | `17.11.1` | **MIT** |

---

## 2. Optional Runtime-Downloaded AI Models (IMPORTANT LICENSE NOTICE)

> **Important:** None of the ONNX model weights below are committed to this Git repository or bundled into the MIT CI release ZIP (`MirrorCamera-win-x64.zip`). They are optional third-party files downloaded directly by the end user at runtime into `%LOCALAPPDATA%\MirrorCamera\Models\`.

| Model | File Name | Upstream Source | License | Important Legal Guidance |
| --- | --- | --- | --- | --- |
| **Robust Video Matting (RVM)** | `rvm_mobilenetv3_fp32.onnx` (~14.3 MB) | [PeterL1n/RobustVideoMatting (v1.0.0)](https://github.com/PeterL1n/RobustVideoMatting) | **GPL-3.0** | Strong copyleft license. Fine for personal/open-source end-user download, **NOT** compatible with bundling inside closed-source or proprietary commercial distributions without complying with GPL-3.0 (releasing combined work under GPL-3.0) or obtaining a separate commercial license from the authors. |
| **Ultralytics YOLO11n-seg** | `yolo11n-seg.onnx` (~11.2 MB) | [Ultralytics YOLO11](https://github.com/ultralytics/ultralytics) (ONNX export: `unileon-robotics/YOLO11-ONNX`) | **AGPL-3.0** | Strong network-copyleft license. Commercial or closed-source bundling/redistribution requires full **AGPL-3.0** compliance or a commercial **Ultralytics Enterprise License**. |
| **PP-HumanSeg** *(reference constant only, not auto-downloaded by default)* | `human_segmentation_pphumanseg_2023mar.onnx` (~6.2 MB) | [OpenCV Zoo / PaddleSeg](https://huggingface.co/opencv/human_segmentation_pphumanseg) | **Apache-2.0** | Permissive open-source license suitable for commercial & Store redistribution (with Apache-2.0 attribution). |

### Guidance for Commercial & Microsoft Store Distributions

If you package MirrorCamera into a commercial installer or **Microsoft Store** submission:

1. **Do NOT bundle** `rvm_mobilenetv3_fp32.onnx` (GPL-3.0) or `yolo11n-seg.onnx` (AGPL-3.0) inside a closed-source or non-GPL/AGPL Store package unless you have obtained commercial licenses from the respective copyright holders or release the combined product under GPL-3.0 / AGPL-3.0.
2. For permissive commercial / Store builds, either:
   - Substitute permissively licensed segmentation models (e.g., **Apache-2.0** models such as **PP-HumanSeg** or **MediaPipe Selfie Segmentation**), or
   - Obtain commercial licenses for RVM / Ultralytics YOLO11 before bundling.
3. Preserve **LGPL-2.1** dynamic-linking compliance for `DirectShowLib.Standard` (`DirectShowLib.dll` kept as a separate DLL, not IL-merged) and include **BSD-3-Clause** attribution for RNNoise and **Apache-2.0** attribution for OpenCV/OpenCvSharp4.
