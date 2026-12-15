# MirrorCamera

A real-time Windows webcam studio and 64-bit virtual camera built with **.NET 8 (WPF)**, **OpenCV**, **ONNX Runtime (DirectML + CPU)**, **NAudio / RNNoise**, and a zero-dependency native **C++17 DirectShow Virtual Camera filter**.

Mirror, blur your background with zero-lag dual-stage on-device AI, remove low-light video grain and microphone background noise, pop out a floating **Screen Cam** overlay for tutorials/recordings, and stream straight into **Zoom**, **Microsoft Teams**, **Google Meet**, **OBS Studio**, and web browsers.

---

## Features

- **64-bit DirectShow Virtual Camera (`MirrorCamera Virtual Camera`)**:
  - Lock-free double-buffered shared memory IPC (`Local\MirrorCamera_VideoShm_v1`) up to **1080p 30 FPS** BGRA32.
  - Native **NV12**, **YUY2**, and bottom-up **RGB24** format negotiation for **Zoom**, **Microsoft Teams**, **OBS Studio**, and Chromium/Edge browsers.
  - Clean Standby Card output when the studio stream is paused.
  - Built-in **1-click registration** — Current User (`HKCU`, zero UAC prompt) or System-Wide (`HKLM`, Admin).
- **Mirror, Flip, Rotate & Digital PTZ**:
  - Instant horizontal mirror flip, vertical flip, 0° / 90° / 180° / 270° rotation, and smooth **1.0×–4.0× digital PTZ** (pan/tilt/zoom).
  - Interactive **Before / After** split comparison preview (kept strictly local to the studio viewport—never leaked to the virtual camera stream).
- **Zero-Lag Dual-Stage AI Background Blur & Portrait Bokeh**:
  - Dedicated asynchronous ONNX worker with a triple-buffered mailbox delivers **0-frame motion lag** at 1080p 30 FPS.
  - Dual-stage segmentation pairs **Robust Video Matting (`rvm_mobilenetv3_fp32.onnx`)** fine hair matting with a **YOLO11n-seg (`yolo11n-seg.onnx`)** semantic COCO person gate to prevent background objects (dark curtains, chairs, coats) from bleeding into the foreground.
  - Hardware-accelerated on **NVIDIA, AMD, and Intel DirectX 12 GPUs** via ONNX Runtime DirectML (auto-ranking discrete GPUs over integrated graphics via DXGI and skipping software WARP for multi-threaded CPU execution), plus an offline OpenCV adaptive portrait fallback.
  - 6 background modes: **Off**, **Blur**, **Portrait Bokeh**, **Dim**, **Solid Color**, and **Custom Image**.
- **AVX2 Low-Light Video Grain Removal & Lighting Studio**:
  - Motion-adaptive temporal + half-resolution chroma-residual video denoiser accelerated with **AVX2 SIMD** (with automatic scalar fallback on non-AVX2 CPUs).
  - Single-pass fused 3-channel LUT studio controls: **Low-Light Boost**, **Brightness**, **Contrast**, **Saturation**, **Warmth**, **Tint**, **Sharpness**, and **Vignette**.
- **AI Microphone Noise Removal (RNNoise + Spectral Wiener)**:
  - Real-time 48 kHz voice cleanup using **RNNoise** (`YellowDogMan.RRNoise.NET`) with automatic **Spectral Wiener** fallback, **80 Hz high-pass rumble filter**, **voice gate & limiter**, makeup gain, virtual audio cable routing, and a **5-second Voice Check** loopback test.
- **Floating On-Screen Camera Overlay (`Screen Cam`)**:
  - Borderless, always-on-top Picture-in-Picture talker camera window for screen recordings, demos, and presentations—draggable, resizable, corner-snapping, shape-selectable, with auto-hiding hover controls and saved layout persistence.
- **Live Header Camera Quality Selector & CPU / GPU Cost Monitor**:
  - Switch webcam resolution and FPS directly from the header while monitoring live **FPS / frame latency (ms)** and lightweight 1 Hz **per-process CPU % and Windows PDH GPU %**.
- **Close-to-System-Tray & Instant Presets**:
  - Closing the window minimizes cleanly to the **Windows System Tray** so your Zoom/Teams virtual camera continues streaming uninterrupted (right-click tray icon → **Quit MirrorCamera** to exit).
  - Includes **6 built-in studio presets** (*Studio Default*, *Zoom / Teams Pro*, *Portrait Bokeh*, *Low-Light Rescue*, *Mirror View*, *Clean Bypass*) plus custom user presets saved with atomic JSON persistence.

---

## Architecture

| Component | Description |
| --- | --- |
| `native/MirrorCameraVCam` | 64-bit C++17 DirectShow source filter (`MirrorCameraVCam.dll`) compiled statically with zero MinGW runtime DLL dependencies, plus COM verification harness (`test_vcam.exe`). |
| `src/MirrorCamera.Core` | Shared contracts, settings models, ONNX asset metadata, and binary-exact 128-byte shared memory header struct. |
| `src/MirrorCamera.VideoEngine` | DirectShow UVC capture (`MJPG` 30 FPS negotiation + headless synthetic camera), AVX2/OpenCV effects processor, and video pipeline orchestrator. |
| `src/MirrorCamera.AiSegmentation` | Dual-stage ONNX Runtime (DirectML → CPU) RVM + YOLO11n-seg async segmentation engine, DXGI GPU selector, SHA-256 model downloader, AVX2 compositor, and offline portrait fallback. |
| `src/MirrorCamera.AudioEngine` | NAudio WASAPI audio routing, RNNoise neural denoiser, Spectral Wiener fallback, 80 Hz biquad HPF, and voice gate/limiter. |
| `src/MirrorCamera.VirtualCam` | Double-buffered shared-memory publisher, HKCU/HKLM `regsvr32` virtual camera installer, and 4-point live diagnostics. |
| `src/MirrorCamera.Infrastructure` | Atomic JSON persistence for app preferences and preset profiles. |
| `src/MirrorCamera.App` | WPF Studio UI (`MainWindow`), floating PiP talker window (`OverlayCameraWindow`), 1 Hz CPU/GPU resource monitor, and Windows system tray host. |
| `tests/MirrorCamera.Tests` | Automated xUnit suite covering core contracts, video effects, AI segmentation, audio DSP, JSON persistence, and DirectShow virtual camera IPC. |

---

## Quick Start & Build from Source

### Prerequisites

- **OS**: Windows 10 or Windows 11 (64-bit / `x64`)
- **.NET SDK**: [.NET 8.0 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- **C++ Compiler (for native virtual camera DLL)**: [MSYS2](https://www.msys2.org/) with the UCRT64 GCC toolchain installed at `C:\msys64\ucrt64\bin`:
  ```bash
  # Run inside MSYS2 UCRT64 terminal
  pacman -S --needed mingw-w64-ucrt-x86_64-gcc mingw-w64-ucrt-x86_64-binutils
  ```

> **Source-only repository:** Compiled native binaries (`artifacts/native/MirrorCameraVCam.dll`, `test_vcam.exe`) and optional AI models (`artifacts/models/*.onnx`) are excluded from Git. Build the native DLL once with `build_vcam.ps1`; optional AI models download on demand on first AI blur use (cached in `%LOCALAPPDATA%\MirrorCamera\Models\`).

### 1. Build & Verify the Native Virtual Camera DLL

Open **PowerShell** in the repository root:

```powershell
.\native\MirrorCameraVCam\build_vcam.ps1 -BuildTests
```

This compiles `artifacts\native\MirrorCameraVCam.dll` and `artifacts\native\test_vcam.exe`, and verifies via `objdump` that the DLL has zero non-system MinGW runtime DLL dependencies.

Run the native COM / DirectShow verification harness:

```powershell
.\artifacts\native\test_vcam.exe
```

### 2. Build the .NET 8 Solution

```powershell
dotnet restore MirrorCamera.sln -r win-x64
dotnet build MirrorCamera.sln -c Release -p:Platform=x64 --no-restore
```

### 3. Run MirrorCamera

```powershell
dotnet run --project src\MirrorCamera.App\MirrorCamera.App.csproj -c Release -p:Platform=x64
```

### 4. Run Automated Tests

```powershell
# Note: AiSegmentationTests expects artifacts\models\rvm_mobilenetv3_fp32.onnx to exist locally
# (or run non-AI tests with --filter "FullyQualifiedName!~AiSegmentationTests")
dotnet test tests\MirrorCamera.Tests\MirrorCamera.Tests.csproj -c Release -p:Platform=x64 --no-build
```

### Optional AI Models (Runtime Download)

When you enable AI Background Blur and download the optional AI models inside the app, MirrorCamera downloads and SHA-256 verifies:

1. **Robust Video Matting (`rvm_mobilenetv3_fp32.onnx`, ~14.3 MB)** — from [RobustVideoMatting v1.0.0](https://github.com/PeterL1n/RobustVideoMatting/releases/download/v1.0.0/rvm_mobilenetv3_fp32.onnx) (SHA-256: `88D4531297118F595BF2FD60F6F566AEC2E559393802D1F436C380F0CBBD2828`)
2. **YOLO11n-seg Semantic Person Gate (`yolo11n-seg.onnx`, ~11.2 MB)** — from [unileon-robotics/YOLO11-ONNX](https://huggingface.co/unileon-robotics/YOLO11-ONNX/resolve/main/yolo11n-seg.onnx) (SHA-256: `F2616A376C3999DFECAD4E1E4488C7A2729EDF1C74081E74FDC9BDFF4A1D6547`)

Models are cached in `%LOCALAPPDATA%\MirrorCamera\Models\`. Without downloaded models, MirrorCamera remains fully functional and uses an offline adaptive portrait fallback segmenter. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for the licenses of these optional third-party models (**GPL-3.0** and **AGPL-3.0**).

---

## Zoom, Microsoft Teams & OBS Setup

1. Launch **MirrorCamera** and pick your physical webcam in the header bar.
2. Open the **Virtual Cam** tab and click:
   - **Enable Virtual Camera** — registers for the Current User (`HKCU`) with **no Administrator prompt**, or
   - **Enable for All Users** — registers System-Wide (`HKLM`, Admin) for elevated or multi-user apps.
3. Ensure the **Virtual Cam Live** pill in the header is **ON**.
4. In **Zoom**, **Microsoft Teams**, **Google Meet**, or **OBS Studio**, open **Camera / Video Settings** and select **`MirrorCamera Virtual Camera`**.
   - If your conferencing app was already open before registering, reopen its Camera Settings or restart it so Windows refreshes the DirectShow camera list.

### Manual `regsvr32` Commands (Optional)

```powershell
# Current User (no admin required)
regsvr32 /s /n /i:user "$env:LOCALAPPDATA\MirrorCamera\VirtualCam\MirrorCameraVCam.dll"

# System-Wide (run PowerShell as Administrator)
regsvr32 /s "$env:LOCALAPPDATA\MirrorCamera\VirtualCam\MirrorCameraVCam.dll"

# Unregister
regsvr32 /s /u /n /i:user "$env:LOCALAPPDATA\MirrorCamera\VirtualCam\MirrorCameraVCam.dll"
regsvr32 /s /u "$env:LOCALAPPDATA\MirrorCamera\VirtualCam\MirrorCameraVCam.dll"
```

---

## Publishing, Licensing & Third-Party Notices

- **Microsoft Store Publishing Roadmap**: See [docs/MICROSOFT_STORE.md](docs/MICROSOFT_STORE.md) for Win32 `.exe`/`.msi` vs. MSIX/`MFCreateVirtualCamera` trade-offs, cross-CPU/GPU hardware compatibility, Authenticode signing, and Store certification requirements.
- **Third-Party Libraries & AI Model Licenses**: See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for full license attributions (including important copyleft notices for optional runtime-downloaded AI models).
- **Project License**: MirrorCamera source code is licensed under the **MIT License** — see [LICENSE](LICENSE).
