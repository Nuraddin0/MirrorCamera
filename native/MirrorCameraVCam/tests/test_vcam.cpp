#include <windows.h>
#include <dshow.h>
#include <dvdmedia.h>
#include <vfwmsgs.h>
#include <stdio.h>
#include <stdint.h>
#include <vector>
#include <string.h>
#include "SharedMemProtocol.h"

typedef HRESULT(STDAPICALLTYPE* PFN_DllGetClassObject)(REFCLSID, REFIID, LPVOID*);
typedef HRESULT(STDAPICALLTYPE* PFN_DllCanUnloadNow)(void);

#define CHECK_TRUE(cond, msg) \
    do { \
        if (!(cond)) { \
            printf("[FAIL] %s (line %d)\n", msg, __LINE__); \
            return 1; \
        } \
    } while (0)

#define CHECK_HR(hrExpr, msg) \
    do { \
        HRESULT _hr = (hrExpr); \
        if (FAILED(_hr)) { \
            printf("[FAIL] %s -> hr=0x%08lX (line %d)\n", msg, (unsigned long)_hr, __LINE__); \
            return 1; \
        } \
    } while (0)

static void FreeMt(AM_MEDIA_TYPE& mt)
{
    if (mt.cbFormat && mt.pbFormat)
    {
        CoTaskMemFree(mt.pbFormat);
        mt.pbFormat = nullptr;
        mt.cbFormat = 0;
    }
    if (mt.pUnk)
    {
        mt.pUnk->Release();
        mt.pUnk = nullptr;
    }
}

static void DeleteMt(AM_MEDIA_TYPE* pmt)
{
    if (pmt)
    {
        FreeMt(*pmt);
        CoTaskMemFree(pmt);
    }
}

// Minimal DirectShow downstream sink pin (IPin + IMemInputPin) to capture pushed IMediaSamples
class CTestSinkPin : public IPin, public IMemInputPin
{
public:
    CTestSinkPin()
        : m_refCount(1)
        , m_pConnected(nullptr)
        , m_pAllocator(nullptr)
        , m_frameCount(0)
    {
        InitializeCriticalSection(&m_cs);
        memset(&m_mt, 0, sizeof(m_mt));
        m_hFrameReceived = CreateEventW(NULL, TRUE, FALSE, NULL);
    }

    virtual ~CTestSinkPin()
    {
        ResetConnection();
        if (m_hFrameReceived) CloseHandle(m_hFrameReceived);
        DeleteCriticalSection(&m_cs);
    }

    void ResetFrames()
    {
        EnterCriticalSection(&m_cs);
        m_frameCount = 0;
        m_lastFrameBytes.clear();
        ResetEvent(m_hFrameReceived);
        LeaveCriticalSection(&m_cs);
    }

    void ResetConnection()
    {
        if (m_pAllocator) { m_pAllocator->Release(); m_pAllocator = nullptr; }
        if (m_pConnected) { m_pConnected->Release(); m_pConnected = nullptr; }
        FreeMt(m_mt);
    }

    bool WaitForFrames(LONG minFrames, DWORD timeoutMs)
    {
        uint64_t deadline = GetTickCount64() + timeoutMs;
        while (GetTickCount64() < deadline)
        {
            EnterCriticalSection(&m_cs);
            LONG c = m_frameCount;
            LeaveCriticalSection(&m_cs);
            if (c >= minFrames) return true;
            WaitForSingleObject(m_hFrameReceived, 15);
        }
        return false;
    }

    std::vector<uint8_t> CopyLastFrame()
    {
        EnterCriticalSection(&m_cs);
        std::vector<uint8_t> copy = m_lastFrameBytes;
        LeaveCriticalSection(&m_cs);
        return copy;
    }

    LONG GetFrameCount()
    {
        EnterCriticalSection(&m_cs);
        LONG c = m_frameCount;
        LeaveCriticalSection(&m_cs);
        return c;
    }

    // IUnknown
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IPin)
        {
            *ppv = static_cast<IPin*>(this);
            AddRef();
            return S_OK;
        }
        if (riid == IID_IMemInputPin)
        {
            *ppv = static_cast<IMemInputPin*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return (ULONG)InterlockedIncrement(&m_refCount); }
    STDMETHODIMP_(ULONG) Release() override
    {
        LONG c = InterlockedDecrement(&m_refCount);
        if (c == 0) { delete this; return 0; }
        return (ULONG)c;
    }

    // IPin
    STDMETHODIMP Connect(IPin*, const AM_MEDIA_TYPE*) override { return E_UNEXPECTED; }
    STDMETHODIMP ReceiveConnection(IPin* pConnector, const AM_MEDIA_TYPE* pmt) override
    {
        if (!pConnector || !pmt) return E_POINTER;
        if (m_pConnected) return VFW_E_ALREADY_CONNECTED;
        FreeMt(m_mt);
        m_mt = *pmt;
        if (pmt->cbFormat > 0 && pmt->pbFormat)
        {
            m_mt.pbFormat = reinterpret_cast<BYTE*>(CoTaskMemAlloc(pmt->cbFormat));
            memcpy(m_mt.pbFormat, pmt->pbFormat, pmt->cbFormat);
        }
        m_pConnected = pConnector;
        m_pConnected->AddRef();
        return S_OK;
    }
    STDMETHODIMP Disconnect() override
    {
        ResetConnection();
        return S_OK;
    }
    STDMETHODIMP ConnectedTo(IPin** pPin) override
    {
        if (!pPin) return E_POINTER;
        if (!m_pConnected) { *pPin = nullptr; return VFW_E_NOT_CONNECTED; }
        *pPin = m_pConnected;
        m_pConnected->AddRef();
        return S_OK;
    }
    STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE*) override { return E_NOTIMPL; }
    STDMETHODIMP QueryPinInfo(PIN_INFO* pInfo) override
    {
        if (!pInfo) return E_POINTER;
        memset(pInfo, 0, sizeof(PIN_INFO));
        pInfo->dir = PINDIR_INPUT;
        wcscpy_s(pInfo->achName, MAX_PIN_NAME, L"SinkIn");
        return S_OK;
    }
    STDMETHODIMP QueryDirection(PIN_DIRECTION* pPinDir) override
    {
        if (!pPinDir) return E_POINTER;
        *pPinDir = PINDIR_INPUT;
        return S_OK;
    }
    STDMETHODIMP QueryId(LPWSTR*) override { return E_NOTIMPL; }
    STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE*) override { return S_OK; }
    STDMETHODIMP EnumMediaTypes(IEnumMediaTypes**) override { return E_NOTIMPL; }
    STDMETHODIMP QueryInternalConnections(IPin**, ULONG*) override { return E_NOTIMPL; }
    STDMETHODIMP EndOfStream() override { return S_OK; }
    STDMETHODIMP BeginFlush() override { return S_OK; }
    STDMETHODIMP EndFlush() override { return S_OK; }
    STDMETHODIMP NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override { return S_OK; }

    // IMemInputPin
    STDMETHODIMP GetAllocator(IMemAllocator** ppAllocator) override
    {
        if (!ppAllocator) return E_POINTER;
        *ppAllocator = nullptr;
        return VFW_E_NO_ALLOCATOR; // Exercises MirrorCameraVCam's built-in CSimpleMemAllocator!
    }
    STDMETHODIMP NotifyAllocator(IMemAllocator* pAllocator, WINBOOL) override
    {
        if (!pAllocator) return E_POINTER;
        if (m_pAllocator) m_pAllocator->Release();
        m_pAllocator = pAllocator;
        m_pAllocator->AddRef();
        return S_OK;
    }
    STDMETHODIMP GetAllocatorRequirements(ALLOCATOR_PROPERTIES*) override { return E_NOTIMPL; }
    STDMETHODIMP Receive(IMediaSample* pSample) override
    {
        if (!pSample) return E_POINTER;
        BYTE* ptr = nullptr;
        if (SUCCEEDED(pSample->GetPointer(&ptr)) && ptr != nullptr)
        {
            LONG len = pSample->GetActualDataLength();
            if (len > 0)
            {
                EnterCriticalSection(&m_cs);
                m_lastFrameBytes.assign(ptr, ptr + len);
                m_frameCount++;
                SetEvent(m_hFrameReceived);
                LeaveCriticalSection(&m_cs);
            }
        }
        return S_OK;
    }
    STDMETHODIMP ReceiveMultiple(IMediaSample** pSamples, long nSamples, long* nSamplesProcessed) override
    {
        long processed = 0;
        for (long i = 0; i < nSamples; ++i)
        {
            if (SUCCEEDED(Receive(pSamples[i]))) processed++;
        }
        if (nSamplesProcessed) *nSamplesProcessed = processed;
        return S_OK;
    }
    STDMETHODIMP ReceiveCanBlock() override { return S_FALSE; }

private:
    volatile LONG        m_refCount;
    CRITICAL_SECTION     m_cs;
    IPin*                m_pConnected;
    IMemAllocator*       m_pAllocator;
    AM_MEDIA_TYPE        m_mt;
    HANDLE               m_hFrameReceived;
    LONG                 m_frameCount;
    std::vector<uint8_t> m_lastFrameBytes;
};

int main()
{
    CoInitializeEx(NULL, COINIT_MULTITHREADED);

    wchar_t exePath[MAX_PATH * 2];
    GetModuleFileNameW(NULL, exePath, MAX_PATH * 2);
    wchar_t* lastSlash = wcsrchr(exePath, L'\\');
    if (lastSlash) *(lastSlash + 1) = L'\0';
    wchar_t dllPath[MAX_PATH * 2];
    swprintf(dllPath, MAX_PATH * 2, L"%lsMirrorCameraVCam.dll", exePath);

    printf("[TEST] Loading DLL: %ls\n", dllPath);
    HMODULE hDll = LoadLibraryW(dllPath);
    CHECK_TRUE(hDll != NULL, "LoadLibraryW(MirrorCameraVCam.dll) succeeded");

    auto pfnGetClassObj = reinterpret_cast<PFN_DllGetClassObject>(GetProcAddress(hDll, "DllGetClassObject"));
    auto pfnCanUnload   = reinterpret_cast<PFN_DllCanUnloadNow>(GetProcAddress(hDll, "DllCanUnloadNow"));
    CHECK_TRUE(pfnGetClassObj != nullptr, "Export DllGetClassObject present");
    CHECK_TRUE(pfnCanUnload   != nullptr, "Export DllCanUnloadNow present");
    CHECK_TRUE(GetProcAddress(hDll, "DllRegisterServer") != nullptr, "Export DllRegisterServer present");
    CHECK_TRUE(GetProcAddress(hDll, "DllUnregisterServer") != nullptr, "Export DllUnregisterServer present");
    CHECK_TRUE(GetProcAddress(hDll, "DllInstall") != nullptr, "Export DllInstall present");
    CHECK_TRUE(pfnCanUnload() == S_OK, "Initial DllCanUnloadNow == S_OK");

    {
        IClassFactory* pFactory = nullptr;
        CHECK_HR(pfnGetClassObj(CLSID_MirrorCameraVirtualCam, IID_IClassFactory, reinterpret_cast<void**>(&pFactory)),
                 "DllGetClassObject(CLSID_MirrorCameraVirtualCam)");

        IBaseFilter* pFilter = nullptr;
        CHECK_HR(pFactory->CreateInstance(NULL, IID_IBaseFilter, reinterpret_cast<void**>(&pFilter)),
                 "IClassFactory::CreateInstance(IID_IBaseFilter)");
        pFactory->Release();

        CLSID gotClsid = GUID_NULL;
        CHECK_HR(pFilter->GetClassID(&gotClsid), "IPersist::GetClassID");
        CHECK_TRUE(gotClsid == CLSID_MirrorCameraVirtualCam, "CLSID matches {D4E8F1A2-7B3C-4E91-9A5D-6C2F8E1B4099}");

        IAMFilterMiscFlags* pMisc = nullptr;
        CHECK_HR(pFilter->QueryInterface(IID_IAMFilterMiscFlags, reinterpret_cast<void**>(&pMisc)), "QI IAMFilterMiscFlags");
        CHECK_TRUE(pMisc->GetMiscFlags() == AM_FILTER_MISC_FLAGS_IS_SOURCE, "AM_FILTER_MISC_FLAGS_IS_SOURCE set");
        pMisc->Release();

        IAMVideoProcAmp* pProcAmp = nullptr;
        CHECK_HR(pFilter->QueryInterface(IID_IAMVideoProcAmp, reinterpret_cast<void**>(&pProcAmp)), "QI IAMVideoProcAmp");
        LONG vMin = 0, vMax = 0, vStep = 0, vDef = 0, vCaps = 0;
        CHECK_TRUE(pProcAmp->GetRange(0, &vMin, &vMax, &vStep, &vDef, &vCaps) == (HRESULT)0x80070490L, "IAMVideoProcAmp returns E_PROP_ID_UNSUPPORTED");
        pProcAmp->Release();

        IPin* pOutPin = nullptr;
        CHECK_HR(pFilter->FindPin(L"Capture", &pOutPin), "IBaseFilter::FindPin(Capture)");

        // Verify PIN_CATEGORY_CAPTURE
        IKsPropertySet* pKs = nullptr;
        CHECK_HR(pOutPin->QueryInterface(IID_IKsPropertySet, reinterpret_cast<void**>(&pKs)), "QI IKsPropertySet");
        GUID pinCat = GUID_NULL;
        DWORD cbRet = 0;
        CHECK_HR(pKs->Get(AMPROPSETID_Pin, AMPROPERTY_PIN_CATEGORY, NULL, 0, &pinCat, sizeof(GUID), &cbRet), "IKsPropertySet::Get(AMPROPERTY_PIN_CATEGORY)");
        CHECK_TRUE(cbRet == sizeof(GUID) && pinCat == PIN_CATEGORY_CAPTURE, "Pin category == PIN_CATEGORY_CAPTURE");
        pKs->Release();

        // Verify IAMStreamConfig capabilities
        IAMStreamConfig* pSc = nullptr;
        CHECK_HR(pOutPin->QueryInterface(IID_IAMStreamConfig, reinterpret_cast<void**>(&pSc)), "QI IAMStreamConfig");
        int capCount = 0, capSize = 0;
        CHECK_HR(pSc->GetNumberOfCapabilities(&capCount, &capSize), "GetNumberOfCapabilities");
        CHECK_TRUE(capCount == 9 && capSize == (int)sizeof(VIDEO_STREAM_CONFIG_CAPS), "9 capabilities advertised (NV12/YUY2/RGB24 x 720p/1080p/480p)");

        AM_MEDIA_TYPE* pDefaultMt = nullptr;
        CHECK_HR(pSc->GetFormat(&pDefaultMt), "GetFormat default");
        auto* defVih = reinterpret_cast<VIDEOINFOHEADER*>(pDefaultMt->pbFormat);
        CHECK_TRUE(pDefaultMt->subtype == MEDIASUBTYPE_NV12 && defVih->bmiHeader.biWidth == 1280 && defVih->bmiHeader.biHeight == 720,
                   "Default format is 1280x720@30 NV12");
        DeleteMt(pDefaultMt);

        printf("[PASS] COM interfaces, PIN_CATEGORY_CAPTURE, and 9 IAMStreamConfig capabilities verified.\n");

        CTestSinkPin* pSink = new CTestSinkPin();

        // ====================================================================
        // Scenario A: Standby Card Output (Producer Offline, 1280x720 NV12)
        // ====================================================================
        CHECK_HR(pOutPin->Connect(static_cast<IPin*>(pSink), NULL), "Connect output pin (default 1280x720 NV12)");
        CHECK_HR(pFilter->Pause(), "Filter Pause()");
        FILTER_STATE st = State_Stopped;
        HRESULT stateHr = pFilter->GetState(100, &st);
        CHECK_TRUE(st == State_Paused && stateHr == VFW_S_CANT_CUE, "Live source returns VFW_S_CANT_CUE while Paused");
        CHECK_HR(pFilter->Run(0), "Filter Run()");

        CHECK_TRUE(pSink->WaitForFrames(3, 1500), "Received >= 3 Standby frames at 30fps");
        std::vector<uint8_t> standbyNv12 = pSink->CopyLastFrame();
        CHECK_TRUE(standbyNv12.size() == 1280u * 720u * 3u / 2u, "Standby NV12 buffer size == 1,382,400 bytes");
        // Verify dark studio slate top-left vs brighter card center
        uint8_t topLeftY = standbyNv12[10 * 1280 + 10];
        CHECK_TRUE(topLeftY >= 16 && topLeftY <= 45, "Standby background slate luma in expected dark studio range");
        CHECK_HR(pFilter->Stop(), "Filter Stop() after Standby test");
        printf("[PASS] Scenario A: Standby Card streaming (1280x720 NV12) verified (%ld frames).\n", pSink->GetFrameCount());

        // ====================================================================
        // Scenario B: Live Shared Memory BGRA32 -> 1280x720 NV12 + ReaderCount
        // ====================================================================
        HANDLE hShm = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, kMirrorCamTotalMappingBytes, kMirrorCamShmName);
        CHECK_TRUE(hShm != NULL, "CreateFileMappingW(Local\\MirrorCamera_VideoShm_v1)");
        uint8_t* shmBase = reinterpret_cast<uint8_t*>(MapViewOfFile(hShm, FILE_MAP_ALL_ACCESS, 0, 0, kMirrorCamTotalMappingBytes));
        CHECK_TRUE(shmBase != nullptr, "MapViewOfFile producer view");
        HANDLE hEvt = CreateEventW(NULL, TRUE, FALSE, kMirrorCamEventName);
        CHECK_TRUE(hEvt != NULL, "CreateEventW(Local\\MirrorCamera_FrameEvent_v1)");

        memset(shmBase, 0, kMirrorCamHeaderBytes);
        MirrorCamShmHeader* hdr = reinterpret_cast<MirrorCamShmHeader*>(shmBase);
        hdr->Magic = kMirrorCamMagic;
        hdr->Version = kMirrorCamVersion;
        hdr->HeaderBytes = kMirrorCamHeaderBytes;
        hdr->SlotCapacityBytes = kMirrorCamSlotCapacityBytes;
        hdr->Slot0Offset = kMirrorCamSlot0Offset;
        hdr->Slot1Offset = kMirrorCamSlot1Offset;
        hdr->Width = 1280;
        hdr->Height = 720;
        hdr->Stride = 1280 * 4;
        hdr->PixelFormat = MirrorCamPixelFormat_BGRA32;
        hdr->FpsNumerator = 30;
        hdr->FpsDenominator = 1;

        // Paint left half bright Red (B=20, G=30, R=230), right half bright Green (B=25, G=220, R=20) into Slot 1
        uint8_t* slot1 = shmBase + kMirrorCamSlot1Offset;
        for (int y = 0; y < 720; ++y)
        {
            uint8_t* row = slot1 + (size_t)y * 1280 * 4;
            for (int x = 0; x < 1280; ++x)
            {
                if (x < 640) { row[x * 4 + 0] = 20; row[x * 4 + 1] = 30;  row[x * 4 + 2] = 230; row[x * 4 + 3] = 255; }
                else         { row[x * 4 + 0] = 25; row[x * 4 + 1] = 220; row[x * 4 + 2] = 20;  row[x * 4 + 3] = 255; }
            }
        }
        hdr->Timestamp100ns = 123456789LL;
        hdr->HeartbeatTickMs = GetTickCount64();
        hdr->FrameCounter = 1;
        InterlockedExchange(&hdr->ActiveSlot, 1);
        InterlockedExchange(&hdr->ProducerState, MirrorCamProducerState_Streaming);
        SetEvent(hEvt);

        pSink->ResetFrames();
        CHECK_HR(pFilter->Run(0), "Filter Run() for live NV12 test");
        CHECK_TRUE(pSink->WaitForFrames(3, 1500), "Received live NV12 frames");
        CHECK_TRUE(InterlockedCompareExchange(&hdr->ReaderCount, 0, 0) == 1, "hdr->ReaderCount incremented to 1 while streaming");

        std::vector<uint8_t> liveNv12 = pSink->CopyLastFrame();
        uint8_t leftY  = liveNv12[360 * 1280 + 200];
        uint8_t rightY = liveNv12[360 * 1280 + 1000];
        const uint8_t* uvBase = liveNv12.data() + 1280 * 720;
        uint8_t leftV  = uvBase[(360 / 2) * 1280 + 200 + 1]; // Red has high V (>180)
        uint8_t rightV = uvBase[(360 / 2) * 1280 + 1000 + 1]; // Green has low V (<80)
        CHECK_TRUE(leftV > 180 && rightV < 80 && rightY > leftY,
                   "NV12 Y & UV planes accurately match Left-Red / Right-Green BGRA32 input");

        CHECK_HR(pFilter->Stop(), "Filter Stop() after live NV12");
        CHECK_TRUE(InterlockedCompareExchange(&hdr->ReaderCount, 0, 0) == 0, "hdr->ReaderCount decremented back to 0 on Stop()");
        CHECK_HR(pOutPin->Disconnect(), "Disconnect pin");
        pSink->Disconnect();
        printf("[PASS] Scenario B: Live Shared Memory BGRA32 -> 1280x720 NV12 + ReaderCount verified (leftV=%u, rightV=%u).\n", leftV, rightV);

        // ====================================================================
        // Scenario C: Scaled 640x480 YUY2 via IAMStreamConfig::SetFormat
        // ====================================================================
        AM_MEDIA_TYPE* pYuy2Mt = nullptr;
        VIDEO_STREAM_CONFIG_CAPS scc;
        CHECK_HR(pSc->GetStreamCaps(5, &pYuy2Mt, reinterpret_cast<BYTE*>(&scc)), "GetStreamCaps[5] (640x480 YUY2)");
        CHECK_TRUE(pYuy2Mt->subtype == MEDIASUBTYPE_YUY2, "Cap[5] is YUY2");
        CHECK_HR(pSc->SetFormat(pYuy2Mt), "SetFormat(640x480 YUY2)");
        DeleteMt(pYuy2Mt);

        hdr->HeartbeatTickMs = GetTickCount64();
        pSink->ResetFrames();
        CHECK_HR(pOutPin->Connect(static_cast<IPin*>(pSink), NULL), "Connect 640x480 YUY2");
        CHECK_HR(pFilter->Run(0), "Run 640x480 YUY2");
        CHECK_TRUE(pSink->WaitForFrames(2, 1500), "Received scaled 640x480 YUY2 frames");
        std::vector<uint8_t> liveYuy2 = pSink->CopyLastFrame();
        CHECK_TRUE(liveYuy2.size() == 640u * 480u * 2u, "Scaled YUY2 size == 614,400 bytes");
        uint8_t yuy2LeftV  = liveYuy2[(240 * 640 + 100) * 2 + 3];
        uint8_t yuy2RightV = liveYuy2[(240 * 640 + 500) * 2 + 3];
        CHECK_TRUE(yuy2LeftV > 180 && yuy2RightV < 80, "Scaled 640x480 YUY2 chroma matches Left-Red / Right-Green");
        CHECK_HR(pFilter->Stop(), "Stop 640x480 YUY2");
        CHECK_HR(pOutPin->Disconnect(), "Disconnect 640x480 YUY2");
        pSink->Disconnect();
        printf("[PASS] Scenario C: Scaled 1280x720 BGRA32 -> 640x480 YUY2 verified.\n");

        // ====================================================================
        // Scenario D: Bottom-Up 640x480 RGB24 Orientation Verification
        // ====================================================================
        // Paint Top half pure Blue (B=240, G=20, R=10), Bottom half pure Yellow (B=15, G=230, R=245) in Slot 0
        uint8_t* slot0 = shmBase + kMirrorCamSlot0Offset;
        for (int y = 0; y < 720; ++y)
        {
            uint8_t* row = slot0 + (size_t)y * 1280 * 4;
            for (int x = 0; x < 1280; ++x)
            {
                if (y < 360) { row[x * 4 + 0] = 240; row[x * 4 + 1] = 20;  row[x * 4 + 2] = 10;  row[x * 4 + 3] = 255; }
                else         { row[x * 4 + 0] = 15;  row[x * 4 + 1] = 230; row[x * 4 + 2] = 245; row[x * 4 + 3] = 255; }
            }
        }
        hdr->HeartbeatTickMs = GetTickCount64();
        hdr->FrameCounter = 2;
        InterlockedExchange(&hdr->ActiveSlot, 0);

        AM_MEDIA_TYPE* pRgbMt = nullptr;
        CHECK_HR(pSc->GetStreamCaps(8, &pRgbMt, reinterpret_cast<BYTE*>(&scc)), "GetStreamCaps[8] (640x480 RGB24)");
        CHECK_TRUE(pRgbMt->subtype == MEDIASUBTYPE_RGB24, "Cap[8] is RGB24");
        CHECK_HR(pSc->SetFormat(pRgbMt), "SetFormat(640x480 RGB24)");
        DeleteMt(pRgbMt);

        pSink->ResetFrames();
        CHECK_HR(pOutPin->Connect(static_cast<IPin*>(pSink), NULL), "Connect 640x480 RGB24");
        CHECK_HR(pFilter->Run(0), "Run 640x480 RGB24");
        CHECK_TRUE(pSink->WaitForFrames(2, 1500), "Received 640x480 RGB24 frames");
        std::vector<uint8_t> liveRgb24 = pSink->CopyLastFrame();
        CHECK_TRUE(liveRgb24.size() == 640u * 480u * 3u, "RGB24 size == 921,600 bytes");
        // In DirectShow positive biHeight (+480) RGB24, buffer row 0 is the BOTTOM of the image (Yellow: B=15,G=230,R=245),
        // and buffer row 479 is the TOP of the image (Blue: B=240,G=20,R=10)!
        const uint8_t* bufRow0   = liveRgb24.data() + 0 * 640 * 3 + 320 * 3;
        const uint8_t* bufRow479 = liveRgb24.data() + 479 * 640 * 3 + 320 * 3;
        CHECK_TRUE(bufRow0[0] == 15 && bufRow0[1] == 230 && bufRow0[2] == 245,
                   "RGB24 row 0 holds bottom-of-frame Yellow (DirectShow bottom-up BI_RGB verified)");
        CHECK_TRUE(bufRow479[0] == 240 && bufRow479[1] == 20 && bufRow479[2] == 10,
                   "RGB24 row 479 holds top-of-frame Blue (DirectShow bottom-up BI_RGB verified)");

        CHECK_HR(pFilter->Stop(), "Stop 640x480 RGB24");
        CHECK_HR(pOutPin->Disconnect(), "Disconnect 640x480 RGB24");
        pSink->Disconnect();
        printf("[PASS] Scenario D: Bottom-up 640x480 RGB24 conversion & orientation verified.\n");

        CloseHandle(hEvt);
        UnmapViewOfFile(shmBase);
        CloseHandle(hShm);

        pSink->Release();
        pSc->Release();
        pOutPin->Release();
        pFilter->Release();
    }

    CHECK_TRUE(pfnCanUnload() == S_OK, "Final DllCanUnloadNow == S_OK (zero COM object leaks)");
    FreeLibrary(hDll);
    CoUninitialize();

    printf("[ALL TESTS PASSED] MirrorCameraVCam.dll verified end-to-end.\n");
    return 0;
}
