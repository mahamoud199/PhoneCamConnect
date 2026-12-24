#pragma once
// PhoneCam Connect DirectShow virtual camera source filter.
// Pure Win32/COM implementation (no dependency on legacy DirectShow BaseClasses / strmbase.lib).
// Reads top-down BGRA32 frames from shared memory "PhoneCamConnectFrame" written by the
// Windows WPF receiver:
//   [int32 width][int32 height][int32 sequence (odd=writing, even=ready)][int32 heartbeatMs][BGRA pixels]
// Outputs MEDIASUBTYPE_RGB32 (bottom-up BI_RGB), MEDIASUBTYPE_YUY2 (top-down 4:2:2),
// or MEDIASUBTYPE_NV12 (top-down 4:2:0) for maximum compatibility and lower memory bandwidth
// across Zoom, Google Meet, Microsoft Teams, OBS Studio, and Discord.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <mmsystem.h>
#include <objbase.h>
#include <dshow.h>
#include <dvdmedia.h>
#include <strmif.h>
#include <uuids.h>
#include <ks.h>
#include <ksmedia.h>
#include <stdint.h>

// {7E3A1C2E-9B4D-4F6A-A1C2-50486F6E6543} ("PhoneC" suffix - keep stable)
extern const GUID CLSID_PhoneCamConnect;

constexpr int PCC_SHM_HEADER_BYTES = 16;
constexpr int PCC_MAX_WIDTH = 1920;
constexpr int PCC_MAX_HEIGHT = 1080;
constexpr size_t PCC_SHM_SIZE = static_cast<size_t>(PCC_SHM_HEADER_BYTES) +
                                static_cast<size_t>(PCC_MAX_WIDTH) * PCC_MAX_HEIGHT * 4;
constexpr const wchar_t* PCC_SHM_NAME = L"PhoneCamConnectFrame";
constexpr const wchar_t* PCC_FILTER_NAME = L"PhoneCam Connect";
constexpr const wchar_t* PCC_PIN_ID = L"Output";
constexpr DWORD PCC_HEARTBEAT_STALE_MS = 3000;

struct PccVideoFormat
{
    int width;
    int height;
    REFERENCE_TIME frameTime; // 100ns units
    GUID subtype;
};

// Standard supported capture formats (RGB32 first for default compat, then YUY2 & NV12).
extern const PccVideoFormat kPccFormats[];
extern const int kPccFormatCount;

// Module lifetime tracking
extern LONG g_cObjects;
extern LONG g_cLocks;
extern HINSTANCE g_hInst;

class CPhoneCamFilter;
class CPhoneCamOutputPin;

class CPhoneCamOutputPin : public IPin,
                           public IAMStreamConfig,
                           public IKsPropertySet,
                           public IQualityControl
{
public:
    explicit CPhoneCamOutputPin(CPhoneCamFilter* pFilter);
    virtual ~CPhoneCamOutputPin();

    // IUnknown (delegated to owning filter)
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
    STDMETHODIMP Set(REFGUID guidPropSet, DWORD dwPropID, LPVOID pInstanceData,
                     DWORD cbInstanceData, LPVOID pPropData, DWORD cbPropData) override;
    STDMETHODIMP Get(REFGUID guidPropSet, DWORD dwPropID, LPVOID pInstanceData,
                     DWORD cbInstanceData, LPVOID pPropData, DWORD cbPropData,
                     DWORD* pcbReturned) override;
    STDMETHODIMP QuerySupported(REFGUID guidPropSet, DWORD dwPropID,
                                DWORD* pTypeSupport) override;

    // IQualityControl
    STDMETHODIMP Notify(IBaseFilter* pSelf, Quality q) override;
    STDMETHODIMP SetSink(IQualityControl* piqc) override;

    // Lifecycle called by CPhoneCamFilter
    HRESULT Active();
    HRESULT Inactive();
    bool IsConnected() const { return m_pConnectedPin != nullptr; }

    // Media type helpers
    static DWORD ComputeSampleSize(int width, int height, const GUID& subtype);
    static HRESULT BuildMediaType(int width, int height, REFERENCE_TIME frameTime, const GUID& subtype, AM_MEDIA_TYPE* pmt);
    static HRESULT AllocateMediaType(int width, int height, REFERENCE_TIME frameTime, const GUID& subtype, AM_MEDIA_TYPE** ppmt);
    static HRESULT ValidateMediaType(const AM_MEDIA_TYPE* pmt, int* outW = nullptr, int* outH = nullptr,
                                     REFERENCE_TIME* outFrameTime = nullptr, GUID* outSubtype = nullptr);
    HRESULT GetFormatByIndex(int iIndex, AM_MEDIA_TYPE** ppmt) const;

private:
    static DWORD WINAPI ThreadProc(LPVOID param);
    void RunStreamLoop();
    bool FillSampleFromSharedMemory(BYTE* pDest, int dstW, int dstH, const GUID& subtype, size_t dstSize);
    void FillStandbySample(BYTE* pDest, int dstW, int dstH, const GUID& subtype, size_t dstSize);
    void RenderStandbyBgraTopDown(BYTE* pDest, int dstW, int dstH);
    void ConvertTopDownBgraToOutput(const BYTE* pSrc, int srcW, int srcH,
                                    BYTE* pDest, int dstW, int dstH, const GUID& subtype);
    void EnsureSharedMemoryOpen();
    void CloseSharedMemory();
    HRESULT NegotiateAllocator(IMemInputPin* pMemInputPin, const AM_MEDIA_TYPE* pmt);

    CPhoneCamFilter* m_pFilter;
    CRITICAL_SECTION m_cs;

    IPin* m_pConnectedPin = nullptr;
    IMemInputPin* m_pMemInputPin = nullptr;
    IMemAllocator* m_pAllocator = nullptr;
    AM_MEDIA_TYPE m_mt = {};
    bool m_hasMediaType = false;

    int m_width = 1280;
    int m_height = 720;
    GUID m_subtype = MEDIASUBTYPE_RGB32;
    REFERENCE_TIME m_frameTime = 333333; // ~30 fps in 100ns units

    HANDLE m_hThread = nullptr;
    HANDLE m_hStopEvent = nullptr;
    volatile bool m_bRunning = false;

    HANDLE m_hMap = nullptr;
    const BYTE* m_pView = nullptr;
    ULONGLONG m_lastMapRetryMs = 0;

    BYTE* m_pScratch = nullptr;       // seqlock snapshot buffer (top-down BGRA32)
    size_t m_scratchSize = 0;
    BYTE* m_pScaledBgra = nullptr;    // temp top-down BGRA32 buffer for aspect-preserving scale
    size_t m_scaledBgraSize = 0;

    // Standby cache (rendered once per w/h/subtype instead of 30-60x/sec!)
    BYTE* m_pStandbyCache = nullptr;
    size_t m_standbyCacheSize = 0;
    int m_standbyW = 0;
    int m_standbyH = 0;
    GUID m_standbySubtype = GUID_NULL;

    // Output cache keyed by seqlock sequence (avoids 8.3 MB memcpy + rescale when host > source FPS)
    BYTE* m_pOutputCache = nullptr;
    size_t m_outputCacheSize = 0;
    int m_outputCacheW = 0;
    int m_outputCacheH = 0;
    GUID m_outputCacheSubtype = GUID_NULL;
    LONG m_lastDeliveredSeq = -1;
    bool m_hasOutputCache = false;

    int m_lastSrcW = 0;
    int m_lastSrcH = 0;
    bool m_hasLastGood = false;

    LONGLONG m_frameNumber = 0;
    bool m_firstFrame = true;
};

class CPhoneCamFilter : public IBaseFilter,
                        public IAMFilterMiscFlags
{
public:
    CPhoneCamFilter();
    virtual ~CPhoneCamFilter();

    static HRESULT CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv);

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

    CRITICAL_SECTION* Lock() { return &m_cs; }
    FILTER_STATE State() const { return m_state; }
    CPhoneCamOutputPin* OutputPin() { return m_pPin; }

private:
    LONG m_cRef = 1;
    CRITICAL_SECTION m_cs;
    FILTER_STATE m_state = State_Stopped;
    IReferenceClock* m_pClock = nullptr;
    IFilterGraph* m_pGraph = nullptr;
    wchar_t m_name[MAX_FILTER_NAME] = {};
    CPhoneCamOutputPin* m_pPin = nullptr;
};
