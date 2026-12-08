#include "SharedMemReader.h"
#include "SharedMemProtocol.h"

SharedMemReader::SharedMemReader()
    : m_hMapFile(NULL)
    , m_pView(nullptr)
    , m_writableView(false)
    , m_streamActive(false)
    , m_readerCountAttached(false)
    , m_hFrameEvent(NULL)
    , m_lastOpenAttemptTickMs(0)
{
    InitializeCriticalSection(&m_cs);
}

SharedMemReader::~SharedMemReader()
{
    OnStreamStop();
    DeleteCriticalSection(&m_cs);
}

void SharedMemReader::OnStreamStart()
{
    EnterCriticalSection(&m_cs);
    m_streamActive = true;
    EnsureMapped(true);
    AttachReaderCount();
    LeaveCriticalSection(&m_cs);
}

void SharedMemReader::OnStreamStop()
{
    EnterCriticalSection(&m_cs);
    m_streamActive = false;
    DetachReaderCount();
    CloseMapping();
    if (m_hFrameEvent != NULL)
    {
        CloseHandle(m_hFrameEvent);
        m_hFrameEvent = NULL;
    }
    LeaveCriticalSection(&m_cs);
}

bool SharedMemReader::EnsureMapped(bool forceAttempt)
{
    if (m_pView != nullptr)
        return true;

    uint64_t nowMs = GetTickCount64();
    if (!forceAttempt && m_lastOpenAttemptTickMs != 0 && (nowMs - m_lastOpenAttemptTickMs) < 250ull)
        return false;

    m_lastOpenAttemptTickMs = nowMs;

    // Try read+write first so we can maintain atomic ReaderCount for Studio UI diagnostics;
    // fall back to read-only seamlessly if permissions restrict write access.
    HANDLE hMap = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, kMirrorCamShmName);
    bool writable = true;
    if (hMap == NULL)
    {
        hMap = OpenFileMappingW(FILE_MAP_READ, FALSE, kMirrorCamShmName);
        writable = false;
    }
    if (hMap == NULL)
        return false;

    DWORD mapAccess = writable ? (FILE_MAP_READ | FILE_MAP_WRITE) : FILE_MAP_READ;
    void* view = MapViewOfFile(hMap, mapAccess, 0, 0, kMirrorCamTotalMappingBytes);
    if (view == nullptr)
    {
        CloseHandle(hMap);
        return false;
    }

    m_hMapFile = hMap;
    m_pView = reinterpret_cast<uint8_t*>(view);
    m_writableView = writable;

    if (m_hFrameEvent == NULL)
    {
        m_hFrameEvent = OpenEventW(SYNCHRONIZE, FALSE, kMirrorCamEventName);
    }

    if (m_streamActive)
    {
        AttachReaderCount();
    }
    return true;
}

void SharedMemReader::AttachReaderCount()
{
    if (!m_readerCountAttached && m_pView != nullptr && m_writableView)
    {
        MirrorCamShmHeader* hdr = reinterpret_cast<MirrorCamShmHeader*>(m_pView);
        if (hdr->Magic == kMirrorCamMagic && hdr->Version == kMirrorCamVersion)
        {
            InterlockedIncrement(&hdr->ReaderCount);
            m_readerCountAttached = true;
        }
    }
}

void SharedMemReader::DetachReaderCount()
{
    if (m_readerCountAttached && m_pView != nullptr && m_writableView)
    {
        MirrorCamShmHeader* hdr = reinterpret_cast<MirrorCamShmHeader*>(m_pView);
        if (hdr->Magic == kMirrorCamMagic && hdr->Version == kMirrorCamVersion)
        {
            LONG updated = InterlockedDecrement(&hdr->ReaderCount);
            if (updated < 0)
            {
                InterlockedExchange(&hdr->ReaderCount, 0);
            }
        }
        m_readerCountAttached = false;
    }
}

void SharedMemReader::CloseMapping()
{
    if (m_pView != nullptr)
    {
        UnmapViewOfFile(m_pView);
        m_pView = nullptr;
    }
    if (m_hMapFile != NULL)
    {
        CloseHandle(m_hMapFile);
        m_hMapFile = NULL;
    }
    m_writableView = false;
    m_readerCountAttached = false;
}

bool SharedMemReader::TryReadAndConvertFrame(
    uint8_t* dstBuffer,
    int dstWidth,
    int dstHeight,
    OutputVideoFormat dstFormat,
    bool rgbBottomUp,
    uint64_t* outFrameCounter,
    int64_t* outTimestamp100ns)
{
    EnterCriticalSection(&m_cs);

    if (!EnsureMapped(false))
    {
        LeaveCriticalSection(&m_cs);
        return false;
    }

    MirrorCamShmHeader* hdr = reinterpret_cast<MirrorCamShmHeader*>(m_pView);
    if (hdr->Magic != kMirrorCamMagic || hdr->Version != kMirrorCamVersion)
    {
        LeaveCriticalSection(&m_cs);
        return false;
    }

    if (m_streamActive && !m_readerCountAttached)
    {
        AttachReaderCount();
    }

    LONG prodState = InterlockedCompareExchange(&hdr->ProducerState, 0, 0);
    if (prodState != MirrorCamProducerState_Streaming)
    {
        LeaveCriticalSection(&m_cs);
        return false;
    }

    uint64_t frameCount = hdr->FrameCounter;
    if (frameCount == 0)
    {
        LeaveCriticalSection(&m_cs);
        return false;
    }

    uint64_t nowMs = GetTickCount64();
    uint64_t hbMs  = hdr->HeartbeatTickMs;
    if (hbMs > 0 && nowMs > hbMs && (nowMs - hbMs) > kMirrorCamStaleTimeoutMs)
    {
        LeaveCriticalSection(&m_cs);
        return false;
    }

    uint32_t srcW = hdr->Width;
    uint32_t srcH = hdr->Height;
    uint32_t srcStride = hdr->Stride;
    uint32_t srcFmt = hdr->PixelFormat;

    if (srcW < 16 || srcW > kMirrorCamMaxWidth || srcH < 16 || srcH > kMirrorCamMaxHeight)
    {
        LeaveCriticalSection(&m_cs);
        return false;
    }

    size_t requiredBytes = 0;
    if (srcFmt == MirrorCamPixelFormat_BGRA32)
    {
        if (srcStride < srcW * 4) srcStride = srcW * 4;
        requiredBytes = (size_t)srcStride * srcH;
    }
    else if (srcFmt == MirrorCamPixelFormat_RGB24)
    {
        if (srcStride < srcW * 3) srcStride = srcW * 3;
        requiredBytes = (size_t)srcStride * srcH;
    }
    else if (srcFmt == MirrorCamPixelFormat_YUY2)
    {
        if (srcStride < srcW * 2) srcStride = srcW * 2;
        requiredBytes = (size_t)srcStride * srcH;
    }
    else if (srcFmt == MirrorCamPixelFormat_NV12)
    {
        if (srcStride < srcW) srcStride = srcW;
        requiredBytes = (size_t)srcStride * srcH * 3 / 2;
    }
    else
    {
        LeaveCriticalSection(&m_cs);
        return false;
    }

    LONG slot = InterlockedCompareExchange(&hdr->ActiveSlot, 0, 0);
    uint32_t slotOffset = (slot == 1) ? hdr->Slot1Offset : hdr->Slot0Offset;
    if (slotOffset < kMirrorCamHeaderBytes ||
        requiredBytes > hdr->SlotCapacityBytes ||
        ((size_t)slotOffset + requiredBytes) > kMirrorCamTotalMappingBytes)
    {
        LeaveCriticalSection(&m_cs);
        return false;
    }

    const uint8_t* srcPixels = m_pView + slotOffset;
    int64_t ts100ns = hdr->Timestamp100ns;

    ConvertFrameToOutput(
        srcPixels,
        (int)srcW,
        (int)srcH,
        (int)srcStride,
        srcFmt,
        dstBuffer,
        dstWidth,
        dstHeight,
        dstFormat,
        rgbBottomUp);

    if (outFrameCounter) *outFrameCounter = frameCount;
    if (outTimestamp100ns) *outTimestamp100ns = ts100ns;

    LeaveCriticalSection(&m_cs);
    return true;
}

bool SharedMemReader::WaitNextTickOrStop(HANDLE hStopEvent, DWORD waitMs)
{
    if (hStopEvent == NULL)
        return false;
    if (waitMs == 0)
        return WaitForSingleObject(hStopEvent, 0) != WAIT_OBJECT_0;

    DWORD res = WaitForSingleObject(hStopEvent, waitMs);
    return (res != WAIT_OBJECT_0);
}
