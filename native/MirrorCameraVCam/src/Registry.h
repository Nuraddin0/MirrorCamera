#pragma once

#include <windows.h>

HRESULT RegisterMirrorCamHKLM(HMODULE hModule);
HRESULT UnregisterMirrorCamHKLM();

HRESULT RegisterMirrorCamHKCU(HMODULE hModule);
HRESULT UnregisterMirrorCamHKCU();
