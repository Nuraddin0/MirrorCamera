#include "VCamFilter.h"
#include "SharedMemProtocol.h"
#include <string.h>
#include <wchar.h>
#include <stdlib.h>

#ifndef E_PROP_ID_UNSUPPORTED
#define E_PROP_ID_UNSUPPORTED ((HRESULT)0x80070490L)
#endif

#ifndef E_PROP_SET_UNSUPPORTED
#define E_PROP_SET_UNSUPPORTED ((HRESULT)0x80070492L)
#endif

// ============================================================================
// AM_MEDIA_TYPE Helpers
// ============================================================================

void FreeMediaTypeFields(AM_MEDIA_TYPE& mt)
{
    if (mt.cbFormat != 0 && mt.pbFormat != nullptr)
    {
        CoTaskMemFree(mt.pbFormat);
        mt.cbFormat = 0;
        mt.pbFormat = nullptr;
    }
    if (mt.pUnk != nullptr)
    {
        mt.pUnk->Release();
        mt.pUnk = nullptr;
    }
}

void DeleteMediaTypePtr(AM_MEDIA_TYPE* pmt)
{
    if (pmt != nullptr)
    {
        FreeMediaTypeFields(*pmt);
        CoTaskMemFree(pmt);
    }
}

HRESULT CopyMediaTypeFields(AM_MEDIA_TYPE* dst, const AM_MEDIA_TYPE* src)
{
    if (!dst || !src) return E_POINTER;
    if (dst == src) return S_OK;

    *dst = *src;
    dst->pbFormat = nullptr;
    dst->cbFormat = 0;
    dst->pUnk = nullptr;

    if (src->cbFormat > 0 && src->pbFormat != nullptr)
    {
        dst->pbFormat = reinterpret_cast<BYTE*>(CoTaskMemAlloc(src->cbFormat));
        if (!dst->pbFormat) return E_OUTOFMEMORY;
        memcpy(dst->pbFormat, src->pbFormat, src->cbFormat);
        dst->cbFormat = src->cbFormat;
    }
    if (src->pUnk != nullptr)
    {
        dst->pUnk = src->pUnk;
        dst->pUnk->AddRef();
    }
    return S_OK;
}

AM_MEDIA_TYPE* CloneMediaTypePtr(const AM_MEDIA_TYPE* src)
{
    if (!src) return nullptr;
    AM_MEDIA_TYPE* p = reinterpret_cast<AM_MEDIA_TYPE*>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
    if (!p) return nullptr;
    memset(p, 0, sizeof(AM_MEDIA_TYPE));
    if (FAILED(CopyMediaTypeFields(p, src)))
    {
        CoTaskMemFree(p);
        return nullptr;
    }
    return p;
}

static HRESULT InitVideoMediaType(
    AM_MEDIA_TYPE* pmt,
    OutputVideoFormat fmt,
    int width,
    int height,
    REFERENCE_TIME avgTimePerFrame,
    bool rgbBottomUp = true)
{
    if (!pmt) return E_POINTER;
    memset(pmt, 0, sizeof(AM_MEDIA_TYPE));

    VIDEOINFOHEADER* vih = reinterpret_cast<VIDEOINFOHEADER*>(CoTaskMemAlloc(sizeof(VIDEOINFOHEADER)));
    if (!vih) return E_OUTOFMEMORY;
    memset(vih, 0, sizeof(VIDEOINFOHEADER));

    uint32_t frameBytes = CalculateOutputFrameBytes(fmt, width, height);

    vih->AvgTimePerFrame = (avgTimePerFrame > 0) ? avgTimePerFrame : 333333LL; // 30 fps default
    vih->rcSource.left = 0;
    vih->rcSource.top = 0;
    vih->rcSource.right = width;
    vih->rcSource.bottom = height;
    vih->rcTarget = vih->rcSource;
    vih->bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    vih->bmiHeader.biWidth = width;
    vih->bmiHeader.biPlanes = 1;
    vih->bmiHeader.biSizeImage = frameBytes;

    pmt->majortype = MEDIATYPE_Video;
    pmt->bFixedSizeSamples = TRUE;
    pmt->bTemporalCompression = FALSE;
    pmt->lSampleSize = (ULONG)frameBytes;
    pmt->formattype = FORMAT_VideoInfo;
    pmt->cbFormat = sizeof(VIDEOINFOHEADER);
    pmt->pbFormat = reinterpret_cast<BYTE*>(vih);

    if (fmt == OutputFormat_NV12)
    {
        pmt->subtype = MEDIASUBTYPE_NV12;
        vih->bmiHeader.biHeight = height; // FOURCC YUV is always top-down
        vih->bmiHeader.biBitCount = 12;
        vih->bmiHeader.biCompression = MAKEFOURCC('N', 'V', '1', '2');
    }
    else if (fmt == OutputFormat_YUY2)
    {
        pmt->subtype = MEDIASUBTYPE_YUY2;
        vih->bmiHeader.biHeight = height; // FOURCC YUV is always top-down
        vih->bmiHeader.biBitCount = 16;
        vih->bmiHeader.biCompression = MAKEFOURCC('Y', 'U', 'Y', '2');
    }
    else
    {
        pmt->subtype = MEDIASUBTYPE_RGB24;
        vih->bmiHeader.biHeight = rgbBottomUp ? height : -height;
        vih->bmiHeader.biBitCount = 24;
        vih->bmiHeader.biCompression = BI_RGB;
    }

    int64_t fpsApprox = (vih->AvgTimePerFrame > 0) ? (10000000LL / vih->AvgTimePerFrame) : 30LL;
    if (fpsApprox < 1) fpsApprox = 30;
    vih->dwBitRate = (DWORD)((uint64_t)frameBytes * 8ull * (uint64_t)fpsApprox);
    return S_OK;
}

// ============================================================================
// Self-Contained IMemAllocator & IMediaSample Fallback
// ============================================================================

class CSimpleMemAllocator;

class CSimpleMediaSample : public IMediaSample
{
public:
    CSimpleMediaSample(CSimpleMemAllocator* pAlloc, BYTE* pBuffer, LONG cbBuffer)
        : m_refCount(0)
        , m_pAllocator(pAlloc)
        , m_pBuffer(pBuffer)
        , m_cbBuffer(cbBuffer)
        , m_actualLen(cbBuffer)
        , m_hasTime(false)
        , m_hasMediaTime(false)
        , m_tStart(0)
        , m_tEnd(0)
        , m_mtStart(0)
        , m_mtEnd(0)
        , m_syncPoint(TRUE)
        , m_preroll(FALSE)
        , m_discontinuity(FALSE)
        , m_pMediaType(nullptr)
    {
    }

    virtual ~CSimpleMediaSample()
    {
        if (m_pMediaType)
        {
            DeleteMediaTypePtr(m_pMediaType);
            m_pMediaType = nullptr;
        }
    }

    void PrepareForCheckout();

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IMediaSample)
        {
            *ppv = static_cast<IMediaSample*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return (ULONG)InterlockedIncrement(&m_refCount);
    }

    STDMETHODIMP_(ULONG) Release() override;

    STDMETHODIMP GetPointer(BYTE** ppBuffer) override
    {
        if (!ppBuffer) return E_POINTER;
        *ppBuffer = m_pBuffer;
        return S_OK;
    }

    STDMETHODIMP_(LONG) GetSize() override { return m_cbBuffer; }

    STDMETHODIMP GetTime(REFERENCE_TIME* pTimeStart, REFERENCE_TIME* pTimeEnd) override
    {
        if (!pTimeStart || !pTimeEnd) return E_POINTER;
        if (!m_hasTime) return VFW_E_SAMPLE_TIME_NOT_SET;
        *pTimeStart = m_tStart;
        *pTimeEnd = m_tEnd;
        return S_OK;
    }

    STDMETHODIMP SetTime(REFERENCE_TIME* pTimeStart, REFERENCE_TIME* pTimeEnd) override
    {
        if (!pTimeStart)
        {
            m_hasTime = false;
            return S_OK;
        }
        m_tStart = *pTimeStart;
        m_tEnd = pTimeEnd ? *pTimeEnd : (*pTimeStart + 1);
        m_hasTime = true;
        return S_OK;
    }

    STDMETHODIMP IsSyncPoint() override { return m_syncPoint ? S_OK : S_FALSE; }
    STDMETHODIMP SetSyncPoint(WINBOOL bIsSyncPoint) override { m_syncPoint = bIsSyncPoint; return S_OK; }
    STDMETHODIMP IsPreroll() override { return m_preroll ? S_OK : S_FALSE; }
    STDMETHODIMP SetPreroll(WINBOOL bIsPreroll) override { m_preroll = bIsPreroll; return S_OK; }
    STDMETHODIMP_(LONG) GetActualDataLength() override { return m_actualLen; }

    STDMETHODIMP SetActualDataLength(LONG a) override
    {
        if (a < 0 || a > m_cbBuffer) return VFW_E_BUFFER_OVERFLOW;
        m_actualLen = a;
        return S_OK;
    }

    STDMETHODIMP GetMediaType(AM_MEDIA_TYPE** ppMediaType) override
    {
        if (!ppMediaType) return E_POINTER;
        if (!m_pMediaType)
        {
            *ppMediaType = nullptr;
            return S_FALSE;
        }
        *ppMediaType = CloneMediaTypePtr(m_pMediaType);
        return (*ppMediaType) ? S_OK : E_OUTOFMEMORY;
    }

    STDMETHODIMP SetMediaType(AM_MEDIA_TYPE* pMediaType) override
    {
        if (m_pMediaType)
        {
            DeleteMediaTypePtr(m_pMediaType);
            m_pMediaType = nullptr;
        }
        if (pMediaType)
        {
            m_pMediaType = CloneMediaTypePtr(pMediaType);
            if (!m_pMediaType) return E_OUTOFMEMORY;
        }
        return S_OK;
    }

    STDMETHODIMP IsDiscontinuity() override { return m_discontinuity ? S_OK : S_FALSE; }
    STDMETHODIMP SetDiscontinuity(WINBOOL bDiscontinuity) override { m_discontinuity = bDiscontinuity; return S_OK; }

    STDMETHODIMP GetMediaTime(LONGLONG* pTimeStart, LONGLONG* pTimeEnd) override
    {
        if (!pTimeStart || !pTimeEnd) return E_POINTER;
        if (!m_hasMediaTime) return VFW_E_MEDIA_TIME_NOT_SET;
        *pTimeStart = m_mtStart;
        *pTimeEnd = m_mtEnd;
        return S_OK;
    }

    STDMETHODIMP SetMediaTime(LONGLONG* pTimeStart, LONGLONG* pTimeEnd) override
    {
        if (!pTimeStart)
        {
            m_hasMediaTime = false;
            return S_OK;
        }
        m_mtStart = *pTimeStart;
        m_mtEnd = pTimeEnd ? *pTimeEnd : (*pTimeStart + 1);
        m_hasMediaTime = true;
        return S_OK;
    }

private:
    volatile LONG        m_refCount;
    CSimpleMemAllocator* m_pAllocator;
    BYTE*                m_pBuffer;
    LONG                 m_cbBuffer;
    LONG                 m_actualLen;
    bool                 m_hasTime;
    bool                 m_hasMediaTime;
    REFERENCE_TIME       m_tStart;
    REFERENCE_TIME       m_tEnd;
    LONGLONG             m_mtStart;
    LONGLONG             m_mtEnd;
    WINBOOL              m_syncPoint;
    WINBOOL              m_preroll;
    WINBOOL              m_discontinuity;
    AM_MEDIA_TYPE*       m_pMediaType;
};

class CSimpleMemAllocator : public IMemAllocator
{
public:
    CSimpleMemAllocator()
        : m_refCount(1)
        , m_committed(false)
        , m_decommitting(false)
        , m_rawMemory(nullptr)
        , m_samples(nullptr)
        , m_totalSamples(0)
        , m_freeStack(nullptr)
        , m_freeCount(0)
    {
        InitializeCriticalSection(&m_cs);
        m_hNotifyEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
        memset(&m_props, 0, sizeof(m_props));
        m_props.cBuffers = 4;
        m_props.cbBuffer = 1280 * 720 * 4;
        m_props.cbAlign = 16;
        m_props.cbPrefix = 0;
    }

    virtual ~CSimpleMemAllocator()
    {
        FreeAllocatedPool();
        if (m_hNotifyEvent) CloseHandle(m_hNotifyEvent);
        DeleteCriticalSection(&m_cs);
    }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IMemAllocator)
        {
            *ppv = static_cast<IMemAllocator*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return (ULONG)InterlockedIncrement(&m_refCount);
    }

    STDMETHODIMP_(ULONG) Release() override
    {
        LONG c = InterlockedDecrement(&m_refCount);
        if (c == 0)
        {
            delete this;
            return 0;
        }
        return (ULONG)c;
    }

    STDMETHODIMP SetProperties(ALLOCATOR_PROPERTIES* pRequest, ALLOCATOR_PROPERTIES* pActual) override
    {
        if (!pRequest || !pActual) return E_POINTER;
        EnterCriticalSection(&m_cs);
        if (m_committed)
        {
            LeaveCriticalSection(&m_cs);
            return VFW_E_ALREADY_COMMITTED;
        }
        m_props.cBuffers = (pRequest->cBuffers > 0) ? pRequest->cBuffers : 4;
        m_props.cbBuffer = (pRequest->cbBuffer > 0) ? pRequest->cbBuffer : 4096;
        m_props.cbAlign  = (pRequest->cbAlign > 1) ? pRequest->cbAlign : 16;
        m_props.cbPrefix = (pRequest->cbPrefix > 0) ? pRequest->cbPrefix : 0;
        // Align buffer size up to cbAlign
        LONG alignMask = m_props.cbAlign - 1;
        m_props.cbBuffer = (m_props.cbBuffer + alignMask) & ~alignMask;
        *pActual = m_props;
        LeaveCriticalSection(&m_cs);
        return S_OK;
    }

    STDMETHODIMP GetProperties(ALLOCATOR_PROPERTIES* pProps) override
    {
        if (!pProps) return E_POINTER;
        EnterCriticalSection(&m_cs);
        *pProps = m_props;
        LeaveCriticalSection(&m_cs);
        return S_OK;
    }

    STDMETHODIMP Commit() override
    {
        EnterCriticalSection(&m_cs);
        if (m_committed && !m_decommitting)
        {
            LeaveCriticalSection(&m_cs);
            return S_OK;
        }
        m_decommitting = false;
        if (m_rawMemory == nullptr)
        {
            LONG count = (m_props.cBuffers > 0) ? m_props.cBuffers : 4;
            LONG stride = m_props.cbPrefix + m_props.cbBuffer;
            size_t totalBytes = (size_t)count * (size_t)stride;
            BYTE* mem = reinterpret_cast<BYTE*>(VirtualAlloc(NULL, totalBytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
            if (!mem)
            {
                LeaveCriticalSection(&m_cs);
                return E_OUTOFMEMORY;
            }
            m_samples = new CSimpleMediaSample*[count];
            m_freeStack = new CSimpleMediaSample*[count];
            m_rawMemory = mem;
            m_totalSamples = count;
            m_freeCount = count;
            for (LONG i = 0; i < count; ++i)
            {
                BYTE* samplePtr = mem + (size_t)i * stride + m_props.cbPrefix;
                m_samples[i] = new CSimpleMediaSample(this, samplePtr, m_props.cbBuffer);
                m_freeStack[i] = m_samples[i];
            }
        }
        m_committed = true;
        if (m_freeCount > 0) SetEvent(m_hNotifyEvent);
        LeaveCriticalSection(&m_cs);
        return S_OK;
    }

    STDMETHODIMP Decommit() override
    {
        EnterCriticalSection(&m_cs);
        m_committed = false;
        m_decommitting = true;
        SetEvent(m_hNotifyEvent);
        if (m_freeCount == m_totalSamples)
        {
            FreeAllocatedPool();
        }
        LeaveCriticalSection(&m_cs);
        return S_OK;
    }

    STDMETHODIMP GetBuffer(IMediaSample** ppBuffer, REFERENCE_TIME* pStartTime, REFERENCE_TIME* pEndTime, DWORD dwFlags) override
    {
        (void)pStartTime; (void)pEndTime;
        if (!ppBuffer) return E_POINTER;
        *ppBuffer = nullptr;

        for (;;)
        {
            EnterCriticalSection(&m_cs);
            if (!m_committed || m_decommitting)
            {
                LeaveCriticalSection(&m_cs);
                return VFW_E_NOT_COMMITTED;
            }
            if (m_freeCount > 0)
            {
                CSimpleMediaSample* s = m_freeStack[--m_freeCount];
                if (m_freeCount == 0) ResetEvent(m_hNotifyEvent);
                s->PrepareForCheckout();
                *ppBuffer = static_cast<IMediaSample*>(s);
                LeaveCriticalSection(&m_cs);
                return S_OK;
            }
            if (dwFlags & AM_GBF_NOWAIT)
            {
                LeaveCriticalSection(&m_cs);
                return VFW_E_TIMEOUT;
            }
            LeaveCriticalSection(&m_cs);

            WaitForSingleObject(m_hNotifyEvent, 100);
        }
    }

    STDMETHODIMP ReleaseBuffer(IMediaSample* pBuffer) override
    {
        if (!pBuffer) return E_POINTER;
        EnterCriticalSection(&m_cs);
        if (m_freeStack && m_freeCount < m_totalSamples)
        {
            m_freeStack[m_freeCount++] = static_cast<CSimpleMediaSample*>(pBuffer);
            SetEvent(m_hNotifyEvent);
        }
        if (m_decommitting && m_freeCount == m_totalSamples)
        {
            FreeAllocatedPool();
        }
        LeaveCriticalSection(&m_cs);
        return S_OK;
    }

private:
    void FreeAllocatedPool()
    {
        if (m_samples)
        {
            for (LONG i = 0; i < m_totalSamples; ++i)
            {
                delete m_samples[i];
            }
            delete[] m_samples;
            m_samples = nullptr;
        }
        delete[] m_freeStack;
        m_freeStack = nullptr;
        if (m_rawMemory)
        {
            VirtualFree(m_rawMemory, 0, MEM_RELEASE);
            m_rawMemory = nullptr;
        }
        m_totalSamples = 0;
        m_freeCount = 0;
    }

    volatile LONG        m_refCount;
    CRITICAL_SECTION     m_cs;
    HANDLE               m_hNotifyEvent;
    ALLOCATOR_PROPERTIES m_props;
    bool                 m_committed;
    bool                 m_decommitting;
    BYTE*                m_rawMemory;
    CSimpleMediaSample** m_samples;
    LONG                 m_totalSamples;
    CSimpleMediaSample** m_freeStack;
    LONG                 m_freeCount;
};

void CSimpleMediaSample::PrepareForCheckout()
{
    m_pAllocator->AddRef();
    m_refCount = 1;
    m_actualLen = m_cbBuffer;
    m_hasTime = false;
    m_hasMediaTime = false;
    m_syncPoint = TRUE;
    m_preroll = FALSE;
    m_discontinuity = FALSE;
    if (m_pMediaType)
    {
        DeleteMediaTypePtr(m_pMediaType);
        m_pMediaType = nullptr;
    }
}

STDMETHODIMP_(ULONG) CSimpleMediaSample::Release()
{
    LONG c = InterlockedDecrement(&m_refCount);
    if (c == 0)
    {
        CSimpleMemAllocator* alloc = m_pAllocator;
        alloc->ReleaseBuffer(static_cast<IMediaSample*>(this));
        alloc->Release();
        return 0;
    }
    return (ULONG)c;
}

// ============================================================================
// IEnumPins & IEnumMediaTypes
// ============================================================================

class CEnumPins : public IEnumPins
{
public:
    CEnumPins(CMirrorCamFilter* pFilter, ULONG pos = 0)
        : m_refCount(1), m_pFilter(pFilter), m_pos(pos)
    {
        m_pFilter->AddRef();
    }

    virtual ~CEnumPins()
    {
        m_pFilter->Release();
    }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumPins)
        {
            *ppv = static_cast<IEnumPins*>(this);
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

    STDMETHODIMP Next(ULONG cPins, IPin** ppPins, ULONG* pcFetched) override
    {
        if (!ppPins) return E_POINTER;
        if (cPins > 1 && !pcFetched) return E_INVALIDARG;

        ULONG fetched = 0;
        if (cPins > 0 && m_pos == 0)
        {
            IPin* pin = static_cast<IPin*>(m_pFilter->GetOutputPin());
            pin->AddRef();
            ppPins[0] = pin;
            fetched = 1;
            m_pos = 1;
        }
        if (pcFetched) *pcFetched = fetched;
        return (fetched == cPins) ? S_OK : S_FALSE;
    }

    STDMETHODIMP Skip(ULONG cPins) override
    {
        m_pos += cPins;
        return (m_pos <= 1) ? S_OK : S_FALSE;
    }

    STDMETHODIMP Reset() override
    {
        m_pos = 0;
        return S_OK;
    }

    STDMETHODIMP Clone(IEnumPins** ppEnum) override
    {
        if (!ppEnum) return E_POINTER;
        *ppEnum = new CEnumPins(m_pFilter, m_pos);
        return (*ppEnum) ? S_OK : E_OUTOFMEMORY;
    }

private:
    volatile LONG     m_refCount;
    CMirrorCamFilter* m_pFilter;
    ULONG             m_pos;
};

class CEnumMediaTypes : public IEnumMediaTypes
{
public:
    CEnumMediaTypes(CMirrorCamPin* pPin, ULONG pos = 0)
        : m_refCount(1), m_pPin(pPin), m_pos(pos)
    {
        m_pPin->AddRef();
    }

    virtual ~CEnumMediaTypes()
    {
        m_pPin->Release();
    }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumMediaTypes)
        {
            *ppv = static_cast<IEnumMediaTypes*>(this);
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

    STDMETHODIMP Next(ULONG cMediaTypes, AM_MEDIA_TYPE** ppMediaTypes, ULONG* pcFetched) override
    {
        if (!ppMediaTypes) return E_POINTER;
        if (cMediaTypes > 1 && !pcFetched) return E_INVALIDARG;

        ULONG total = (ULONG)(m_pPin->GetCapabilityCount() + 1); // [0] = active format, [1..9] = capability presets
        ULONG fetched = 0;
        while (fetched < cMediaTypes && m_pos < total)
        {
            AM_MEDIA_TYPE temp;
            memset(&temp, 0, sizeof(temp));
            if (FAILED(m_pPin->GetPreferredMediaType((int)m_pos, &temp)))
                break;

            AM_MEDIA_TYPE* cloned = CloneMediaTypePtr(&temp);
            FreeMediaTypeFields(temp);
            if (!cloned) break;

            ppMediaTypes[fetched++] = cloned;
            m_pos++;
        }
        if (pcFetched) *pcFetched = fetched;
        return (fetched == cMediaTypes) ? S_OK : S_FALSE;
    }

    STDMETHODIMP Skip(ULONG cMediaTypes) override
    {
        ULONG total = (ULONG)(m_pPin->GetCapabilityCount() + 1);
        m_pos += cMediaTypes;
        return (m_pos <= total) ? S_OK : S_FALSE;
    }

    STDMETHODIMP Reset() override
    {
        m_pos = 0;
        return S_OK;
    }

    STDMETHODIMP Clone(IEnumMediaTypes** ppEnum) override
    {
        if (!ppEnum) return E_POINTER;
        *ppEnum = new CEnumMediaTypes(m_pPin, m_pos);
        return (*ppEnum) ? S_OK : E_OUTOFMEMORY;
    }

private:
    volatile LONG  m_refCount;
    CMirrorCamPin* m_pPin;
    ULONG          m_pos;
};

// ============================================================================
// CMirrorCamPin Implementation
// ============================================================================

struct CapabilitySpec
{
    int               width;
    int               height;
    OutputVideoFormat format;
    REFERENCE_TIME    avgTimePerFrame;
};

// Ordered so NV12 is preferred, 1280x720@30 is default [0], covering 1280x720, 1920x1080, 640x480 x NV12/YUY2/RGB24
static const CapabilitySpec kCapabilities[] = {
    { 1280,  720, OutputFormat_NV12,  333333LL },
    { 1920, 1080, OutputFormat_NV12,  333333LL },
    {  640,  480, OutputFormat_NV12,  333333LL },
    { 1280,  720, OutputFormat_YUY2,  333333LL },
    { 1920, 1080, OutputFormat_YUY2,  333333LL },
    {  640,  480, OutputFormat_YUY2,  333333LL },
    { 1280,  720, OutputFormat_RGB24, 333333LL },
    { 1920, 1080, OutputFormat_RGB24, 333333LL },
    {  640,  480, OutputFormat_RGB24, 333333LL }
};

CMirrorCamPin::CMirrorCamPin(CMirrorCamFilter* pFilter)
    : m_pFilter(pFilter)
    , m_pConnectedPin(nullptr)
    , m_pInputPin(nullptr)
    , m_pAllocator(nullptr)
    , m_hasCustomFormat(false)
    , m_hStopEvent(NULL)
    , m_hThread(NULL)
{
    InitializeCriticalSection(&m_pinLock);
    memset(&m_mt, 0, sizeof(m_mt));
    // Default pin format: 1280x720 @ 30fps NV12
    InitVideoMediaType(&m_mt, OutputFormat_NV12, 1280, 720, 333333LL, true);
    m_hStopEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
}

CMirrorCamPin::~CMirrorCamPin()
{
    OnInactive();
    Disconnect();
    FreeMediaTypeFields(m_mt);
    if (m_hStopEvent) CloseHandle(m_hStopEvent);
    DeleteCriticalSection(&m_pinLock);
}

STDMETHODIMP CMirrorCamPin::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    if (riid == IID_IUnknown || riid == IID_IPin)
    {
        *ppv = static_cast<IPin*>(this);
        AddRef();
        return S_OK;
    }
    if (riid == IID_IAMStreamConfig)
    {
        *ppv = static_cast<IAMStreamConfig*>(this);
        AddRef();
        return S_OK;
    }
    if (riid == IID_IKsPropertySet)
    {
        *ppv = static_cast<IKsPropertySet*>(this);
        AddRef();
        return S_OK;
    }
    if (riid == IID_IQualityControl)
    {
        *ppv = static_cast<IQualityControl*>(this);
        AddRef();
        return S_OK;
    }
    *ppv = nullptr;
    return E_NOINTERFACE;
}

STDMETHODIMP_(ULONG) CMirrorCamPin::AddRef()
{
    return m_pFilter->AddRef();
}

STDMETHODIMP_(ULONG) CMirrorCamPin::Release()
{
    return m_pFilter->Release();
}

int CMirrorCamPin::GetCapabilityCount() const
{
    return (int)(sizeof(kCapabilities) / sizeof(kCapabilities[0]));
}

HRESULT CMirrorCamPin::BuildCapabilityMediaType(int index, AM_MEDIA_TYPE* outMt, VIDEO_STREAM_CONFIG_CAPS* outCaps) const
{
    if (index < 0 || index >= GetCapabilityCount() || !outMt)
        return E_INVALIDARG;

    const CapabilitySpec& spec = kCapabilities[index];
    HRESULT hr = InitVideoMediaType(outMt, spec.format, spec.width, spec.height, spec.avgTimePerFrame, true);
    if (FAILED(hr)) return hr;

    if (outCaps)
    {
        memset(outCaps, 0, sizeof(VIDEO_STREAM_CONFIG_CAPS));
        outCaps->guid = FORMAT_VideoInfo;
        outCaps->VideoStandard = 0;
        outCaps->InputSize.cx = spec.width;
        outCaps->InputSize.cy = spec.height;
        outCaps->MinCroppingSize.cx = 160;
        outCaps->MinCroppingSize.cy = 120;
        outCaps->MaxCroppingSize.cx = 1920;
        outCaps->MaxCroppingSize.cy = 1080;
        outCaps->CropGranularityX = 2;
        outCaps->CropGranularityY = 2;
        outCaps->CropAlignX = 0;
        outCaps->CropAlignY = 0;
        outCaps->MinOutputSize.cx = 160;
        outCaps->MinOutputSize.cy = 120;
        outCaps->MaxOutputSize.cx = 1920;
        outCaps->MaxOutputSize.cy = 1080;
        outCaps->OutputGranularityX = 2;
        outCaps->OutputGranularityY = 2;
        outCaps->StretchTapsX = 1;
        outCaps->StretchTapsY = 1;
        outCaps->ShrinkTapsX = 1;
        outCaps->ShrinkTapsY = 1;
        outCaps->MinFrameInterval = 166666LL;  // 60 fps
        outCaps->MaxFrameInterval = 666666LL;  // 15 fps
        uint32_t minBytes = CalculateOutputFrameBytes(spec.format, 160, 120);
        uint32_t maxBytes = CalculateOutputFrameBytes(spec.format, 1920, 1080);
        outCaps->MinBitsPerSecond = (LONG)(minBytes * 8u * 15u);
        outCaps->MaxBitsPerSecond = (LONG)((uint64_t)maxBytes * 8ull * 60ull);
    }
    return S_OK;
}

HRESULT CMirrorCamPin::GetPreferredMediaType(int index, AM_MEDIA_TYPE* outMt)
{
    if (!outMt) return E_POINTER;
    EnterCriticalSection(&m_pinLock);
    HRESULT hr = E_INVALIDARG;
    if (index == 0)
    {
        hr = CopyMediaTypeFields(outMt, &m_mt);
    }
    else if (index >= 1 && index <= GetCapabilityCount())
    {
        hr = BuildCapabilityMediaType(index - 1, outMt, nullptr);
    }
    LeaveCriticalSection(&m_pinLock);
    return hr;
}

bool CMirrorCamPin::CheckMediaTypeAcceptable(
    const AM_MEDIA_TYPE* pmt,
    OutputVideoFormat* outFmt,
    int* outW,
    int* outH,
    bool* outBottomUp,
    REFERENCE_TIME* outAvgTime) const
{
    if (!pmt) return false;
    if (pmt->majortype != MEDIATYPE_Video) return false;
    if (pmt->formattype != FORMAT_VideoInfo) return false;
    if (!pmt->pbFormat || pmt->cbFormat < sizeof(VIDEOINFOHEADER)) return false;

    OutputVideoFormat fmt;
    if (pmt->subtype == MEDIASUBTYPE_NV12) fmt = OutputFormat_NV12;
    else if (pmt->subtype == MEDIASUBTYPE_YUY2) fmt = OutputFormat_YUY2;
    else if (pmt->subtype == MEDIASUBTYPE_RGB24) fmt = OutputFormat_RGB24;
    else return false;

    const VIDEOINFOHEADER* vih = reinterpret_cast<const VIDEOINFOHEADER*>(pmt->pbFormat);
    int w = (int)vih->bmiHeader.biWidth;
    int rawH = (int)vih->bmiHeader.biHeight;
    int absH = (rawH < 0) ? -rawH : rawH;

    if (w < 160 || w > 1920 || (w & 1) != 0) return false;
    if (absH < 120 || absH > 1080 || (absH & 1) != 0) return false;

    bool bottomUp = (fmt == OutputFormat_RGB24) ? (rawH >= 0) : false;
    REFERENCE_TIME avg = vih->AvgTimePerFrame;
    if (avg < 100000LL || avg > 2000000LL) avg = 333333LL;

    if (outFmt) *outFmt = fmt;
    if (outW) *outW = w;
    if (outH) *outH = absH;
    if (outBottomUp) *outBottomUp = bottomUp;
    if (outAvgTime) *outAvgTime = avg;
    return true;
}

HRESULT CMirrorCamPin::CompleteConnectWithMediaType(IPin* pReceivePin, IMemInputPin* pMemInput, const AM_MEDIA_TYPE* pmt)
{
    OutputVideoFormat fmt;
    int w = 1280, h = 720;
    bool bottomUp = true;
    REFERENCE_TIME avg = 333333LL;
    if (!CheckMediaTypeAcceptable(pmt, &fmt, &w, &h, &bottomUp, &avg))
        return VFW_E_TYPE_NOT_ACCEPTED;

    AM_MEDIA_TYPE normalized;
    HRESULT hr = InitVideoMediaType(&normalized, fmt, w, h, avg, bottomUp);
    if (FAILED(hr)) return hr;

    hr = pReceivePin->ReceiveConnection(static_cast<IPin*>(this), &normalized);
    if (FAILED(hr))
    {
        FreeMediaTypeFields(normalized);
        return hr;
    }

    IMemAllocator* pAlloc = nullptr;
    hr = pMemInput->GetAllocator(&pAlloc);
    if (FAILED(hr) || pAlloc == nullptr)
    {
        pAlloc = new CSimpleMemAllocator();
        if (!pAlloc)
        {
            pReceivePin->Disconnect();
            FreeMediaTypeFields(normalized);
            return E_OUTOFMEMORY;
        }
    }

    ALLOCATOR_PROPERTIES req, actual;
    memset(&req, 0, sizeof(req));
    memset(&actual, 0, sizeof(actual));
    pMemInput->GetAllocatorRequirements(&req);
    if (req.cBuffers < 4) req.cBuffers = 4;
    LONG minSampleBytes = (LONG)CalculateOutputFrameBytes(fmt, w, h);
    if (req.cbBuffer < minSampleBytes) req.cbBuffer = minSampleBytes;
    if (req.cbAlign < 16) req.cbAlign = 16;
    if (req.cbPrefix < 0) req.cbPrefix = 0;

    hr = pAlloc->SetProperties(&req, &actual);
    if (FAILED(hr))
    {
        pAlloc->Release();
        pAlloc = new CSimpleMemAllocator();
        hr = pAlloc->SetProperties(&req, &actual);
    }

    if (SUCCEEDED(hr))
    {
        hr = pMemInput->NotifyAllocator(pAlloc, FALSE);
    }

    if (FAILED(hr))
    {
        pAlloc->Release();
        pReceivePin->Disconnect();
        FreeMediaTypeFields(normalized);
        return hr;
    }

    FreeMediaTypeFields(m_mt);
    m_mt = normalized;

    m_pConnectedPin = pReceivePin;
    m_pConnectedPin->AddRef();

    m_pInputPin = pMemInput;
    m_pInputPin->AddRef();

    m_pAllocator = pAlloc; // Takes ownership of reference
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::Connect(IPin* pReceivePin, const AM_MEDIA_TYPE* pmt)
{
    if (!pReceivePin) return E_POINTER;
    if (m_pFilter->GetCurrentStateSafe() != State_Stopped)
        return VFW_E_NOT_STOPPED;

    EnterCriticalSection(&m_pinLock);
    if (m_pConnectedPin != nullptr)
    {
        LeaveCriticalSection(&m_pinLock);
        return VFW_E_ALREADY_CONNECTED;
    }

    IMemInputPin* pMemInput = nullptr;
    HRESULT hr = pReceivePin->QueryInterface(IID_IMemInputPin, reinterpret_cast<void**>(&pMemInput));
    if (FAILED(hr) || !pMemInput)
    {
        LeaveCriticalSection(&m_pinLock);
        return VFW_E_NO_TRANSPORT;
    }

    HRESULT finalHr = VFW_E_NO_ACCEPTABLE_TYPES;

    // 1. If caller gave a complete acceptable media type, try it directly first
    if (pmt != nullptr && pmt->formattype == FORMAT_VideoInfo && pmt->pbFormat != nullptr)
    {
        if (pmt->majortype != GUID_NULL && pmt->majortype != MEDIATYPE_Video)
        {
            pMemInput->Release();
            LeaveCriticalSection(&m_pinLock);
            return VFW_E_TYPE_NOT_ACCEPTED;
        }
        finalHr = CompleteConnectWithMediaType(pReceivePin, pMemInput, pmt);
    }
    else
    {
        // 2. Try our active/preferred media type first, then each capability matching any partial pmt filter
        int totalCandidates = GetCapabilityCount() + 1;
        for (int i = 0; i < totalCandidates; ++i)
        {
            AM_MEDIA_TYPE candidate;
            memset(&candidate, 0, sizeof(candidate));
            if (i == 0)
            {
                CopyMediaTypeFields(&candidate, &m_mt);
            }
            else
            {
                BuildCapabilityMediaType(i - 1, &candidate, nullptr);
            }

            bool matchesPartial = true;
            if (pmt != nullptr)
            {
                if (pmt->majortype != GUID_NULL && pmt->majortype != candidate.majortype)
                    matchesPartial = false;
                if (pmt->subtype != GUID_NULL && pmt->subtype != candidate.subtype)
                    matchesPartial = false;
                if (pmt->formattype != GUID_NULL && pmt->formattype != candidate.formattype)
                    matchesPartial = false;
            }

            if (matchesPartial)
            {
                finalHr = CompleteConnectWithMediaType(pReceivePin, pMemInput, &candidate);
                FreeMediaTypeFields(candidate);
                if (SUCCEEDED(finalHr))
                    break;
            }
            else
            {
                FreeMediaTypeFields(candidate);
            }
        }
    }

    pMemInput->Release();
    LeaveCriticalSection(&m_pinLock);
    return finalHr;
}

STDMETHODIMP CMirrorCamPin::ReceiveConnection(IPin* pConnector, const AM_MEDIA_TYPE* pmt)
{
    (void)pConnector; (void)pmt;
    return E_UNEXPECTED; // Output pin does not accept inbound connections
}

STDMETHODIMP CMirrorCamPin::Disconnect()
{
    if (m_pFilter->GetCurrentStateSafe() != State_Stopped)
        return VFW_E_NOT_STOPPED;

    EnterCriticalSection(&m_pinLock);
    if (!m_pConnectedPin)
    {
        LeaveCriticalSection(&m_pinLock);
        return S_FALSE;
    }

    if (m_pAllocator)
    {
        m_pAllocator->Decommit();
        m_pAllocator->Release();
        m_pAllocator = nullptr;
    }
    if (m_pInputPin)
    {
        m_pInputPin->Release();
        m_pInputPin = nullptr;
    }
    m_pConnectedPin->Release();
    m_pConnectedPin = nullptr;
    LeaveCriticalSection(&m_pinLock);
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::ConnectedTo(IPin** pPin)
{
    if (!pPin) return E_POINTER;
    EnterCriticalSection(&m_pinLock);
    if (!m_pConnectedPin)
    {
        *pPin = nullptr;
        LeaveCriticalSection(&m_pinLock);
        return VFW_E_NOT_CONNECTED;
    }
    *pPin = m_pConnectedPin;
    m_pConnectedPin->AddRef();
    LeaveCriticalSection(&m_pinLock);
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::ConnectionMediaType(AM_MEDIA_TYPE* pmt)
{
    if (!pmt) return E_POINTER;
    EnterCriticalSection(&m_pinLock);
    if (!m_pConnectedPin)
    {
        memset(pmt, 0, sizeof(AM_MEDIA_TYPE));
        LeaveCriticalSection(&m_pinLock);
        return VFW_E_NOT_CONNECTED;
    }
    HRESULT hr = CopyMediaTypeFields(pmt, &m_mt);
    LeaveCriticalSection(&m_pinLock);
    return hr;
}

STDMETHODIMP CMirrorCamPin::QueryPinInfo(PIN_INFO* pInfo)
{
    if (!pInfo) return E_POINTER;
    pInfo->pFilter = static_cast<IBaseFilter*>(m_pFilter);
    pInfo->pFilter->AddRef();
    pInfo->dir = PINDIR_OUTPUT;
    wcscpy_s(pInfo->achName, MAX_PIN_NAME, L"Capture");
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::QueryDirection(PIN_DIRECTION* pPinDir)
{
    if (!pPinDir) return E_POINTER;
    *pPinDir = PINDIR_OUTPUT;
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::QueryId(LPWSTR* Id)
{
    if (!Id) return E_POINTER;
    const wchar_t* name = L"Capture";
    size_t cb = (wcslen(name) + 1) * sizeof(wchar_t);
    *Id = reinterpret_cast<LPWSTR>(CoTaskMemAlloc(cb));
    if (!*Id) return E_OUTOFMEMORY;
    memcpy(*Id, name, cb);
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::QueryAccept(const AM_MEDIA_TYPE* pmt)
{
    return CheckMediaTypeAcceptable(pmt, nullptr, nullptr, nullptr, nullptr, nullptr) ? S_OK : S_FALSE;
}

STDMETHODIMP CMirrorCamPin::EnumMediaTypes(IEnumMediaTypes** ppEnum)
{
    if (!ppEnum) return E_POINTER;
    *ppEnum = new CEnumMediaTypes(this, 0);
    return (*ppEnum) ? S_OK : E_OUTOFMEMORY;
}

STDMETHODIMP CMirrorCamPin::QueryInternalConnections(IPin** apPin, ULONG* nPin)
{
    (void)apPin; (void)nPin;
    return E_NOTIMPL;
}

STDMETHODIMP CMirrorCamPin::EndOfStream() { return E_UNEXPECTED; }
STDMETHODIMP CMirrorCamPin::BeginFlush() { return E_UNEXPECTED; }
STDMETHODIMP CMirrorCamPin::EndFlush() { return E_UNEXPECTED; }
STDMETHODIMP CMirrorCamPin::NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) { return S_OK; }

// IAMStreamConfig
STDMETHODIMP CMirrorCamPin::SetFormat(AM_MEDIA_TYPE* pmt)
{
    if (m_pFilter->GetCurrentStateSafe() != State_Stopped)
        return VFW_E_WRONG_STATE;

    EnterCriticalSection(&m_pinLock);
    if (pmt == nullptr)
    {
        // Reset to default 1280x720@30 NV12
        FreeMediaTypeFields(m_mt);
        InitVideoMediaType(&m_mt, OutputFormat_NV12, 1280, 720, 333333LL, true);
        m_hasCustomFormat = false;
        LeaveCriticalSection(&m_pinLock);
        return S_OK;
    }

    OutputVideoFormat fmt;
    int w = 0, h = 0;
    bool bottomUp = true;
    REFERENCE_TIME avg = 333333LL;
    if (!CheckMediaTypeAcceptable(pmt, &fmt, &w, &h, &bottomUp, &avg))
    {
        LeaveCriticalSection(&m_pinLock);
        return VFW_E_INVALIDMEDIATYPE;
    }

    AM_MEDIA_TYPE normalized;
    HRESULT hr = InitVideoMediaType(&normalized, fmt, w, h, avg, bottomUp);
    if (FAILED(hr))
    {
        LeaveCriticalSection(&m_pinLock);
        return hr;
    }

    if (m_pConnectedPin != nullptr)
    {
        if (m_pConnectedPin->QueryAccept(&normalized) != S_OK)
        {
            FreeMediaTypeFields(normalized);
            LeaveCriticalSection(&m_pinLock);
            return VFW_E_INVALIDMEDIATYPE;
        }
    }

    FreeMediaTypeFields(m_mt);
    m_mt = normalized;
    m_hasCustomFormat = true;
    LeaveCriticalSection(&m_pinLock);
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::GetFormat(AM_MEDIA_TYPE** ppmt)
{
    if (!ppmt) return E_POINTER;
    EnterCriticalSection(&m_pinLock);
    *ppmt = CloneMediaTypePtr(&m_mt);
    LeaveCriticalSection(&m_pinLock);
    return (*ppmt) ? S_OK : E_OUTOFMEMORY;
}

STDMETHODIMP CMirrorCamPin::GetNumberOfCapabilities(int* piCount, int* piSize)
{
    if (!piCount || !piSize) return E_POINTER;
    *piCount = GetCapabilityCount();
    *piSize = (int)sizeof(VIDEO_STREAM_CONFIG_CAPS);
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::GetStreamCaps(int iIndex, AM_MEDIA_TYPE** ppmt, BYTE* pSCC)
{
    if (!ppmt || !pSCC) return E_POINTER;
    if (iIndex < 0 || iIndex >= GetCapabilityCount()) return S_FALSE;

    AM_MEDIA_TYPE temp;
    memset(&temp, 0, sizeof(temp));
    HRESULT hr = BuildCapabilityMediaType(iIndex, &temp, reinterpret_cast<VIDEO_STREAM_CONFIG_CAPS*>(pSCC));
    if (FAILED(hr)) return hr;

    *ppmt = CloneMediaTypePtr(&temp);
    FreeMediaTypeFields(temp);
    return (*ppmt) ? S_OK : E_OUTOFMEMORY;
}

// IKsPropertySet
STDMETHODIMP CMirrorCamPin::Set(REFGUID, DWORD, LPVOID, DWORD, LPVOID, DWORD)
{
    return E_NOTIMPL;
}

STDMETHODIMP CMirrorCamPin::Get(
    REFGUID guidPropSet,
    DWORD dwPropID,
    LPVOID pInstanceData,
    DWORD cbInstanceData,
    LPVOID pPropData,
    DWORD cbPropData,
    DWORD* pcbReturned)
{
    (void)pInstanceData; (void)cbInstanceData;
    if (guidPropSet != AMPROPSETID_Pin)
        return E_PROP_SET_UNSUPPORTED;
    if (dwPropID != AMPROPERTY_PIN_CATEGORY)
        return E_PROP_ID_UNSUPPORTED;
    if (pPropData == nullptr && pcbReturned == nullptr)
        return E_POINTER;
    if (pcbReturned)
        *pcbReturned = sizeof(GUID);
    if (pPropData == nullptr)
        return S_OK;
    if (cbPropData < sizeof(GUID))
        return E_UNEXPECTED;

    *reinterpret_cast<GUID*>(pPropData) = PIN_CATEGORY_CAPTURE;
    return S_OK;
}

STDMETHODIMP CMirrorCamPin::QuerySupported(REFGUID guidPropSet, DWORD dwPropID, DWORD* pTypeSupport)
{
    if (guidPropSet != AMPROPSETID_Pin)
        return E_PROP_SET_UNSUPPORTED;
    if (dwPropID != AMPROPERTY_PIN_CATEGORY)
        return E_PROP_ID_UNSUPPORTED;
    if (pTypeSupport)
        *pTypeSupport = KSPROPERTY_SUPPORT_GET;
    return S_OK;
}

// IQualityControl
STDMETHODIMP CMirrorCamPin::Notify(IBaseFilter*, Quality) { return S_OK; }
STDMETHODIMP CMirrorCamPin::SetSink(IQualityControl*) { return S_OK; }

HRESULT CMirrorCamPin::OnActive()
{
    EnterCriticalSection(&m_pinLock);
    if (!m_pConnectedPin || !m_pAllocator || !m_pInputPin)
    {
        LeaveCriticalSection(&m_pinLock);
        return S_OK; // Unconnected pin succeeds quietly
    }
    if (m_hThread != NULL)
    {
        LeaveCriticalSection(&m_pinLock);
        return S_OK;
    }

    HRESULT hr = m_pAllocator->Commit();
    if (FAILED(hr))
    {
        LeaveCriticalSection(&m_pinLock);
        return hr;
    }

    ResetEvent(m_hStopEvent);
    m_shmReader.OnStreamStart();
    m_hThread = CreateThread(NULL, 0, PushThreadProc, this, 0, NULL);
    if (m_hThread == NULL)
    {
        m_shmReader.OnStreamStop();
        m_pAllocator->Decommit();
        LeaveCriticalSection(&m_pinLock);
        return HRESULT_FROM_WIN32(GetLastError());
    }
    LeaveCriticalSection(&m_pinLock);
    return S_OK;
}

HRESULT CMirrorCamPin::OnInactive()
{
    HANDLE hThreadToJoin = NULL;
    IMemAllocator* pAllocToDecommit = nullptr;

    EnterCriticalSection(&m_pinLock);
    SetEvent(m_hStopEvent);
    if (m_pAllocator)
    {
        pAllocToDecommit = m_pAllocator;
        pAllocToDecommit->AddRef();
        // Decommit wakes any blocked GetBuffer immediately
        pAllocToDecommit->Decommit();
    }
    hThreadToJoin = m_hThread;
    m_hThread = NULL;
    LeaveCriticalSection(&m_pinLock);

    if (hThreadToJoin != NULL)
    {
        WaitForSingleObject(hThreadToJoin, 5000);
        CloseHandle(hThreadToJoin);
    }

    m_shmReader.OnStreamStop();

    if (pAllocToDecommit)
    {
        pAllocToDecommit->Release();
    }
    return S_OK;
}

DWORD WINAPI CMirrorCamPin::PushThreadProc(LPVOID lpParam)
{
    CMirrorCamPin* self = reinterpret_cast<CMirrorCamPin*>(lpParam);
    self->PushLoop();
    return 0;
}

void CMirrorCamPin::PushLoop()
{
    CoInitializeEx(NULL, COINIT_MULTITHREADED);

    OutputVideoFormat outFmt = OutputFormat_NV12;
    int outW = 1280;
    int outH = 720;
    bool rgbBottomUp = true;
    REFERENCE_TIME avgFrame100ns = 333333LL;
    IMemAllocator* pAlloc = nullptr;
    IMemInputPin* pInput = nullptr;

    EnterCriticalSection(&m_pinLock);
    CheckMediaTypeAcceptable(&m_mt, &outFmt, &outW, &outH, &rgbBottomUp, &avgFrame100ns);
    if (m_pAllocator) { pAlloc = m_pAllocator; pAlloc->AddRef(); }
    if (m_pInputPin)  { pInput = m_pInputPin;  pInput->AddRef(); }
    LeaveCriticalSection(&m_pinLock);

    uint32_t frameBytes = CalculateOutputFrameBytes(outFmt, outW, outH);
    uint8_t* standbyScratch = reinterpret_cast<uint8_t*>(VirtualAlloc(NULL, (size_t)outW * outH * 4, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));

    LARGE_INTEGER qpcFreq, qpcStart;
    QueryPerformanceFrequency(&qpcFreq);
    QueryPerformanceCounter(&qpcStart);

    uint64_t frameIndex = 0;
    REFERENCE_TIME lastStopRt = 0;

    while (WaitForSingleObject(m_hStopEvent, 0) != WAIT_OBJECT_0)
    {
        if (m_pFilter->GetCurrentStateSafe() != State_Running)
        {
            if (!m_shmReader.WaitNextTickOrStop(m_hStopEvent, 10))
                break;
            QueryPerformanceCounter(&qpcStart);
            frameIndex = 0;
            lastStopRt = 0;
            continue;
        }

        if (!pAlloc || !pInput)
            break;

        IMediaSample* pSample = nullptr;
        HRESULT hr = pAlloc->GetBuffer(&pSample, NULL, NULL, 0);
        if (FAILED(hr) || !pSample)
        {
            if (WaitForSingleObject(m_hStopEvent, 5) == WAIT_OBJECT_0)
                break;
            continue;
        }

        BYTE* dstPtr = nullptr;
        if (SUCCEEDED(pSample->GetPointer(&dstPtr)) && dstPtr != nullptr && (uint32_t)pSample->GetSize() >= frameBytes)
        {
            uint64_t shmFrame = 0;
            int64_t shmTs = 0;
            bool gotLive = m_shmReader.TryReadAndConvertFrame(
                dstPtr, outW, outH, outFmt, rgbBottomUp, &shmFrame, &shmTs);

            if (!gotLive && standbyScratch != nullptr)
            {
                RenderStandbyFrame(standbyScratch, dstPtr, outW, outH, outFmt, rgbBottomUp, frameIndex);
            }

            pSample->SetActualDataLength((LONG)frameBytes);
            pSample->SetSyncPoint(TRUE);
            pSample->SetDiscontinuity(frameIndex == 0 ? TRUE : FALSE);

            REFERENCE_TIME rtStart = (REFERENCE_TIME)(frameIndex * (uint64_t)avgFrame100ns);
            REFERENCE_TIME clockRt = 0;
            if (SUCCEEDED(m_pFilter->GetStreamTimeSafe(&clockRt)) && clockRt >= lastStopRt)
            {
                rtStart = clockRt;
            }
            else if (lastStopRt > rtStart)
            {
                rtStart = lastStopRt;
            }
            REFERENCE_TIME rtStop = rtStart + avgFrame100ns;
            lastStopRt = rtStop;

            pSample->SetTime(&rtStart, &rtStop);
            LONGLONG mtStart = (LONGLONG)frameIndex;
            LONGLONG mtEnd   = (LONGLONG)(frameIndex + 1);
            pSample->SetMediaTime(&mtStart, &mtEnd);

            hr = pInput->Receive(pSample);
            pSample->Release();

            if (hr != S_OK && hr != S_FALSE)
            {
                // Downstream rejected or stopped streaming
                if (WaitForSingleObject(m_hStopEvent, 10) == WAIT_OBJECT_0)
                    break;
            }
        }
        else
        {
            pSample->Release();
        }

        frameIndex++;

        // High-precision QPC frame pacing matching negotiated AvgTimePerFrame
        LARGE_INTEGER qpcNow;
        QueryPerformanceCounter(&qpcNow);
        int64_t elapsed100ns = ((qpcNow.QuadPart - qpcStart.QuadPart) * 10000000LL) / qpcFreq.QuadPart;
        int64_t target100ns  = (int64_t)(frameIndex * (uint64_t)avgFrame100ns);
        if (target100ns > elapsed100ns)
        {
            DWORD sleepMs = (DWORD)((target100ns - elapsed100ns) / 10000LL);
            if (sleepMs > 0)
            {
                if (sleepMs > 100) sleepMs = 100;
                if (!m_shmReader.WaitNextTickOrStop(m_hStopEvent, sleepMs))
                    break;
            }
        }
        else if ((elapsed100ns - target100ns) > avgFrame100ns * 4)
        {
            // Resync pacing baseline if thread was suspended/delayed
            qpcStart.QuadPart = qpcNow.QuadPart - (LONGLONG)((target100ns * qpcFreq.QuadPart) / 10000000LL);
        }
    }

    if (standbyScratch) VirtualFree(standbyScratch, 0, MEM_RELEASE);
    if (pInput) pInput->Release();
    if (pAlloc) pAlloc->Release();
    CoUninitialize();
}

// ============================================================================
// CMirrorCamFilter Implementation
// ============================================================================

CMirrorCamFilter::CMirrorCamFilter()
    : m_refCount(1)
    , m_state(State_Stopped)
    , m_pGraph(nullptr)
    , m_pClock(nullptr)
    , m_tStart(0)
    , m_pPin(nullptr)
{
    InterlockedIncrement(&g_dllLockCount);
    InitializeCriticalSection(&m_stateLock);
    wcscpy_s(m_filterName, 128, kMirrorCamFriendlyName);
    m_pPin = new CMirrorCamPin(this);
}

CMirrorCamFilter::~CMirrorCamFilter()
{
    Stop();
    delete m_pPin;
    m_pPin = nullptr;
    if (m_pClock)
    {
        m_pClock->Release();
        m_pClock = nullptr;
    }
    DeleteCriticalSection(&m_stateLock);
    InterlockedDecrement(&g_dllLockCount);
}

STDMETHODIMP CMirrorCamFilter::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    if (riid == IID_IUnknown || riid == IID_IPersist || riid == IID_IMediaFilter || riid == IID_IBaseFilter)
    {
        *ppv = static_cast<IBaseFilter*>(this);
        AddRef();
        return S_OK;
    }
    if (riid == IID_IAMFilterMiscFlags)
    {
        *ppv = static_cast<IAMFilterMiscFlags*>(this);
        AddRef();
        return S_OK;
    }
    if (riid == IID_IAMVideoProcAmp)
    {
        *ppv = static_cast<IAMVideoProcAmp*>(this);
        AddRef();
        return S_OK;
    }
    *ppv = nullptr;
    return E_NOINTERFACE;
}

STDMETHODIMP_(ULONG) CMirrorCamFilter::AddRef()
{
    return (ULONG)InterlockedIncrement(&m_refCount);
}

STDMETHODIMP_(ULONG) CMirrorCamFilter::Release()
{
    LONG c = InterlockedDecrement(&m_refCount);
    if (c == 0)
    {
        delete this;
        return 0;
    }
    return (ULONG)c;
}

STDMETHODIMP CMirrorCamFilter::GetClassID(CLSID* pClassID)
{
    if (!pClassID) return E_POINTER;
    *pClassID = CLSID_MirrorCameraVirtualCam;
    return S_OK;
}

FILTER_STATE CMirrorCamFilter::GetCurrentStateSafe()
{
    EnterCriticalSection(&m_stateLock);
    FILTER_STATE s = m_state;
    LeaveCriticalSection(&m_stateLock);
    return s;
}

HRESULT CMirrorCamFilter::GetStreamTimeSafe(REFERENCE_TIME* outStreamTime)
{
    if (!outStreamTime) return E_POINTER;
    EnterCriticalSection(&m_stateLock);
    if (!m_pClock || m_state != State_Running)
    {
        LeaveCriticalSection(&m_stateLock);
        return VFW_E_NO_CLOCK;
    }
    IReferenceClock* clk = m_pClock;
    clk->AddRef();
    REFERENCE_TIME tStart = m_tStart;
    LeaveCriticalSection(&m_stateLock);

    REFERENCE_TIME now = 0;
    HRESULT hr = clk->GetTime(&now);
    clk->Release();
    if (SUCCEEDED(hr))
    {
        *outStreamTime = (now >= tStart) ? (now - tStart) : 0;
    }
    return hr;
}

STDMETHODIMP CMirrorCamFilter::Stop()
{
    EnterCriticalSection(&m_stateLock);
    m_state = State_Stopped;
    LeaveCriticalSection(&m_stateLock);

    // Join worker thread outside m_stateLock to prevent any lock-order inversion
    if (m_pPin)
    {
        m_pPin->OnInactive();
    }
    return S_OK;
}

STDMETHODIMP CMirrorCamFilter::Pause()
{
    EnterCriticalSection(&m_stateLock);
    bool wasStopped = (m_state == State_Stopped);
    m_state = State_Paused;
    LeaveCriticalSection(&m_stateLock);

    if (wasStopped && m_pPin)
    {
        HRESULT hr = m_pPin->OnActive();
        if (FAILED(hr))
        {
            EnterCriticalSection(&m_stateLock);
            m_state = State_Stopped;
            LeaveCriticalSection(&m_stateLock);
            return hr;
        }
    }
    return S_OK;
}

STDMETHODIMP CMirrorCamFilter::Run(REFERENCE_TIME tStart)
{
    EnterCriticalSection(&m_stateLock);
    bool wasStopped = (m_state == State_Stopped);
    m_tStart = tStart;
    m_state = State_Running;
    LeaveCriticalSection(&m_stateLock);

    if (wasStopped && m_pPin)
    {
        HRESULT hr = m_pPin->OnActive();
        if (FAILED(hr))
        {
            EnterCriticalSection(&m_stateLock);
            m_state = State_Stopped;
            LeaveCriticalSection(&m_stateLock);
            return hr;
        }
    }
    return S_OK;
}

STDMETHODIMP CMirrorCamFilter::GetState(DWORD dwMilliSecsTimeout, FILTER_STATE* State)
{
    (void)dwMilliSecsTimeout;
    if (!State) return E_POINTER;
    EnterCriticalSection(&m_stateLock);
    *State = m_state;
    LeaveCriticalSection(&m_stateLock);
    // Live capture push sources return VFW_S_CANT_CUE while paused so FilterGraph transitions cleanly
    if (*State == State_Paused)
        return VFW_S_CANT_CUE;
    return S_OK;
}

STDMETHODIMP CMirrorCamFilter::SetSyncSource(IReferenceClock* pClock)
{
    EnterCriticalSection(&m_stateLock);
    if (m_pClock) m_pClock->Release();
    m_pClock = pClock;
    if (m_pClock) m_pClock->AddRef();
    LeaveCriticalSection(&m_stateLock);
    return S_OK;
}

STDMETHODIMP CMirrorCamFilter::GetSyncSource(IReferenceClock** pClock)
{
    if (!pClock) return E_POINTER;
    EnterCriticalSection(&m_stateLock);
    *pClock = m_pClock;
    if (*pClock) (*pClock)->AddRef();
    LeaveCriticalSection(&m_stateLock);
    return S_OK;
}

STDMETHODIMP CMirrorCamFilter::EnumPins(IEnumPins** ppEnum)
{
    if (!ppEnum) return E_POINTER;
    *ppEnum = new CEnumPins(this, 0);
    return (*ppEnum) ? S_OK : E_OUTOFMEMORY;
}

STDMETHODIMP CMirrorCamFilter::FindPin(LPCWSTR Id, IPin** ppPin)
{
    if (!Id || !ppPin) return E_POINTER;
    if (_wcsicmp(Id, L"Capture") == 0 || _wcsicmp(Id, L"Out") == 0 || _wcsicmp(Id, L"0") == 0)
    {
        *ppPin = static_cast<IPin*>(m_pPin);
        (*ppPin)->AddRef();
        return S_OK;
    }
    *ppPin = nullptr;
    return VFW_E_NOT_FOUND;
}

STDMETHODIMP CMirrorCamFilter::QueryFilterInfo(FILTER_INFO* pInfo)
{
    if (!pInfo) return E_POINTER;
    EnterCriticalSection(&m_stateLock);
    wcscpy_s(pInfo->achName, MAX_FILTER_NAME, m_filterName);
    pInfo->pGraph = m_pGraph;
    if (pInfo->pGraph) pInfo->pGraph->AddRef();
    LeaveCriticalSection(&m_stateLock);
    return S_OK;
}

STDMETHODIMP CMirrorCamFilter::JoinFilterGraph(IFilterGraph* pGraph, LPCWSTR pName)
{
    EnterCriticalSection(&m_stateLock);
    m_pGraph = pGraph; // Do NOT AddRef per DirectShow specification
    if (pName)
        wcscpy_s(m_filterName, 128, pName);
    else
        wcscpy_s(m_filterName, 128, kMirrorCamFriendlyName);
    LeaveCriticalSection(&m_stateLock);
    return S_OK;
}

STDMETHODIMP CMirrorCamFilter::QueryVendorInfo(LPWSTR* pVendorInfo)
{
    if (!pVendorInfo) return E_POINTER;
    const wchar_t* vendor = L"MirrorCamera Studio";
    size_t cb = (wcslen(vendor) + 1) * sizeof(wchar_t);
    *pVendorInfo = reinterpret_cast<LPWSTR>(CoTaskMemAlloc(cb));
    if (!*pVendorInfo) return E_OUTOFMEMORY;
    memcpy(*pVendorInfo, vendor, cb);
    return S_OK;
}

STDMETHODIMP_(ULONG) CMirrorCamFilter::GetMiscFlags()
{
    return AM_FILTER_MISC_FLAGS_IS_SOURCE;
}

// IAMVideoProcAmp stub
STDMETHODIMP CMirrorCamFilter::GetRange(LONG, LONG*, LONG*, LONG*, LONG*, LONG*) { return E_PROP_ID_UNSUPPORTED; }
STDMETHODIMP CMirrorCamFilter::Set(LONG, LONG, LONG) { return E_PROP_ID_UNSUPPORTED; }
STDMETHODIMP CMirrorCamFilter::Get(LONG, LONG*, LONG*) { return E_PROP_ID_UNSUPPORTED; }

// ============================================================================
// CMirrorCamClassFactory Implementation
// ============================================================================

CMirrorCamClassFactory::CMirrorCamClassFactory()
    : m_refCount(1)
{
    InterlockedIncrement(&g_dllLockCount);
}

CMirrorCamClassFactory::~CMirrorCamClassFactory()
{
    InterlockedDecrement(&g_dllLockCount);
}

STDMETHODIMP CMirrorCamClassFactory::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    if (riid == IID_IUnknown || riid == IID_IClassFactory)
    {
        *ppv = static_cast<IClassFactory*>(this);
        AddRef();
        return S_OK;
    }
    *ppv = nullptr;
    return E_NOINTERFACE;
}

STDMETHODIMP_(ULONG) CMirrorCamClassFactory::AddRef()
{
    return (ULONG)InterlockedIncrement(&m_refCount);
}

STDMETHODIMP_(ULONG) CMirrorCamClassFactory::Release()
{
    LONG c = InterlockedDecrement(&m_refCount);
    if (c == 0)
    {
        delete this;
        return 0;
    }
    return (ULONG)c;
}

STDMETHODIMP CMirrorCamClassFactory::CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (pUnkOuter != nullptr)
        return CLASS_E_NOAGGREGATION;

    CMirrorCamFilter* filter = new CMirrorCamFilter();
    if (!filter) return E_OUTOFMEMORY;

    HRESULT hr = filter->QueryInterface(riid, ppv);
    filter->Release();
    return hr;
}

STDMETHODIMP CMirrorCamClassFactory::LockServer(BOOL fLock)
{
    if (fLock)
        InterlockedIncrement(&g_dllLockCount);
    else
        InterlockedDecrement(&g_dllLockCount);
    return S_OK;
}
