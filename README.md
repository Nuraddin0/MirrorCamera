# MirrorCamera

A real-time Windows webcam studio and 64-bit virtual camera built with **.NET 8 (WPF)**, **OpenCV**, **ONNX Runtime**, **NAudio / RRNoise**, and a zero-dependency native **C++17 DirectShow Virtual Camera filter**.

Mirror, blur your background with on-device AI, clean up low-light video grain and microphone background noise, frame your shot with digital PTZ, and stream straight into **Zoom**, **Microsoft Teams**, **Google Meet**, **OBS Studio**, and web browsers.

---

## Features

- **Real-Time Mirror & Orientation**: Instant horizontal mirror flip (with optional vertical flip) so your camera feed looks natural and consistent across conferencing apps.
- **AI Background Blur & Replacement**: On-device portrait matting powered by **Robust Video Matting (`rvm_mobilenetv3_fp32.onnx`)** with temporal consistency, automatic SHA-256 verified first-run model download, and an adaptive offline portrait fallback segmenter.
- **Low-Light Video Denoise & Image Tuning**: Real-time temporal/spatial low-light denoising plus brightness, contrast, exposure, saturation, and warmth controls.
- **AI Microphone Noise Removal**: Real-time recurrent neural network noise suppression (`YellowDogMan.RRNoise.NET` + `NAudio`) to remove keyboard clicks, fan hum, and ambient room noise.
- **Digital PTZ (Pan / Tilt / Zoom)**: Smooth digital zoom and pan/tilt framing without touching your physical camera.
- **Instant Presets**: Save and recall custom video, AI blur, PTZ, and lighting profiles with atomic JSON persistence.
- **System Tray Integration**: Minimize to the Windows system tray to keep the virtual camera running quietly in the background during meetings.
- **64-bit DirectShow Virtual Camera (`MirrorCamera Virtual Camera`)**:
  - Lock-free double-buffered shared memory IPC (`Local\MirrorCamera_VideoShm_v1`) up to 1080p BGRA32.
  - Native NV12, YUY2, and bottom-up RGB24 output negotiation for **Zoom**, **Microsoft Teams**, **OBS**, and Chromium/Edge browsers.
  - Clean Standby Card output when the studio stream is paused.
  - Built-in **1-click registration** (Current User `HKCU` with zero UAC prompt, or System-Wide `HKLM` with Admin) plus a **4-point live diagnostics panel**.

---

## Architecture

| Component | Description |
| --- | --- |
| `native/MirrorCameraVCam` | 64-bit C++17 DirectShow source filter (`MirrorCameraVCam.dll`) compiled statically with zero MinGW runtime DLL dependencies, plus COM test harness (`test_vcam.exe`). |
| `src/MirrorCamera.Core` | Shared contracts, models, settings schemas, ONNX model constants, and binary-exact 128-byte shared memory header struct. |
| `src/MirrorCamera.VideoEngine` | DirectShow webcam capture, OpenCV effects pipeline (mirror, low-light denoise, PTZ, color controls), and pipeline orchestration. |
| `src/MirrorCamera.AiSegmentation` | ONNX Runtime RVM temporal matting engine, SHA-256 model auto-downloader/locator, background compositor, and offline fallback segmenter. |
| `src/MirrorCamera.AudioEngine` | NAudio WASAPI/Wave audio capture & RRNoise AI microphone noise suppression. |
| `src/MirrorCamera.VirtualCam` | Shared-memory frame publisher, HKCU/HKLM `regsvr32` virtual camera installer, and live 4-point diagnostics. |
| `src/MirrorCamera.Infrastructure` | Atomic JSON persistence for app settings and user presets. |
| `src/MirrorCamera.App` | WPF desktop studio UI, preview viewport, controls, presets, diagnostics, and system tray host. |
| `tests/MirrorCamera.Tests` | Automated xUnit test suite covering core contracts, video engine, AI segmentation, audio, infrastructure, and virtual camera IPC. |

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

> **Note on source-only repository:** Compiled native binaries (`artifacts/native/MirrorCameraVCam.dll`, `test_vcam.exe`) and the ~14.3 MB ONNX matting model (`artifacts/models/rvm_mobilenetv3_fp32.onnx`) are excluded from Git. Build the DLL once with `build_vcam.ps1`, and the AI model will auto-download on first use (cached in `%LOCALAPPDATA%\MirrorCamera\Models\`).

### 1. Build & Verify the Native Virtual Camera DLL

Open **PowerShell** in the repository root:

```powershell
.\native\MirrorCameraVCam\build_vcam.ps1 -BuildTests
```

This compiles `artifacts\native\MirrorCameraVCam.dll` and `artifacts\native\test_vcam.exe`, and verifies via `objdump` that the DLL has zero non-system MinGW runtime dependencies.

Run the native COM / DirectShow verification harness:

```powershell
.\artifacts\native\test_vcam.exe
```

### 2. Build & Test the .NET 8 Solution

```powershell
dotnet restore MirrorCamera.sln -r win-x64
dotnet build MirrorCamera.sln -c Release -p:Platform=x64 --no-restore
dotnet test tests\MirrorCamera.Tests\MirrorCamera.Tests.csproj -c Release -p:Platform=x64 --no-build
```

### 3. Run MirrorCamera

```powershell
dotnet run --project src\MirrorCamera.App\MirrorCamera.App.csproj -c Release -p:Platform=x64
```

### Optional: Pre-stage the AI Segmentation ONNX Model

When AI Background Blur is enabled for the first time, MirrorCamera automatically downloads `rvm_mobilenetv3_fp32.onnx` (~14.3 MB) from the official [RobustVideoMatting v1.0.0 release](https://github.com/PeterL1n/RobustVideoMatting/releases/download/v1.0.0/rvm_mobilenetv3_fp32.onnx), verifies its SHA-256 hash (`88D4531297118F595BF2FD60F6F566AEC2E559393802D1F436C380F0CBBD2828`), and caches it under `%LOCALAPPDATA%\MirrorCamera\Models\`.

For offline environments, place `rvm_mobilenetv3_fp32.onnx` into `artifacts\models\` before building (or directly into `%LOCALAPPDATA%\MirrorCamera\Models\`).

---

## Zoom, Microsoft Teams & OBS Setup

1. Launch **MirrorCamera** and select your physical webcam.
2. Open the **Virtual Camera** controls in MirrorCamera and click either:
   - **Register (Current User — No Admin)** — registers via `HKCU` without a UAC prompt (recommended for quick personal setup), or
   - **Register System-Wide (Admin)** — registers via `HKLM` so elevated, sandboxed, and multi-user apps can all discover the camera.
3. Toggle **Virtual Camera Output** **ON**.
4. Open **Zoom**, **Microsoft Teams**, **Google Meet**, or **OBS Studio**, go to **Settings → Video / Camera**, and select **`MirrorCamera Virtual Camera`**.
   - If Zoom or Teams was already open before registration, close and reopen its Camera Settings (or restart the conferencing app) to refresh the DirectShow device list.
5. Use the in-app **Diagnostics** check at any time to confirm the native DLL, DirectShow enumeration, shared memory stream, and active client reader count.

### Manual Registration Commands (Optional)

If you prefer registering or unregistering from the command line:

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

## Publishing & Microsoft Store Roadmap

See [docs/MICROSOFT_STORE.md](docs/MICROSOFT_STORE.md) for the full 2025/2026 Microsoft Store publishing analysis, including:

- **Win32 `.exe` / `.msi` Store submission** (Inno Setup / WiX + Authenticode signing + silent switches) so `MirrorCameraVCam.dll` registers cleanly into `HKLM` without MSIX registry virtualization.
- **MSIX + Windows 11 `IMFVirtualCamera` (`MFCreateVirtualCamera`)** migration path for native Store hosting and free Microsoft signing.
- Mandatory Store certification checklist (Privacy Policy URL, webcam/mic disclosures, IARC age rating, Store assets, and certification pitfalls).

---

## License

This project is licensed under the **MIT License** — see [LICENSE](LICENSE) for details.
