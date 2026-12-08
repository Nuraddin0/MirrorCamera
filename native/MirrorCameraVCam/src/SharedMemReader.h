#pragma once

#include <windows.h>
#include <stdint.h>
#include "PixelConverter.h"

class SharedMemReader
{
public:
    SharedMemReader();
    ~SharedMemReader();

    void OnStreamStart();
    void OnStreamStop();

    // Attempts to read the latest active live frame from Shared Memory and convert into dstBuffer.
    // Returns true if a valid live producer frame was read and converted; false if offline/stale.
    bool TryReadAndConvertFrame(
        uint8_t* dstBuffer,
        int dstWidth,
        int dstHeight,
        OutputVideoFormat dstFormat,
        bool rgbBottomUp,
        uint64_t* outFrameCounter,
        int64_t* outTimestamp100ns);

    // Waits up to timeoutMs on either stopEvent (returns false immediately) or frame/timer wakeup.
    bool WaitNextTickOrStop(HANDLE hStopEvent, DWORD waitMs);

private:
    bool EnsureMapped(bool forceAttempt);
    void CloseMapping();
    void AttachReaderCount();
    void DetachReaderCount();

    CRITICAL_SECTION m_cs;
    HANDLE           m_hMapFile;
    uint8_t*         m_pView;
    bool             m_writableView;
    bool             m_streamActive;
    bool             m_readerCountAttached;
    HANDLE           m_hFrameEvent;
    uint64_t         m_lastOpenAttemptTickMs;
};
