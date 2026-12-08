param(
    [switch]$BuildTests = $true
)

$ErrorActionPreference = "Stop"

$scriptDir   = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot    = Split-Path -Parent (Split-Path -Parent $scriptDir)
$outDir      = Join-Path $repoRoot "artifacts\native"
$gppDir      = "C:\msys64\ucrt64\bin"
$gpp         = Join-Path $gppDir "g++.exe"
$objdump     = Join-Path $gppDir "objdump.exe"

if (-not (Test-Path $gpp)) {
    throw "Required x64 C++ compiler not found at $gpp"
}

$env:PATH = "$gppDir;$env:PATH"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$dllOut  = Join-Path $outDir "MirrorCameraVCam.dll"
$defFile = Join-Path $scriptDir "MirrorCameraVCam.def"
$incDir  = Join-Path $scriptDir "src"
$sources = @(
    (Join-Path $scriptDir "src\DllMain.cpp"),
    (Join-Path $scriptDir "src\Registry.cpp"),
    (Join-Path $scriptDir "src\PixelConverter.cpp"),
    (Join-Path $scriptDir "src\SharedMemReader.cpp"),
    (Join-Path $scriptDir "src\VCamFilter.cpp")
)

Write-Host "[MirrorCameraVCam] Compiling 64-bit DirectShow filter -> $dllOut"
& $gpp -shared @sources $defFile -o $dllOut `
    -I $incDir `
    -std=c++17 -O2 -Wall -Wextra -Wno-unused-parameter `
    -static -static-libgcc -static-libstdc++ `
    -lstrmiids -lole32 -loleaut32 -luuid -lgdi32 -lwinmm -ladvapi32

if ($LASTEXITCODE -ne 0) {
    throw "Failed to compile MirrorCameraVCam.dll (exit code $LASTEXITCODE)"
}

if ($BuildTests) {
    $testSrc = Join-Path $scriptDir "tests\test_vcam.cpp"
    if (Test-Path $testSrc) {
        $testOut = Join-Path $outDir "test_vcam.exe"
        Write-Host "[MirrorCameraVCam] Compiling COM verification harness -> $testOut"
        & $gpp $testSrc -o $testOut `
            -I $incDir `
            -std=c++17 -O2 -Wall -Wextra `
            -static -static-libgcc -static-libstdc++ `
            -lstrmiids -lole32 -loleaut32 -luuid -lgdi32 -lwinmm -ladvapi32
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to compile test_vcam.exe (exit code $LASTEXITCODE)"
        }
    }
}

if (Test-Path $objdump) {
    $imports = & $objdump -p $dllOut | Select-String "DLL Name:"
    Write-Host "[MirrorCameraVCam] Imported DLLs:"
    $imports | ForEach-Object { Write-Host "  $($_.Line.Trim())" }
    $badImports = $imports | Where-Object { $_.Line -match 'libgcc|libstdc\+\+|libwinpthread' }
    if ($badImports) {
        throw "ERROR: Non-system MinGW runtime DLL dependency detected in MirrorCameraVCam.dll!"
    }
}

Write-Host "[MirrorCameraVCam] Build succeeded cleanly."
