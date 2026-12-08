#include <windows.h>
#include <olectl.h>
#include <wchar.h>
#include "SharedMemProtocol.h"
#include "VCamFilter.h"
#include "Registry.h"

volatile LONG g_dllLockCount = 0;
HMODULE       g_hModule      = NULL;

extern "C" BOOL WINAPI DllMain(HINSTANCE hInstDLL, DWORD fdwReason, LPVOID lpvReserved)
{
    (void)lpvReserved;
    if (fdwReason == DLL_PROCESS_ATTACH)
    {
        g_hModule = hInstDLL;
        DisableThreadLibraryCalls(hInstDLL);
    }
    return TRUE;
}

extern "C" STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;

    if (rclsid != CLSID_MirrorCameraVirtualCam)
        return CLASS_E_CLASSNOTAVAILABLE;

    CMirrorCamClassFactory* factory = new CMirrorCamClassFactory();
    if (!factory) return E_OUTOFMEMORY;

    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

extern "C" STDAPI DllCanUnloadNow(void)
{
    return (InterlockedCompareExchange(&g_dllLockCount, 0, 0) == 0) ? S_OK : S_FALSE;
}

extern "C" STDAPI DllRegisterServer(void)
{
    return RegisterMirrorCamHKLM(g_hModule);
}

extern "C" STDAPI DllUnregisterServer(void)
{
    return UnregisterMirrorCamHKLM();
}

// Supports per-user zero-admin registration via:
//   regsvr32.exe /s /n /i:user MirrorCameraVCam.dll   (install HKCU)
//   regsvr32.exe /s /u /n /i:user MirrorCameraVCam.dll (uninstall HKCU)
extern "C" STDAPI DllInstall(BOOL bInstall, LPCWSTR pszCmdLine)
{
    bool isUserScope = false;
    if (pszCmdLine != nullptr)
    {
        if (_wcsicmp(pszCmdLine, L"user") == 0 ||
            _wcsicmp(pszCmdLine, L"hkcu") == 0 ||
            wcsstr(pszCmdLine, L"user") != nullptr ||
            wcsstr(pszCmdLine, L"USER") != nullptr)
        {
            isUserScope = true;
        }
    }

    if (isUserScope)
    {
        return bInstall ? RegisterMirrorCamHKCU(g_hModule) : UnregisterMirrorCamHKCU();
    }
    return bInstall ? RegisterMirrorCamHKLM(g_hModule) : UnregisterMirrorCamHKLM();
}
