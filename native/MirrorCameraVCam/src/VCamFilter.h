#pragma once

#include <windows.h>
#include <dshow.h>
#include <dvdmedia.h>
#include <vfwmsgs.h>
#include "PixelConverter.h"
#include "SharedMemReader.h"

extern volatile LONG g_dllLockCount;
extern HMODULE       g_hModule;

void FreeMediaTypeFields(AM_MEDIA_TYPE& mt);
void DeleteMediaTypePtr(AM_MEDIA_TYPE* pmt);
HRESULT CopyMediaTypeFields(AM_MEDIA_TYPE* dst, const AM_MEDIA_TYPE* src);
AM_MEDIA_TYPE* CloneMediaTypePtr(const AM_MEDIA_TYPE* src);

class CMirrorCamFilter;

class CMirrorCamPin :
    public IPin,
    public IAMStreamConfig,
    public IKsPropertySet,
    public IQualityControl
{
public:
    explicit CMirrorCamPin(CMirrorCamFilter* pFilter);
    virtual ~CMirrorCamPin();

    // IUnknown (delegated lifetime + interface queries)
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    STDMETHODIMP_(ULONG) AddRef() override;
    STDMETHODIMP_(ULONG) Release() override;

    // IPin
    STDMETHODIMP Connect(IPin* pReceivePin, const AM_MEDIA_TYPE* pmt) override;
    STDMETHODIMP ReceiveConnection(IPin* pConnector, const AM_MEDIA_TYPE* pmt) override;
    STDMETHODIMP Disconnect() override;
    STDMETHODIMP ConnectedTo(IPin** pPin) override;
    STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE* pmt) override;
    STDMETHODIMP QueryPinInfo(PIN_INFO* pInfo) override;
    STDMETHODIMP QueryDirection(PIN_DIRECTION* pPinDir) override;
    STDMETHODIMP QueryId(LPWSTR* Id) override;
    STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE* pmt) override;
    STDMETHODIMP EnumMediaTypes(IEnumMediaTypes** ppEnum) override;
    STDMETHODIMP QueryInternalConnections(IPin** apPin, ULONG* nPin) override;
    STDMETHODIMP EndOfStream() override;
    STDMETHODIMP BeginFlush() override;
    STDMETHODIMP EndFlush() override;
    STDMETHODIMP NewSegment(REFERENCE_TIME tStart, REFERENCE_TIME tStop, double dRate) override;

    // IAMStreamConfig
    STDMETHODIMP SetFormat(AM_MEDIA_TYPE* pmt) override;
    STDMETHODIMP GetFormat(AM_MEDIA_TYPE** ppmt) override;
    STDMETHODIMP GetNumberOfCapabilities(int* piCount, int* piSize) override;
    STDMETHODIMP GetStreamCaps(int iIndex, AM_MEDIA_TYPE** ppmt, BYTE* pSCC) override;

    // IKsPropertySet
    STDMETHODIMP Set(REFGUID guidPropSet, DWORD dwPropID, LPVOID pInstanceData, DWORD cbInstanceData, LPVOID pPropData, DWORD cbPropData) override;
    STDMETHODIMP Get(REFGUID guidPropSet, DWORD dwPropID, LPVOID pInstanceData, DWORD cbInstanceData, LPVOID pPropData, DWORD cbPropData, DWORD* pcbReturned) override;
    STDMETHODIMP QuerySupported(REFGUID guidPropSet, DWORD dwPropID, DWORD* pTypeSupport) override;

    // IQualityControl
    STDMETHODIMP Notify(IBaseFilter* pSelf, Quality q) override;
    STDMETHODIMP SetSink(IQualityControl* piqc) override;

    // Streaming control invoked by parent filter
    HRESULT OnActive();
    HRESULT OnInactive();

    int GetCapabilityCount() const;
    HRESULT BuildCapabilityMediaType(int index, AM_MEDIA_TYPE* outMt, VIDEO_STREAM_CONFIG_CAPS* outCaps) const;
    HRESULT GetPreferredMediaType(int index, AM_MEDIA_TYPE* outMt);

private:
    bool CheckMediaTypeAcceptable(const AM_MEDIA_TYPE* pmt, OutputVideoFormat* outFmt, int* outW, int* outH, bool* outBottomUp, REFERENCE_TIME* outAvgTime) const;
    HRESULT CompleteConnectWithMediaType(IPin* pReceivePin, IMemInputPin* pMemInput, const AM_MEDIA_TYPE* pmt);
    static DWORD WINAPI PushThreadProc(LPVOID lpParam);
    void PushLoop();

    CMirrorCamFilter* m_pFilter;
    CRITICAL_SECTION  m_pinLock;
    IPin*             m_pConnectedPin;
    IMemInputPin*     m_pInputPin;
    IMemAllocator*    m_pAllocator;
    AM_MEDIA_TYPE     m_mt;
    bool              m_hasCustomFormat;

    HANDLE            m_hStopEvent;
    HANDLE            m_hThread;
    SharedMemReader   m_shmReader;
};

class CMirrorCamFilter :
    public IBaseFilter,
    public IAMFilterMiscFlags,
    public IAMVideoProcAmp
{
public:
    CMirrorCamFilter();
    virtual ~CMirrorCamFilter();

    // IUnknown
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    STDMETHODIMP_(ULONG) AddRef() override;
    STDMETHODIMP_(ULONG) Release() override;

    // IPersist
    STDMETHODIMP GetClassID(CLSID* pClassID) override;

    // IMediaFilter
    STDMETHODIMP Stop() override;
    STDMETHODIMP Pause() override;
    STDMETHODIMP Run(REFERENCE_TIME tStart) override;
    STDMETHODIMP GetState(DWORD dwMilliSecsTimeout, FILTER_STATE* State) override;
    STDMETHODIMP SetSyncSource(IReferenceClock* pClock) override;
    STDMETHODIMP GetSyncSource(IReferenceClock** pClock) override;

    // IBaseFilter
    STDMETHODIMP EnumPins(IEnumPins** ppEnum) override;
    STDMETHODIMP FindPin(LPCWSTR Id, IPin** ppPin) override;
    STDMETHODIMP QueryFilterInfo(FILTER_INFO* pInfo) override;
    STDMETHODIMP JoinFilterGraph(IFilterGraph* pGraph, LPCWSTR pName) override;
    STDMETHODIMP QueryVendorInfo(LPWSTR* pVendorInfo) override;

    // IAMFilterMiscFlags
    STDMETHODIMP_(ULONG) GetMiscFlags() override;

    // IAMVideoProcAmp
    STDMETHODIMP GetRange(LONG Property, LONG* pMin, LONG* pMax, LONG* pSteppingDelta, LONG* pDefault, LONG* pCapsFlags) override;
    STDMETHODIMP Set(LONG Property, LONG lValue, LONG Flags) override;
    STDMETHODIMP Get(LONG Property, LONG* lValue, LONG* Flags) override;

    FILTER_STATE GetCurrentStateSafe();
    HRESULT GetStreamTimeSafe(REFERENCE_TIME* outStreamTime);
    CMirrorCamPin* GetOutputPin() const { return m_pPin; }

private:
    volatile LONG    m_refCount;
    CRITICAL_SECTION m_stateLock;
    FILTER_STATE     m_state;
    IFilterGraph*    m_pGraph; // Weak pointer per DirectShow spec
    IReferenceClock* m_pClock;
    REFERENCE_TIME   m_tStart;
    wchar_t          m_filterName[128];
    CMirrorCamPin*   m_pPin;
};

class CMirrorCamClassFactory : public IClassFactory
{
public:
    CMirrorCamClassFactory();
    virtual ~CMirrorCamClassFactory();

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    STDMETHODIMP_(ULONG) AddRef() override;
    STDMETHODIMP_(ULONG) Release() override;

    STDMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv) override;
    STDMETHODIMP LockServer(BOOL fLock) override;

private:
    volatile LONG m_refCount;
};
