# Publishing MirrorCamera to the Microsoft Store (2025–2026 Guide)

This document details the technical requirements, packaging trade-offs, hardware compatibility, AI model licensing considerations, code-signing options, and certification checklist for publishing **MirrorCamera** (a .NET 8 WPF desktop app with a native 64-bit DirectShow Virtual Camera filter) to the **Microsoft Store**.

---

## Executive Summary & Recommended Path

| Packaging Track | DirectShow `MirrorCameraVCam.dll` Works in Zoom/Teams? | Windows 10 + 11 Support | Code Signing Requirement | Store CDN Hosting | Recommended Stage |
| --- | --- | --- | --- | --- | --- |
| **Path A: Traditional Win32 (`.exe` / `.msi`)** | **Yes — immediately** (clean `HKLM` COM registration, zero registry virtualization) | Windows 10 & Windows 11 (`x64`) | Developer-supplied Authenticode certificate (Microsoft Trusted Root CA) | Developer-hosted immutable HTTPS URL (e.g., GitHub Releases) | **Recommended Now (v1.0)** |
| **Path B: MSIX Packaged App** | **No** for legacy DirectShow `regsvr32` (blocked by MSIX registry virtualization); requires migrating to Windows 11 `MFCreateVirtualCamera` / `IMFVirtualCamera` | Windows 11 (Build 22000+) only for native virtual camera | **Free** (Microsoft re-signs MSIX packages automatically) | **Free** (Microsoft Store CDN) | **Future Milestone (v2.0)** |

**Recommendation:** Ship **v1.0** via **Path A (Win32 `.exe` via Inno Setup or `.msi` via WiX)** so our verified 64-bit DirectShow filter (`MirrorCameraVCam.dll`) registers directly into `HKLM` and works immediately across **Zoom**, **Microsoft Teams**, **OBS Studio**, and browsers on both Windows 10 and Windows 11. Plan **Path B (MSIX + `IMFVirtualCamera`)** as a v2.0 Windows 11-native upgrade if you want free Microsoft Store hosting/signing and zero third-party code-signing costs.

---

## 1. Microsoft Partner Center Developer Account & Fees (2025–2026)

- **Individual Developer Account Fee:** **$0 (Free)**. Microsoft eliminated the legacy one-time individual registration fee for publishing apps to the Microsoft Store.
- **Sign-up Portal:** Register at [storedeveloper.microsoft.com](https://storedeveloper.microsoft.com) (Microsoft Partner Center).
- **Identity Verification:** Uses government-issued photo ID + live selfie verification instead of a credit-card micro-charge.
- **Account Scope:** Individual accounts are intended for independent developers and personal/hobbyist releases. If distributing under a registered legal entity, enroll as a **Company** account.

---

## 2. Path A: Traditional Win32 (`.exe` / `.msi`) Store Submission

Microsoft Store supports submitting traditional Win32 installers (`.exe` built with **Inno Setup** or `.msi` built with **WiX Toolset**). Because Win32 Store apps install outside the MSIX AppContainer, **no registry virtualization occurs**: the installer can place `MirrorCameraVCam.dll` in `C:\Program Files\MirrorCamera\` and invoke `regsvr32 /s` into `HKLM\Software\Classes\CLSID\...` so every 64-bit conferencing app discovers **MirrorCamera Virtual Camera** immediately.

### Mandatory Technical Requirements

1. **Direct, Static, Versioned HTTPS Download URL**
   - Partner Center does not host raw `.exe`/`.msi` binaries on Microsoft's CDN; you supply a direct HTTPS URL (for example, an immutable GitHub Releases asset URL such as `https://github.com/<owner>/MirrorCamera/releases/download/v1.0.0/MirrorCamera-Setup-1.0.0-x64.exe`).
   - **Never overwrite** the binary behind a submitted URL. Every update must publish a new versioned file and URL in Partner Center.
2. **Standalone Offline Installer Only**
   - Web/stub downloader executables that fetch the app payload during installation are **rejected**.
   - Publish **self-contained `win-x64`** (`--self-contained true`) so Store certification VMs and end users never fail due to a missing `.NET 8 Desktop Runtime`, and include `MirrorCameraVCam.dll`.
3. **Silent / Unattended Installation Switches (Zero Wizard UI)**
   - Store-driven installs must **not** display any interactive setup wizard, progress dialog, or "Finish" screen. A standard Windows UAC elevation prompt is permitted.
   - Configure the installer parameters in Partner Center:
     - **Inno Setup (`.exe`)**:
       ```cmd
       /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
       ```
     - **WiX / Windows Installer (`.msi`)**:
       ```cmd
       /qn /norestart
       ```
   - On uninstall, run `regsvr32 /s /u "{app}\MirrorCameraVCam.dll"` so no orphaned DirectShow device entry remains in Zoom/Teams.
4. **Version Management**
   - Ensure the installer writes accurate `DisplayName`, `DisplayVersion`, `Publisher`, and `UninstallString` values under `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\...` matching the version declared in Partner Center.
5. **Authenticode Code Signing (Mandatory for Installer AND All PE Files)**
   - Unlike MSIX, **you must sign the installer AND every embedded PE binary** (`MirrorCamera.exe`, `MirrorCameraVCam.dll`, and all managed `.dll` binaries) using a certificate chaining up to the **Microsoft Trusted Root Program**.
   - **Self-signed certificates are strictly rejected.**

### Code Signing Options & Regional Considerations (2025–2026)

| Signing Provider | Cost | Eligibility & Key Notes |
| --- | --- | --- |
| **Azure Artifact Signing** *(formerly Azure Trusted Signing)* | **$9.99/month** Basic tier (up to 5,000 signatures/mo; $0.005/extra). Premium: $99.99/mo (100k/mo). | Cloud-managed short-lived Public Trust certs, native `SignTool.exe` & GitHub Actions integration, no physical USB token. **Important geographic restriction:** Individual developer Public Trust identity validation (via Microsoft Entra Verified ID + photo ID + selfie) is currently restricted to **US and Canada** residents. |
| **Traditional Microsoft Trusted Root CA (OV / Cloud HSM)** *(e.g., Certum Cloud, SSL.com eSigner, DigiCert, Sectigo)* | ~$70–$350/year depending on CA & cloud HSM vs USB token | Available to individual developers **worldwide** (outside US/Canada). Must use FIPS 140-2 Level 2+ hardware/cloud key storage per CA/Browser Forum rules. |

Example `SignTool.exe` command with Azure Artifact Signing (or standard SHA-256 timestamping):

```cmd
signtool sign /v /fd SHA256 /tr http://timestamp.acs.microsoft.com /td SHA256 /sha1 <Thumbprint> "MirrorCamera-Setup-1.0.0-x64.exe"
```

### End-to-End Win32 Release Workflow

1. Run GitHub Actions CI (`build.yml`) to compile `MirrorCameraVCam.dll`, pass `test_vcam.exe` and `dotnet test`, and publish `MirrorCamera` (`Release | x64`, self-contained recommended for Store installers).
2. Authenticode-sign all `.exe` and `.dll` files in the staging directory (including `MirrorCameraVCam.dll`).
3. Build the standalone **Inno Setup** (`.exe`) or **WiX** (`.msi`) installer with silent install/uninstall hooks (`regsvr32 /s` on install, `regsvr32 /s /u` on uninstall).
4. Authenticode-sign the final installer binary.
5. Test locally from an elevated/standard prompt with `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` (or `/qn /norestart`) and verify zero UI pop-ups and clean DirectShow visibility in Zoom/Teams.
6. Upload the immutable versioned installer to **GitHub Releases** (HTTPS direct download URL).
7. Submit the URL, silent switches, listing metadata, Privacy Policy URL, and IARC age rating in **Microsoft Partner Center**.

---

## 3. Path B: MSIX Packaged Submission (Future Windows 11 Native Path)

Submitting as an **MSIX** package gives you **free Microsoft code signing**, **free Microsoft Store CDN hosting**, automatic delta updates, and clean container uninstall—eliminating the annual/monthly Authenticode signing cost.

### Why Our Current DirectShow Filter Cannot Run Purely Inside MSIX

- Legacy DirectShow video capture filters expose themselves to external apps by registering COM `CLSID` and `CLSID_VideoInputDeviceCategory` (`{860BB310-5D01-11D0-BD3B-00A0C911CE86}`) entries under `HKLM\Software\Classes` or `HKCU\Software\Classes`.
- Inside an **MSIX container**, runtime writes to global registry locations are intercepted by **MSIX Registry Virtualization** and redirected to the package's private virtualized registry hive (`VFS` / package-scoped state).
- Because **Zoom**, **Microsoft Teams**, **OBS**, and web browsers run **outside** MirrorCamera's MSIX container, they **cannot see** virtualized DirectShow filter registrations, so `MirrorCamera Virtual Camera` will not appear in their camera dropdowns.

### Required Migration Architecture for Pure MSIX

To publish a pure MSIX build to the Microsoft Store with full Zoom/Teams compatibility:

1. **Adopt Windows 11 `MFCreateVirtualCamera` / `IMFVirtualCamera`**
   - Introduced in **Windows 11 (Build 22000+)**, Microsoft's user-mode Media Foundation Virtual Camera API plugs directly into the **Windows Frame Server** pipeline without kernel drivers or manual DirectShow registry hacks.
   - Windows Frame Server automatically projects registered `IMFVirtualCamera` devices to both modern Media Foundation clients **and** legacy DirectShow apps system-wide.
   - Reuse MirrorCamera's existing shared memory frame protocol (`Local\MirrorCamera_VideoShm_v1`) behind a custom **Media Foundation Media Source** (`IMFMediaSourceEx`) COM component.
2. **Declare Packaged COM & Capabilities in `Package.appxmanifest`**
   - Declare `<DeviceCapability Name="webcam" />` and `<DeviceCapability Name="microphone" />` (only capabilities actually used).
   - Register the custom Media Source CLSID declaratively via `<desktop:Extension Category="windows.comServer">` so Windows Frame Server can activate it out-of-proc/in-proc cleanly.
3. **Threading Requirement (Avoid Deadlocks)**
   - Never call `MFCreateVirtualCamera` on the WPF UI thread; it triggers Windows' Capability Access Manager consent check and will deadlock if invoked on the UI thread. Always initialize it on a background worker thread.
4. **OS & Policy Trade-offs**
   - `MFCreateVirtualCamera` requires **Windows 11 (Build 22000+)** — Windows 10 is unsupported by this API (if Windows 10 support is still required, keep Path A for Windows 10 or maintain a dual-distribution strategy).
   - Apps interacting with camera pipelines and packaged COM servers may undergo manual Store policy review during initial certification.

---

## 4. Cross-CPU / GPU Hardware Compatibility & Store Architecture Targeting

MirrorCamera is engineered to degrade gracefully across consumer laptops, desktops, and headless Store certification VMs:

- **Cross-Vendor DirectML GPU Acceleration (NVIDIA, AMD, Intel)**:
  - `DxgiAdapterSelector` queries DXGI 1.1 hardware adapters and automatically ranks discrete GPUs with the highest dedicated VRAM ahead of integrated GPUs (e.g., NVIDIA RTX / AMD Radeon over Intel Iris Xe / Radeon Graphics).
  - DirectML runs on **any DirectX 12-capable GPU** (NVIDIA, AMD, or Intel) without vendor-specific CUDA dependencies.
  - Software renderers (`DXGI_ADAPTER_FLAG_SOFTWARE` and Microsoft Basic Render Driver `0x1414` / WARP) are intentionally skipped so headless VMs or GPU-less PCs never crawl on software DirectML.
- **CPU-Only Fallback**:
  - When no hardware DirectX 12 GPU is available (or if a DirectML session fails at runtime), `OnnxBackgroundSegmentationService` automatically falls back to ONNX Runtime's multi-threaded **`CPUExecutionProvider`** (and further to the OpenCV adaptive portrait fallback if ONNX models are not installed).
  - Note in Store system requirements that a **DirectX 12 GPU is recommended** for 1080p 30 FPS AI Background Blur, while CPU-only machines remain supported at lower resolutions or with AI Blur off.
- **AVX2 SIMD with Automatic Scalar Fallback**:
  - Hot pixel loops in `OpenCvVideoEffectsProcessor` (low-light temporal/chroma video denoise) and `BackgroundCompositor` (alpha matting blend) guard all 256-bit SIMD paths with `Avx2.IsSupported` and seamlessly run equivalent scalar paths on older x64 CPUs without AVX2.
- **Store Architecture Targeting (`x64` vs `ARM64`)**:
  - MirrorCamera currently targets **`x64` (`win-x64`) only** (`Directory.Build.props`, `MirrorCameraVCam.dll` x64 COM server, `OpenCvSharp4.runtime.win` x64, and `Microsoft.ML.OnnxRuntime.DirectML` x64).
  - In Partner Center, explicitly target **`x64` Windows desktop** (do not mark `ARM64` native support until a native ARM64 build of `MirrorCameraVCam.dll` and ARM64 conferencing-app compatibility are validated; Windows 11 ARM64 Prism emulation cannot load an x64 in-process DirectShow DLL inside native ARM64 Teams/Zoom processes).

---

## 5. Third-Party AI Model Licensing for Store Submissions

Before submitting to the Microsoft Store, review [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md):

- **Robust Video Matting (`rvm_mobilenetv3_fp32.onnx`)** is licensed under **GPL-3.0**.
- **Ultralytics YOLO11n-seg (`yolo11n-seg.onnx`)** is licensed under **AGPL-3.0**.
- **DirectShowLib.Standard (`DirectShowLib.dll`)** is licensed under **LGPL-2.1** (keep as a separate, replaceable DLL—do not IL-merge).

**Store Compliance Rule:** Do **not** bundle GPL-3.0 (`rvm_mobilenetv3_fp32.onnx`) or AGPL-3.0 (`yolo11n-seg.onnx`) weights into a closed-source or proprietary Microsoft Store installer unless you hold commercial licenses from the respective authors or distribute the combined work under GPL-3.0 / AGPL-3.0. For a permissively licensed commercial Store release, replace those optional models with **Apache-2.0 / MIT** segmentation models (e.g., **PP-HumanSeg** or **MediaPipe Selfie Segmentation**) or license them commercially.

---

## 6. Mandatory Microsoft Store Certification Checklist

Complete every item before clicking **Submit to the Store** in Partner Center:

### Legal, Privacy & Capabilities
- [ ] **Public HTTPS Privacy Policy URL** *(Mandatory)*: Required under Partner Center **App information** because MirrorCamera accesses hardware sensors (webcam & microphone). Host a live HTTPS page clearly stating:
  - All video and audio processing (mirroring, AI background blur, low-light denoise, AI mic noise removal, Screen Cam overlay) runs **100% locally on-device**.
  - Zero camera frames, audio recordings, or personal telemetry are uploaded or shared with third parties.
  - Disclose any optional on-demand HTTPS download of AI model files (or omit if permissively licensed models are bundled offline).
- [ ] **Store Description Disclosure**: Explicitly explain *why* MirrorCamera requests webcam and microphone access.
- [ ] **Graceful Permission Denial**: Verify MirrorCamera handles Windows **Settings → Privacy & security → Camera / Microphone** being disabled without crashing, showing a clear user-facing hint.
- [ ] **IARC Age Rating Questionnaire**: Complete the built-in multiple-choice IARC questionnaire in Partner Center to generate free global age ratings (ESRB, PEGI, USK, ClassInd, etc.).

### Store Listing Assets
- [ ] **App Icon / Store Logo**: Clean 1:1 square PNG (`300×300 px` or higher; upscale/export from MirrorCamera's obsidian squircle studio icon).
- [ ] **Poster / Promotional Art**: Recommended 2:3 poster art and 16:9 hero banner for richer Store presentation.
- [ ] **Screenshots**: Minimum **1** required, **4–6 strongly recommended** (up to 10 max) showing actual Windows desktop UI (Main Studio preview, AI Blur + Low-Light Denoise, Floating `Screen Cam` PiP overlay, Virtual Camera setup).

### Certification Pitfalls Specific to MirrorCamera

1. **Clean Test VM Without a Physical Webcam**: Microsoft Store certification testers often run apps inside VMs with **no physical webcam or microphone attached**. Verify MirrorCamera launches cleanly, renders its UI without unhandled exceptions, and falls back gracefully (built-in synthetic demo or clean standby state).
2. **Unsigned Embedded Binaries**: Signing only `Setup.exe` is not enough for Win32 Store certification—ensure `MirrorCamera.exe`, `MirrorCameraVCam.dll`, and managed `.dll` outputs are all Authenticode-signed before wrapping them in the installer.
3. **Interactive Dialogs Under Silent Install**: Any popup, EULA prompt, browser launch, or "Launch app on finish" trigger during `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` (or `/qn /norestart`) will fail automated Store ingestion.
4. **Orphaned DirectShow Camera After Uninstall**: Always unregister `MirrorCameraVCam.dll` (`regsvr32 /s /u`) during uninstall so removing the app cleanly removes `MirrorCamera Virtual Camera` from Zoom and Teams.
5. **Mutating a Live Release URL**: Always publish a brand-new immutable versioned URL for every submission update; modifying a binary at an already-submitted URL causes hash-mismatch rejection.
6. **Hardware/Runtime Assumptions**: Publish **self-contained `win-x64`** in the Store installer so certification VMs never fail due to a missing `.NET 8 Desktop Runtime`.
