#include "Registry.h"
#include "SharedMemProtocol.h"
#include <wchar.h>

// Exact 88-byte REGFILTER2 v2 binary FilterData advertising:
//   Version = 2, Merit = MERIT_DO_NOT_USE (0x00200000), 1 Output Pin ('0pi3', flags=0x08),
//   1 MediaType ('0ty3'): MajorType = MEDIATYPE_Video, MinorType = MEDIASUBTYPE_NV12.
// Verified byte-for-byte against Windows 11 devenum.dll & OBS Virtual Camera registration.
static const BYTE kMirrorCamFilterData[88] = {
    0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x20, 0x00,
    0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x30, 0x70, 0x69, 0x33, 0x08, 0x00, 0x00, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x30, 0x74, 0x79, 0x33, 0x00, 0x00, 0x00, 0x00,
    0x38, 0x00, 0x00, 0x00, 0x48, 0x00, 0x00, 0x00,
    0x76, 0x69, 0x64, 0x73, 0x00, 0x00, 0x10, 0x00,
    0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71,
    0x4E, 0x56, 0x31, 0x32, 0x00, 0x00, 0x10, 0x00,
    0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
};

static const wchar_t* const kMirrorMarkerValue = L"MirrorCameraMirroredFromHKLM";

static HRESULT GetDllPath(HMODULE hModule, wchar_t* outPath, DWORD cchMax)
{
    DWORD len = GetModuleFileNameW(hModule, outPath, cchMax);
    if (len == 0 || len >= cchMax)
        return HRESULT_FROM_WIN32(GetLastError());
    return S_OK;
}

static LSTATUS SetRegSz(HKEY hKey, const wchar_t* valueName, const wchar_t* str)
{
    DWORD cb = (DWORD)((wcslen(str) + 1) * sizeof(wchar_t));
    return RegSetValueExW(hKey, valueName, 0, REG_SZ, reinterpret_cast<const BYTE*>(str), cb);
}

static LSTATUS WriteComAndCategoryInstance(HKEY hRoot, const wchar_t* dllPath)
{
    wchar_t clsidKeyPath[256];
    swprintf(clsidKeyPath, 256, L"Software\\Classes\\CLSID\\%ls", kMirrorCamClsidString);

    HKEY hClsid = NULL;
    LSTATUS st = RegCreateKeyExW(hRoot, clsidKeyPath, 0, NULL, REG_OPTION_NON_VOLATILE, KEY_WRITE | KEY_WOW64_64KEY, NULL, &hClsid, NULL);
    if (st != ERROR_SUCCESS) return st;

    st = SetRegSz(hClsid, NULL, kMirrorCamFriendlyName);
    if (st == ERROR_SUCCESS)
    {
        HKEY hInproc = NULL;
        st = RegCreateKeyExW(hClsid, L"InprocServer32", 0, NULL, REG_OPTION_NON_VOLATILE, KEY_WRITE | KEY_WOW64_64KEY, NULL, &hInproc, NULL);
        if (st == ERROR_SUCCESS)
        {
            st = SetRegSz(hInproc, NULL, dllPath);
            if (st == ERROR_SUCCESS)
                st = SetRegSz(hInproc, L"ThreadingModel", L"Both");
            RegCloseKey(hInproc);
        }
    }
    RegCloseKey(hClsid);
    if (st != ERROR_SUCCESS) return st;

    wchar_t instanceKeyPath[320];
    swprintf(instanceKeyPath, 320, L"Software\\Classes\\CLSID\\%ls\\Instance\\%ls", kVideoInputCategoryStr, kMirrorCamClsidString);

    HKEY hInst = NULL;
    st = RegCreateKeyExW(hRoot, instanceKeyPath, 0, NULL, REG_OPTION_NON_VOLATILE, KEY_WRITE | KEY_WOW64_64KEY, NULL, &hInst, NULL);
    if (st != ERROR_SUCCESS) return st;

    st = SetRegSz(hInst, L"FriendlyName", kMirrorCamFriendlyName);
    if (st == ERROR_SUCCESS)
        st = SetRegSz(hInst, L"CLSID", kMirrorCamClsidString);
    if (st == ERROR_SUCCESS)
        st = RegSetValueExW(hInst, L"FilterData", 0, REG_BINARY, kMirrorCamFilterData, sizeof(kMirrorCamFilterData));

    RegCloseKey(hInst);
    return st;
}

// Mirrors existing HKLM VideoInputDeviceCategory\Instance\* subkeys into HKCU so creating
// HKCU\Software\Classes\CLSID\{860BB310-...}\Instance never shadows OBS or NVIDIA Broadcast.
static void MirrorHklmCategoryInstancesToHkcu()
{
    wchar_t catInstancePath[256];
    swprintf(catInstancePath, 256, L"Software\\Classes\\CLSID\\%ls\\Instance", kVideoInputCategoryStr);

    HKEY hHklmInst = NULL;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, catInstancePath, 0, KEY_READ | KEY_WOW64_64KEY, &hHklmInst) != ERROR_SUCCESS)
        return;

    HKEY hHkcuInst = NULL;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, catInstancePath, 0, NULL, REG_OPTION_NON_VOLATILE, KEY_READ | KEY_WRITE | KEY_WOW64_64KEY, NULL, &hHkcuInst, NULL) != ERROR_SUCCESS)
    {
        RegCloseKey(hHklmInst);
        return;
    }

    DWORD index = 0;
    wchar_t subKeyName[256];
    for (;;)
    {
        DWORD cchName = 256;
        LSTATUS enumSt = RegEnumKeyExW(hHklmInst, index++, subKeyName, &cchName, NULL, NULL, NULL, NULL);
        if (enumSt != ERROR_SUCCESS)
            break;

        if (_wcsicmp(subKeyName, kMirrorCamClsidString) == 0)
            continue;

        // Skip if user already had a native non-mirrored HKCU subkey with this name
        HKEY hExisting = NULL;
        if (RegOpenKeyExW(hHkcuInst, subKeyName, 0, KEY_READ | KEY_WOW64_64KEY, &hExisting) == ERROR_SUCCESS)
        {
            DWORD marker = 0, cbMarker = sizeof(marker);
            LSTATUS q = RegQueryValueExW(hExisting, kMirrorMarkerValue, NULL, NULL, reinterpret_cast<BYTE*>(&marker), &cbMarker);
            RegCloseKey(hExisting);
            if (q != ERROR_SUCCESS)
                continue;
        }

        HKEY hSrcSub = NULL;
        if (RegOpenKeyExW(hHklmInst, subKeyName, 0, KEY_READ | KEY_WOW64_64KEY, &hSrcSub) == ERROR_SUCCESS)
        {
            HKEY hDstSub = NULL;
            if (RegCreateKeyExW(hHkcuInst, subKeyName, 0, NULL, REG_OPTION_NON_VOLATILE, KEY_WRITE | KEY_WOW64_64KEY, NULL, &hDstSub, NULL) == ERROR_SUCCESS)
            {
                DWORD valIdx = 0;
                wchar_t valName[256];
                BYTE valBuf[4096];
                for (;;)
                {
                    DWORD cchVal = 256;
                    DWORD cbVal = sizeof(valBuf);
                    DWORD type = 0;
                    if (RegEnumValueW(hSrcSub, valIdx++, valName, &cchVal, NULL, &type, valBuf, &cbVal) != ERROR_SUCCESS)
                        break;
                    RegSetValueExW(hDstSub, valName, 0, type, valBuf, cbVal);
                }
                DWORD one = 1;
                RegSetValueExW(hDstSub, kMirrorMarkerValue, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&one), sizeof(one));
                RegCloseKey(hDstSub);
            }
            RegCloseKey(hSrcSub);
        }
    }

    RegCloseKey(hHkcuInst);
    RegCloseKey(hHklmInst);
}

HRESULT RegisterMirrorCamHKLM(HMODULE hModule)
{
    wchar_t dllPath[MAX_PATH * 2];
    HRESULT hr = GetDllPath(hModule, dllPath, MAX_PATH * 2);
    if (FAILED(hr)) return hr;

    LSTATUS st = WriteComAndCategoryInstance(HKEY_LOCAL_MACHINE, dllPath);
    if (st != ERROR_SUCCESS)
        return HRESULT_FROM_WIN32(st);

    // Clean up any per-user HKCU override so system-wide HKLM is cleanly visible everywhere
    UnregisterMirrorCamHKCU();
    return S_OK;
}

HRESULT UnregisterMirrorCamHKLM()
{
    wchar_t instanceKeyPath[320];
    swprintf(instanceKeyPath, 320, L"Software\\Classes\\CLSID\\%ls\\Instance\\%ls", kVideoInputCategoryStr, kMirrorCamClsidString);
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, instanceKeyPath);

    wchar_t clsidKeyPath[256];
    swprintf(clsidKeyPath, 256, L"Software\\Classes\\CLSID\\%ls", kMirrorCamClsidString);
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, clsidKeyPath);
    return S_OK;
}

HRESULT RegisterMirrorCamHKCU(HMODULE hModule)
{
    wchar_t dllPath[MAX_PATH * 2];
    HRESULT hr = GetDllPath(hModule, dllPath, MAX_PATH * 2);
    if (FAILED(hr)) return hr;

    MirrorHklmCategoryInstancesToHkcu();

    LSTATUS st = WriteComAndCategoryInstance(HKEY_CURRENT_USER, dllPath);
    if (st != ERROR_SUCCESS)
        return HRESULT_FROM_WIN32(st);

    return S_OK;
}

HRESULT UnregisterMirrorCamHKCU()
{
    wchar_t instanceKeyPath[320];
    swprintf(instanceKeyPath, 320, L"Software\\Classes\\CLSID\\%ls\\Instance\\%ls", kVideoInputCategoryStr, kMirrorCamClsidString);
    RegDeleteTreeW(HKEY_CURRENT_USER, instanceKeyPath);

    wchar_t clsidKeyPath[256];
    swprintf(clsidKeyPath, 256, L"Software\\Classes\\CLSID\\%ls", kMirrorCamClsidString);
    RegDeleteTreeW(HKEY_CURRENT_USER, clsidKeyPath);

    // Clean up mirrored HKLM helper entries and remove HKCU category override if no native HKCU filters remain
    wchar_t catInstancePath[256];
    swprintf(catInstancePath, 256, L"Software\\Classes\\CLSID\\%ls\\Instance", kVideoInputCategoryStr);

    HKEY hHkcuInst = NULL;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, catInstancePath, 0, KEY_READ | KEY_WRITE | KEY_WOW64_64KEY, &hHkcuInst) == ERROR_SUCCESS)
    {
        // Collect mirrored keys first to avoid mutating while enumerating
        wchar_t mirroredKeys[32][256];
        int mirroredCount = 0;
        int nativeRemaining = 0;

        DWORD idx = 0;
        wchar_t subName[256];
        for (;;)
        {
            DWORD cch = 256;
            if (RegEnumKeyExW(hHkcuInst, idx++, subName, &cch, NULL, NULL, NULL, NULL) != ERROR_SUCCESS)
                break;

            HKEY hSub = NULL;
            bool isMirrored = false;
            if (RegOpenKeyExW(hHkcuInst, subName, 0, KEY_READ | KEY_WOW64_64KEY, &hSub) == ERROR_SUCCESS)
            {
                DWORD marker = 0, cb = sizeof(marker);
                if (RegQueryValueExW(hSub, kMirrorMarkerValue, NULL, NULL, reinterpret_cast<BYTE*>(&marker), &cb) == ERROR_SUCCESS && marker == 1)
                {
                    isMirrored = true;
                }
                RegCloseKey(hSub);
            }

            if (isMirrored && mirroredCount < 32)
            {
                wcscpy_s(mirroredKeys[mirroredCount++], 256, subName);
            }
            else if (!isMirrored)
            {
                nativeRemaining++;
            }
        }

        for (int i = 0; i < mirroredCount; ++i)
        {
            RegDeleteTreeW(hHkcuInst, mirroredKeys[i]);
        }
        RegCloseKey(hHkcuInst);

        if (nativeRemaining == 0)
        {
            wchar_t catRootPath[256];
            swprintf(catRootPath, 256, L"Software\\Classes\\CLSID\\%ls", kVideoInputCategoryStr);
            RegDeleteTreeW(HKEY_CURRENT_USER, catRootPath);
        }
    }

    return S_OK;
}
