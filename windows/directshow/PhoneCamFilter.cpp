#include "PhoneCamFilter.h"
#include <initguid.h>
#include <new>
#include <algorithm>
#include <cwchar>
#include <cstring>

// Keep the CLSID stable across builds so registered apps keep finding the camera.
// {7E3A1C2E-9B4D-4F6A-A1C2-50486F6E6543}
DEFINE_GUID(CLSID_PhoneCamConnect,
    0x7e3a1c2e, 0x9b4d, 0x4f6a, 0xa1, 0xc2, 0x50, 0x48, 0x6f, 0x6e, 0x65, 0x43);

// RGB32 entries occupy indices 0..5 (default RGB32 1280x720@30 at index 0),
// followed by YUY2 (4:2:2) and NV12 (4:2:0) for apps that prefer lower bandwidth.
const PccVideoFormat kPccFormats[] = {
    { 1280, 720, 333333, MEDIASUBTYPE_RGB32 },
    { 1920, 1080, 333333, MEDIASUBTYPE_RGB32 },
    { 1280, 720, 166667, MEDIASUBTYPE_RGB32 },
    { 1920, 1080, 166667, MEDIASUBTYPE_RGB32 },
    { 640, 480, 333333, MEDIASUBTYPE_RGB32 },
    { 640, 480, 666667, MEDIASUBTYPE_RGB32 },
    { 1280, 720, 333333, MEDIASUBTYPE_YUY2 },
    { 1920, 1080, 333333, MEDIASUBTYPE_YUY2 },
    { 1280, 720, 166667, MEDIASUBTYPE_YUY2 },
    { 1280, 720, 333333, MEDIASUBTYPE_NV12 },
    { 1920, 1080, 333333, MEDIASUBTYPE_NV12 },
    { 1280, 720, 166667, MEDIASUBTYPE_NV12 },
};
const int kPccFormatCount = static_cast<int>(sizeof(kPccFormats) / sizeof(kPccFormats[0]));

LONG g_cObjects = 0;
LONG g_cLocks = 0;
HINSTANCE g_hInst = nullptr;

namespace
{

inline BYTE ClampByte(int v)
{
    if (v < 0) return 0;
    if (v > 255) return 255;
    return static_cast<BYTE>(v);
}

inline int BgraToY(int b, int g, int r)
{
    return ClampByte(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
}

inline int BgraToU(int b, int g, int r)
{
    return ClampByte(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
}

inline int BgraToV(int b, int g, int r)
{
    return ClampByte(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
}

void FreeMediaTypeFields(AM_MEDIA_TYPE* pmt)
{
    if (!pmt) return;
    if (pmt->cbFormat != 0 && pmt->pbFormat != nullptr)
    {
        CoTaskMemFree(pmt->pbFormat);
        pmt->cbFormat = 0;
        pmt->pbFormat = nullptr;
    }
    if (pmt->pUnk != nullptr)
    {
        pmt->pUnk->Release();
        pmt->pUnk = nullptr;
    }
}

HRESULT CopyMediaTypeFields(AM_MEDIA_TYPE* pDest, const AM_MEDIA_TYPE* pSrc)
{
    if (!pDest || !pSrc) return E_POINTER;
    *pDest = *pSrc;
    pDest->pbFormat = nullptr;
    pDest->cbFormat = 0;
    pDest->pUnk = nullptr;

    if (pSrc->cbFormat > 0 && pSrc->pbFormat != nullptr)
    {
        pDest->pbFormat = static_cast<BYTE*>(CoTaskMemAlloc(pSrc->cbFormat));
        if (!pDest->pbFormat) return E_OUTOFMEMORY;
        memcpy(pDest->pbFormat, pSrc->pbFormat, pSrc->cbFormat);
        pDest->cbFormat = pSrc->cbFormat;
    }
    if (pSrc->pUnk != nullptr)
    {
        pDest->pUnk = pSrc->pUnk;
        pDest->pUnk->AddRef();
    }
    return S_OK;
}

AM_MEDIA_TYPE* CloneMediaType(const AM_MEDIA_TYPE* pSrc)
{
    if (!pSrc) return nullptr;
    AM_MEDIA_TYPE* pmt = static_cast<AM_MEDIA_TYPE*>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
    if (!pmt) return nullptr;
    if (FAILED(CopyMediaTypeFields(pmt, pSrc)))
    {
        CoTaskMemFree(pmt);
        return nullptr;
    }
    return pmt;
}

HRESULT CopyWideStringCoTask(const wchar_t* src, LPWSTR* dst)
{
    if (!dst) return E_POINTER;
    size_t len = wcslen(src) + 1;
    *dst = static_cast<LPWSTR>(CoTaskMemAlloc(len * sizeof(wchar_t)));
    if (!*dst) return E_OUTOFMEMORY;
    memcpy(*dst, src, len * sizeof(wchar_t));
    return S_OK;
}

class CEnumPins : public IEnumPins
{
public:
    CEnumPins(IPin* pPin, ULONG pos = 0) : m_pPin(pPin), m_pos(pos)
    {
        if (m_pPin) m_pPin->AddRef();
        InterlockedIncrement(&g_cObjects);
    }
    virtual ~CEnumPins()
    {
        if (m_pPin) m_pPin->Release();
        InterlockedDecrement(&g_cObjects);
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
    STDMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&m_cRef)); }
    STDMETHODIMP_(ULONG) Release() override
    {
        LONG r = InterlockedDecrement(&m_cRef);
        if (r == 0) delete this;
        return static_cast<ULONG>(r);
    }
    STDMETHODIMP Next(ULONG cPins, IPin** ppPins, ULONG* pcFetched) override
    {
        if (!ppPins) return E_POINTER;
        if (cPins != 1 && !pcFetched) return E_POINTER;
        ULONG fetched = 0;
        while (fetched < cPins && m_pos < 1)
        {
            ppPins[fetched] = m_pPin;
            m_pPin->AddRef();
            fetched++;
            m_pos++;
        }
        if (pcFetched) *pcFetched = fetched;
        return (fetched == cPins) ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG cPins) override
    {
        if (m_pos + cPins > 1)
        {
            m_pos = 1;
            return S_FALSE;
        }
        m_pos += cPins;
        return S_OK;
    }
    STDMETHODIMP Reset() override { m_pos = 0; return S_OK; }
    STDMETHODIMP Clone(IEnumPins** ppEnum) override
    {
        if (!ppEnum) return E_POINTER;
        CEnumPins* p = new (std::nothrow) CEnumPins(m_pPin, m_pos);
        if (!p) return E_OUTOFMEMORY;
        *ppEnum = p;
        return S_OK;
    }

private:
    LONG m_cRef = 1;
    IPin* m_pPin;
    ULONG m_pos;
};

class CEnumMediaTypes : public IEnumMediaTypes
{
public:
    CEnumMediaTypes(CPhoneCamOutputPin* pPin, int pos = 0) : m_pPin(pPin), m_pos(pos)
    {
        if (m_pPin) m_pPin->AddRef();
        InterlockedIncrement(&g_cObjects);
    }
    virtual ~CEnumMediaTypes()
    {
        if (m_pPin) m_pPin->Release();
        InterlockedDecrement(&g_cObjects);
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
    STDMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&m_cRef)); }
    STDMETHODIMP_(ULONG) Release() override
    {
        LONG r = InterlockedDecrement(&m_cRef);
        if (r == 0) delete this;
        return static_cast<ULONG>(r);
    }
    STDMETHODIMP Next(ULONG cMediaTypes, AM_MEDIA_TYPE** ppMediaTypes, ULONG* pcFetched) override
    {
        if (!ppMediaTypes) return E_POINTER;
        if (cMediaTypes != 1 && !pcFetched) return E_POINTER;
        ULONG fetched = 0;
        while (fetched < cMediaTypes && m_pos < kPccFormatCount)
        {
            AM_MEDIA_TYPE* pmt = nullptr;
            HRESULT hr = m_pPin->GetFormatByIndex(m_pos, &pmt);
            if (FAILED(hr)) break;
            ppMediaTypes[fetched] = pmt;
            fetched++;
            m_pos++;
        }
        if (pcFetched) *pcFetched = fetched;
        return (fetched == cMediaTypes) ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG cMediaTypes) override
    {
        if (m_pos + static_cast<int>(cMediaTypes) > kPccFormatCount)
        {
            m_pos = kPccFormatCount;
            return S_FALSE;
        }
        m_pos += static_cast<int>(cMediaTypes);
        return S_OK;
    }
    STDMETHODIMP Reset() override { m_pos = 0; return S_OK; }
    STDMETHODIMP Clone(IEnumMediaTypes** ppEnum) override
    {
        if (!ppEnum) return E_POINTER;
        CEnumMediaTypes* p = new (std::nothrow) CEnumMediaTypes(m_pPin, m_pos);
        if (!p) return E_OUTOFMEMORY;
        *ppEnum = p;
        return S_OK;
    }

private:
    LONG m_cRef = 1;
    CPhoneCamOutputPin* m_pPin;
    int m_pos;
};

class CClassFactory : public IClassFactory
{
public:
    CClassFactory() { InterlockedIncrement(&g_cObjects); }
    virtual ~CClassFactory() { InterlockedDecrement(&g_cObjects); }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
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
    STDMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&m_cRef)); }
    STDMETHODIMP_(ULONG) Release() override
    {
        LONG r = InterlockedDecrement(&m_cRef);
        if (r == 0) delete this;
        return static_cast<ULONG>(r);
    }
    STDMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv) override
    {
        return CPhoneCamFilter::CreateInstance(pUnkOuter, riid, ppv);
    }
    STDMETHODIMP LockServer(BOOL fLock) override
    {
        if (fLock) InterlockedIncrement(&g_cLocks);
        else InterlockedDecrement(&g_cLocks);
        return S_OK;
    }

private:
    LONG m_cRef = 1;
};

HRESULT DeleteRegistryTree(HKEY hRoot, const wchar_t* subKey)
{
    LONG rc = RegDeleteTreeW(hRoot, subKey);
    if (rc == ERROR_FILE_NOT_FOUND) return S_OK;
    return HRESULT_FROM_WIN32(rc);
}

HRESULT SetRegString(HKEY hKey, const wchar_t* valueName, const wchar_t* data)
{
    DWORD bytes = static_cast<DWORD>((wcslen(data) + 1) * sizeof(wchar_t));
    LONG rc = RegSetValueExW(hKey, valueName, 0, REG_SZ,
                             reinterpret_cast<const BYTE*>(data), bytes);
    return HRESULT_FROM_WIN32(rc);
}

} // namespace

// ============================================================================
// CPhoneCamOutputPin
// ============================================================================

CPhoneCamOutputPin::CPhoneCamOutputPin(CPhoneCamFilter* pFilter)
    : m_pFilter(pFilter)
{
    InitializeCriticalSection(&m_cs);
    m_hStopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (SUCCEEDED(BuildMediaType(m_width, m_height, m_frameTime, m_subtype, &m_mt)))
    {
        m_hasMediaType = true;
    }
}

CPhoneCamOutputPin::~CPhoneCamOutputPin()
{
    Inactive();
    Disconnect();
    CloseSharedMemory();
    if (m_hasMediaType)
    {
        FreeMediaTypeFields(&m_mt);
        m_hasMediaType = false;
    }
    delete[] m_pScratch;
    delete[] m_pScaledBgra;
    delete[] m_pStandbyCache;
    delete[] m_pOutputCache;
    m_pScratch = nullptr;
    m_pScaledBgra = nullptr;
    m_pStandbyCache = nullptr;
    m_pOutputCache = nullptr;
    if (m_hStopEvent)
    {
        CloseHandle(m_hStopEvent);
        m_hStopEvent = nullptr;
    }
    DeleteCriticalSection(&m_cs);
}

STDMETHODIMP CPhoneCamOutputPin::QueryInterface(REFIID riid, void** ppv)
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

STDMETHODIMP_(ULONG) CPhoneCamOutputPin::AddRef() { return m_pFilter->AddRef(); }
STDMETHODIMP_(ULONG) CPhoneCamOutputPin::Release() { return m_pFilter->Release(); }

DWORD CPhoneCamOutputPin::ComputeSampleSize(int width, int height, const GUID& subtype)
{
    const DWORD pixels = static_cast<DWORD>(width) * static_cast<DWORD>(height);
    if (subtype == MEDIASUBTYPE_YUY2) return pixels * 2u;
    if (subtype == MEDIASUBTYPE_NV12) return (pixels * 3u) / 2u;
    return pixels * 4u;
}

HRESULT CPhoneCamOutputPin::BuildMediaType(int width, int height, REFERENCE_TIME frameTime,
                                           const GUID& subtype, AM_MEDIA_TYPE* pmt)
{
    if (!pmt) return E_POINTER;
    ZeroMemory(pmt, sizeof(AM_MEDIA_TYPE));

    auto* vih = static_cast<VIDEOINFOHEADER*>(CoTaskMemAlloc(sizeof(VIDEOINFOHEADER)));
    if (!vih) return E_OUTOFMEMORY;
    ZeroMemory(vih, sizeof(VIDEOINFOHEADER));

    DWORD imgSize = ComputeSampleSize(width, height, subtype);
    vih->rcSource = { 0, 0, width, height };
    vih->rcTarget = { 0, 0, width, height };
    vih->dwBitRate = static_cast<DWORD>((static_cast<unsigned long long>(imgSize) * 8ULL * 10000000ULL) /
                                        static_cast<unsigned long long>(frameTime));
    vih->AvgTimePerFrame = frameTime;
    vih->bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    vih->bmiHeader.biWidth = width;
    vih->bmiHeader.biHeight = height;
    vih->bmiHeader.biPlanes = 1;
    if (subtype == MEDIASUBTYPE_YUY2)
    {
        vih->bmiHeader.biBitCount = 16;
        vih->bmiHeader.biCompression = MAKEFOURCC('Y', 'U', 'Y', '2');
    }
    else if (subtype == MEDIASUBTYPE_NV12)
    {
        vih->bmiHeader.biBitCount = 12;
        vih->bmiHeader.biCompression = MAKEFOURCC('N', 'V', '1', '2');
    }
    else
    {
        vih->bmiHeader.biBitCount = 32;
        vih->bmiHeader.biCompression = BI_RGB;
    }
    vih->bmiHeader.biSizeImage = imgSize;

    pmt->majortype = MEDIATYPE_Video;
    pmt->subtype = subtype;
    pmt->bFixedSizeSamples = TRUE;
    pmt->bTemporalCompression = FALSE;
    pmt->lSampleSize = imgSize;
    pmt->formattype = FORMAT_VideoInfo;
    pmt->cbFormat = sizeof(VIDEOINFOHEADER);
    pmt->pbFormat = reinterpret_cast<BYTE*>(vih);
    return S_OK;
}

HRESULT CPhoneCamOutputPin::AllocateMediaType(int width, int height, REFERENCE_TIME frameTime,
                                              const GUID& subtype, AM_MEDIA_TYPE** ppmt)
{
    if (!ppmt) return E_POINTER;
    *ppmt = static_cast<AM_MEDIA_TYPE*>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
    if (!*ppmt) return E_OUTOFMEMORY;
    HRESULT hr = BuildMediaType(width, height, frameTime, subtype, *ppmt);
    if (FAILED(hr))
    {
        CoTaskMemFree(*ppmt);
        *ppmt = nullptr;
    }
    return hr;
}

HRESULT CPhoneCamOutputPin::ValidateMediaType(const AM_MEDIA_TYPE* pmt, int* outW, int* outH,
                                                REFERENCE_TIME* outFrameTime, GUID* outSubtype)
{
    if (!pmt) return E_POINTER;
    if (pmt->majortype != MEDIATYPE_Video) return VFW_E_TYPE_NOT_ACCEPTED;
    if (pmt->formattype != FORMAT_VideoInfo) return VFW_E_TYPE_NOT_ACCEPTED;
    if (!pmt->pbFormat || pmt->cbFormat < sizeof(VIDEOINFOHEADER)) return VFW_E_TYPE_NOT_ACCEPTED;

    const auto* vih = reinterpret_cast<const VIDEOINFOHEADER*>(pmt->pbFormat);
    int w = vih->bmiHeader.biWidth;
    int h = vih->bmiHeader.biHeight;

    if (pmt->subtype == MEDIASUBTYPE_RGB32)
    {
        if (vih->bmiHeader.biBitCount != 32 || vih->bmiHeader.biCompression != BI_RGB)
            return VFW_E_TYPE_NOT_ACCEPTED;
    }
    else if (pmt->subtype == MEDIASUBTYPE_YUY2)
    {
        if (vih->bmiHeader.biBitCount != 16 || vih->bmiHeader.biCompression != MAKEFOURCC('Y', 'U', 'Y', '2'))
            return VFW_E_TYPE_NOT_ACCEPTED;
        if (h < 0) h = -h;
    }
    else if (pmt->subtype == MEDIASUBTYPE_NV12)
    {
        if (vih->bmiHeader.biBitCount != 12 || vih->bmiHeader.biCompression != MAKEFOURCC('N', 'V', '1', '2'))
            return VFW_E_TYPE_NOT_ACCEPTED;
        if (h < 0) h = -h;
    }
    else
    {
        return VFW_E_TYPE_NOT_ACCEPTED;
    }

    if (w < 160 || w > PCC_MAX_WIDTH || h < 120 || h > PCC_MAX_HEIGHT)
        return VFW_E_TYPE_NOT_ACCEPTED;
    if ((w & 1) != 0 || (h & 1) != 0)
        return VFW_E_TYPE_NOT_ACCEPTED;

    REFERENCE_TIME ft = (vih->AvgTimePerFrame > 0) ? vih->AvgTimePerFrame : 333333;
    if (ft < 100000 || ft > 2000000)
        ft = 333333;

    if (outW) *outW = w;
    if (outH) *outH = h;
    if (outFrameTime) *outFrameTime = ft;
    if (outSubtype) *outSubtype = pmt->subtype;
    return S_OK;
}

HRESULT CPhoneCamOutputPin::GetFormatByIndex(int iIndex, AM_MEDIA_TYPE** ppmt) const
{
    if (!ppmt) return E_POINTER;
    if (iIndex < 0 || iIndex >= kPccFormatCount) return VFW_S_NO_MORE_ITEMS;
    const auto& fmt = kPccFormats[iIndex];
    return AllocateMediaType(fmt.width, fmt.height, fmt.frameTime, fmt.subtype, ppmt);
}

HRESULT CPhoneCamOutputPin::NegotiateAllocator(IMemInputPin* pMemInputPin, const AM_MEDIA_TYPE* pmt)
{
    IMemAllocator* pAlloc = nullptr;
    HRESULT hr = pMemInputPin->GetAllocator(&pAlloc);
    if (FAILED(hr) || !pAlloc)
    {
        hr = CoCreateInstance(CLSID_MemoryAllocator, nullptr, CLSCTX_INPROC_SERVER,
                              IID_IMemAllocator, reinterpret_cast<void**>(&pAlloc));
        if (FAILED(hr)) return hr;
    }

    const auto* vih = reinterpret_cast<const VIDEOINFOHEADER*>(pmt->pbFormat);
    long cbBuffer = static_cast<long>(vih->bmiHeader.biSizeImage);
    if (cbBuffer <= 0)
        cbBuffer = static_cast<long>(ComputeSampleSize(vih->bmiHeader.biWidth, abs(vih->bmiHeader.biHeight), pmt->subtype));

    ALLOCATOR_PROPERTIES req = {};
    req.cBuffers = 2;
    req.cbBuffer = cbBuffer;
    req.cbAlign = 1;
    req.cbPrefix = 0;

    ALLOCATOR_PROPERTIES actual = {};
    hr = pAlloc->SetProperties(&req, &actual);
    if (FAILED(hr) || actual.cbBuffer < cbBuffer)
    {
        pAlloc->Release();
        return FAILED(hr) ? hr : VFW_E_BUFFER_OVERFLOW;
    }

    hr = pMemInputPin->NotifyAllocator(pAlloc, FALSE);
    if (FAILED(hr))
    {
        pAlloc->Release();
        return hr;
    }

    if (m_pAllocator) m_pAllocator->Release();
    m_pAllocator = pAlloc;
    return S_OK;
}

STDMETHODIMP CPhoneCamOutputPin::Connect(IPin* pReceivePin, const AM_MEDIA_TYPE* pmt)
{
    if (!pReceivePin) return E_POINTER;
    EnterCriticalSection(&m_cs);
    if (m_pConnectedPin)
    {
        LeaveCriticalSection(&m_cs);
        return VFW_E_ALREADY_CONNECTED;
    }
    if (m_pFilter->State() != State_Stopped)
    {
        LeaveCriticalSection(&m_cs);
        return VFW_E_NOT_STOPPED;
    }

    IMemInputPin* pMemInput = nullptr;
    HRESULT hr = pReceivePin->QueryInterface(IID_IMemInputPin, reinterpret_cast<void**>(&pMemInput));
    if (FAILED(hr))
    {
        LeaveCriticalSection(&m_cs);
        return hr;
    }

    auto tryFormat = [&](const AM_MEDIA_TYPE* candidate) -> HRESULT {
        int w = 0, h = 0;
        REFERENCE_TIME ft = 0;
        GUID sub = GUID_NULL;
        HRESULT vhr = ValidateMediaType(candidate, &w, &h, &ft, &sub);
        if (FAILED(vhr)) return vhr;

        HRESULT rhr = pReceivePin->ReceiveConnection(this, candidate);
        if (FAILED(rhr)) return rhr;

        HRESULT ahr = NegotiateAllocator(pMemInput, candidate);
        if (FAILED(ahr))
        {
            pReceivePin->Disconnect();
            return ahr;
        }

        if (m_hasMediaType) FreeMediaTypeFields(&m_mt);
        CopyMediaTypeFields(&m_mt, candidate);
        m_hasMediaType = true;
        m_width = w;
        m_height = h;
        m_frameTime = ft;
        m_subtype = sub;
        m_hasOutputCache = false;
        m_lastDeliveredSeq = -1;

        m_pConnectedPin = pReceivePin;
        m_pConnectedPin->AddRef();
        m_pMemInputPin = pMemInput;
        m_pMemInputPin->AddRef();
        return S_OK;
    };

    hr = VFW_E_NO_ACCEPTABLE_TYPES;
    if (pmt && pmt->majortype != GUID_NULL)
    {
        hr = tryFormat(pmt);
    }
    else
    {
        if (m_hasMediaType) hr = tryFormat(&m_mt);
        if (FAILED(hr))
        {
            for (int i = 0; i < kPccFormatCount; ++i)
            {
                AM_MEDIA_TYPE candidate = {};
                if (SUCCEEDED(BuildMediaType(kPccFormats[i].width, kPccFormats[i].height,
                                             kPccFormats[i].frameTime, kPccFormats[i].subtype, &candidate)))
                {
                    hr = tryFormat(&candidate);
                    FreeMediaTypeFields(&candidate);
                    if (SUCCEEDED(hr)) break;
                }
            }
        }
    }

    pMemInput->Release();
    LeaveCriticalSection(&m_cs);
    return hr;
}

STDMETHODIMP CPhoneCamOutputPin::ReceiveConnection(IPin*, const AM_MEDIA_TYPE*)
{
    return E_UNEXPECTED;
}

STDMETHODIMP CPhoneCamOutputPin::Disconnect()
{
    EnterCriticalSection(&m_cs);
    if (m_pFilter->State() != State_Stopped)
    {
        LeaveCriticalSection(&m_cs);
        return VFW_E_NOT_STOPPED;
    }
    if (!m_pConnectedPin)
    {
        LeaveCriticalSection(&m_cs);
        return S_FALSE;
    }
    if (m_pAllocator)
    {
        m_pAllocator->Decommit();
        m_pAllocator->Release();
        m_pAllocator = nullptr;
    }
    if (m_pMemInputPin)
    {
        m_pMemInputPin->Release();
        m_pMemInputPin = nullptr;
    }
    m_pConnectedPin->Release();
    m_pConnectedPin = nullptr;
    LeaveCriticalSection(&m_cs);
    return S_OK;
}

STDMETHODIMP CPhoneCamOutputPin::ConnectedTo(IPin** pPin)
{
    if (!pPin) return E_POINTER;
    EnterCriticalSection(&m_cs);
    if (!m_pConnectedPin)
    {
        *pPin = nullptr;
        LeaveCriticalSection(&m_cs);
        return VFW_E_NOT_CONNECTED;
    }
    *pPin = m_pConnectedPin;
    (*pPin)->AddRef();
    LeaveCriticalSection(&m_cs);
    return S_OK;
}

STDMETHODIMP CPhoneCamOutputPin::ConnectionMediaType(AM_MEDIA_TYPE* pmt)
{
    if (!pmt) return E_POINTER;
    EnterCriticalSection(&m_cs);
    if (!m_pConnectedPin || !m_hasMediaType)
    {
        ZeroMemory(pmt, sizeof(AM_MEDIA_TYPE));
        LeaveCriticalSection(&m_cs);
        return VFW_E_NOT_CONNECTED;
    }
    HRESULT hr = CopyMediaTypeFields(pmt, &m_mt);
    LeaveCriticalSection(&m_cs);
    return hr;
}

STDMETHODIMP CPhoneCamOutputPin::QueryPinInfo(PIN_INFO* pInfo)
{
    if (!pInfo) return E_POINTER;
    pInfo->pFilter = static_cast<IBaseFilter*>(m_pFilter);
    pInfo->pFilter->AddRef();
    pInfo->dir = PINDIR_OUTPUT;
    wcscpy_s(pInfo->achName, PCC_PIN_ID);
    return S_OK;
}

STDMETHODIMP CPhoneCamOutputPin::QueryDirection(PIN_DIRECTION* pPinDir)
{
    if (!pPinDir) return E_POINTER;
    *pPinDir = PINDIR_OUTPUT;
    return S_OK;
}

STDMETHODIMP CPhoneCamOutputPin::QueryId(LPWSTR* Id)
{
    return CopyWideStringCoTask(PCC_PIN_ID, Id);
}

STDMETHODIMP CPhoneCamOutputPin::QueryAccept(const AM_MEDIA_TYPE* pmt)
{
    return SUCCEEDED(ValidateMediaType(pmt)) ? S_OK : S_FALSE;
}

STDMETHODIMP CPhoneCamOutputPin::EnumMediaTypes(IEnumMediaTypes** ppEnum)
{
    if (!ppEnum) return E_POINTER;
    CEnumMediaTypes* p = new (std::nothrow) CEnumMediaTypes(this, 0);
    if (!p) return E_OUTOFMEMORY;
    *ppEnum = p;
    return S_OK;
}

STDMETHODIMP CPhoneCamOutputPin::QueryInternalConnections(IPin**, ULONG*) { return E_NOTIMPL; }
STDMETHODIMP CPhoneCamOutputPin::EndOfStream() { return E_UNEXPECTED; }
STDMETHODIMP CPhoneCamOutputPin::BeginFlush() { return E_UNEXPECTED; }
STDMETHODIMP CPhoneCamOutputPin::EndFlush() { return E_UNEXPECTED; }
STDMETHODIMP CPhoneCamOutputPin::NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) { return S_OK; }

// IAMStreamConfig
STDMETHODIMP CPhoneCamOutputPin::SetFormat(AM_MEDIA_TYPE* pmt)
{
    if (!pmt) return E_POINTER;
    int w = 0, h = 0;
    REFERENCE_TIME ft = 0;
    GUID sub = GUID_NULL;
    HRESULT hr = ValidateMediaType(pmt, &w, &h, &ft, &sub);
    if (FAILED(hr)) return hr;

    EnterCriticalSection(&m_cs);
    if (m_pFilter->State() != State_Stopped)
    {
        LeaveCriticalSection(&m_cs);
        return VFW_E_NOT_STOPPED;
    }
    if (m_hasMediaType) FreeMediaTypeFields(&m_mt);
    hr = CopyMediaTypeFields(&m_mt, pmt);
    if (SUCCEEDED(hr))
    {
        m_hasMediaType = true;
        m_width = w;
        m_height = h;
        m_frameTime = ft;
        m_subtype = sub;
        m_hasOutputCache = false;
        m_lastDeliveredSeq = -1;
    }
    LeaveCriticalSection(&m_cs);
    return hr;
}

STDMETHODIMP CPhoneCamOutputPin::GetFormat(AM_MEDIA_TYPE** ppmt)
{
    if (!ppmt) return E_POINTER;
    EnterCriticalSection(&m_cs);
    if (m_hasMediaType)
    {
        *ppmt = CloneMediaType(&m_mt);
        LeaveCriticalSection(&m_cs);
        return *ppmt ? S_OK : E_OUTOFMEMORY;
    }
    int w = m_width, h = m_height;
    REFERENCE_TIME ft = m_frameTime;
    GUID sub = m_subtype;
    LeaveCriticalSection(&m_cs);
    return AllocateMediaType(w, h, ft, sub, ppmt);
}

STDMETHODIMP CPhoneCamOutputPin::GetNumberOfCapabilities(int* piCount, int* piSize)
{
    if (!piCount || !piSize) return E_POINTER;
    *piCount = kPccFormatCount;
    *piSize = sizeof(VIDEO_STREAM_CONFIG_CAPS);
    return S_OK;
}

STDMETHODIMP CPhoneCamOutputPin::GetStreamCaps(int iIndex, AM_MEDIA_TYPE** ppmt, BYTE* pSCC)
{
    if (!ppmt || !pSCC) return E_POINTER;
    if (iIndex < 0 || iIndex >= kPccFormatCount) return S_FALSE;

    const auto& fmt = kPccFormats[iIndex];
    HRESULT hr = AllocateMediaType(fmt.width, fmt.height, fmt.frameTime, fmt.subtype, ppmt);
    if (FAILED(hr)) return hr;

    auto* caps = reinterpret_cast<VIDEO_STREAM_CONFIG_CAPS*>(pSCC);
    ZeroMemory(caps, sizeof(VIDEO_STREAM_CONFIG_CAPS));
    caps->guid = FORMAT_VideoInfo;
    caps->VideoStandard = AnalogVideo_None;
    caps->InputSize = { fmt.width, fmt.height };
    caps->MinCroppingSize = { fmt.width, fmt.height };
    caps->MaxCroppingSize = { fmt.width, fmt.height };
    caps->CropGranularityX = 2;
    caps->CropGranularityY = 2;
    caps->CropAlignX = 2;
    caps->CropAlignY = 2;
    caps->MinOutputSize = { fmt.width, fmt.height };
    caps->MaxOutputSize = { fmt.width, fmt.height };
    caps->OutputGranularityX = 2;
    caps->OutputGranularityY = 2;
    caps->StretchTapsX = 0;
    caps->StretchTapsY = 0;
    caps->ShrinkTapsX = 0;
    caps->ShrinkTapsY = 0;
    caps->MinFrameInterval = fmt.frameTime;
    caps->MaxFrameInterval = fmt.frameTime;
    const DWORD sampleBytes = ComputeSampleSize(fmt.width, fmt.height, fmt.subtype);
    caps->MinBitsPerSecond = static_cast<LONG>(
        (static_cast<unsigned long long>(sampleBytes) * 8ULL * 10000000ULL) / fmt.frameTime);
    caps->MaxBitsPerSecond = caps->MinBitsPerSecond;
    return S_OK;
}

// IKsPropertySet
STDMETHODIMP CPhoneCamOutputPin::Set(REFGUID, DWORD, LPVOID, DWORD, LPVOID, DWORD)
{
    return E_NOTIMPL;
}

STDMETHODIMP CPhoneCamOutputPin::Get(REFGUID guidPropSet, DWORD dwPropID, LPVOID, DWORD,
                                     LPVOID pPropData, DWORD cbPropData, DWORD* pcbReturned)
{
    if (guidPropSet != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
    if (dwPropID != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
    if (pcbReturned) *pcbReturned = sizeof(GUID);
    if (!pPropData || cbPropData < sizeof(GUID)) return E_POINTER;
    *static_cast<GUID*>(pPropData) = PIN_CATEGORY_CAPTURE;
    return S_OK;
}

STDMETHODIMP CPhoneCamOutputPin::QuerySupported(REFGUID guidPropSet, DWORD dwPropID, DWORD* pTypeSupport)
{
    if (guidPropSet != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
    if (dwPropID != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
    if (pTypeSupport) *pTypeSupport = KSPROPERTY_SUPPORT_GET;
    return S_OK;
}

// IQualityControl
STDMETHODIMP CPhoneCamOutputPin::Notify(IBaseFilter*, Quality) { return E_NOTIMPL; }
STDMETHODIMP CPhoneCamOutputPin::SetSink(IQualityControl*) { return S_OK; }

// Streaming lifecycle
HRESULT CPhoneCamOutputPin::Active()
{
    EnterCriticalSection(&m_cs);
    if (!m_pConnectedPin || !m_pAllocator || !m_pMemInputPin)
    {
        LeaveCriticalSection(&m_cs);
        return S_OK;
    }
    if (m_hThread)
    {
        LeaveCriticalSection(&m_cs);
        return S_OK;
    }
    HRESULT hr = m_pAllocator->Commit();
    if (FAILED(hr))
    {
        LeaveCriticalSection(&m_cs);
        return hr;
    }
    ResetEvent(m_hStopEvent);
    m_bRunning = true;
    m_frameNumber = 0;
    m_firstFrame = true;
    m_hasOutputCache = false;
    m_lastDeliveredSeq = -1;
    m_hThread = CreateThread(nullptr, 0, &CPhoneCamOutputPin::ThreadProc, this, 0, nullptr);
    if (!m_hThread)
    {
        m_bRunning = false;
        m_pAllocator->Decommit();
        hr = HRESULT_FROM_WIN32(GetLastError());
    }
    LeaveCriticalSection(&m_cs);
    return hr;
}

HRESULT CPhoneCamOutputPin::Inactive()
{
    HANDLE hThread = nullptr;
    IMemAllocator* pAlloc = nullptr;

    EnterCriticalSection(&m_cs);
    m_bRunning = false;
    if (m_hStopEvent) SetEvent(m_hStopEvent);
    hThread = m_hThread;
    m_hThread = nullptr;
    pAlloc = m_pAllocator;
    if (pAlloc) pAlloc->AddRef();
    LeaveCriticalSection(&m_cs);

    if (pAlloc)
    {
        pAlloc->Decommit();
        pAlloc->Release();
    }
    if (hThread)
    {
        WaitForSingleObject(hThread, 5000);
        CloseHandle(hThread);
    }
    return S_OK;
}

DWORD WINAPI CPhoneCamOutputPin::ThreadProc(LPVOID param)
{
    auto* self = static_cast<CPhoneCamOutputPin*>(param);
    self->RunStreamLoop();
    return 0;
}

void CPhoneCamOutputPin::EnsureSharedMemoryOpen()
{
    if (m_pView) return;
    ULONGLONG now = GetTickCount64();
    if (m_lastMapRetryMs != 0 && (now - m_lastMapRetryMs) < 500) return;
    m_lastMapRetryMs = now;

    if (!m_hMap)
    {
        m_hMap = OpenFileMappingW(FILE_MAP_READ, FALSE, PCC_SHM_NAME);
        if (!m_hMap) return;
    }
    m_pView = static_cast<const BYTE*>(MapViewOfFile(m_hMap, FILE_MAP_READ, 0, 0, 0));
    if (!m_pView)
    {
        CloseHandle(m_hMap);
        m_hMap = nullptr;
    }
}

void CPhoneCamOutputPin::CloseSharedMemory()
{
    if (m_pView)
    {
        UnmapViewOfFile(m_pView);
        m_pView = nullptr;
    }
    if (m_hMap)
    {
        CloseHandle(m_hMap);
        m_hMap = nullptr;
    }
    m_hasLastGood = false;
    m_hasOutputCache = false;
    m_lastDeliveredSeq = -1;
}

void CPhoneCamOutputPin::ConvertTopDownBgraToOutput(const BYTE* pSrc, int srcW, int srcH,
                                                    BYTE* pDest, int dstW, int dstH, const GUID& subtype)
{
    const BYTE* pReady = pSrc;
    const size_t dstBgraSize = static_cast<size_t>(dstW) * static_cast<size_t>(dstH) * 4;

    if (srcW != dstW || srcH != dstH)
    {
        if (!m_pScaledBgra || m_scaledBgraSize < dstBgraSize)
        {
            delete[] m_pScaledBgra;
            m_pScaledBgra = new (std::nothrow) BYTE[dstBgraSize];
            m_scaledBgraSize = m_pScaledBgra ? dstBgraSize : 0;
        }
        if (!m_pScaledBgra) return;

        // Aspect-ratio-preserving (contain) bilinear scale into top-down BGRA32 canvas.
        const uint32_t bg = 0xFF120F0Bu; // BGRA #0B0F12
        const double srcAspect = static_cast<double>(srcW) / static_cast<double>(srcH);
        const double dstAspect = static_cast<double>(dstW) / static_cast<double>(dstH);
        int drawW = dstW;
        int drawH = dstH;
        if (srcAspect > dstAspect)
            drawH = std::max(2, static_cast<int>(dstW / srcAspect + 0.5));
        else if (srcAspect < dstAspect)
            drawW = std::max(2, static_cast<int>(dstH * srcAspect + 0.5));

        const int x0 = (dstW - drawW) / 2;
        const int y0 = (dstH - drawH) / 2;
        if (drawW < dstW || drawH < dstH)
        {
            auto* allPx = reinterpret_cast<uint32_t*>(m_pScaledBgra);
            std::fill(allPx, allPx + static_cast<size_t>(dstW) * dstH, bg);
        }

        const int maxSx = srcW - 1;
        const int maxSy = srcH - 1;
        const int64_t stepX = (drawW > 1) ? ((static_cast<int64_t>(maxSx) << 8) / (drawW - 1)) : 0;
        const int64_t stepY = (drawH > 1) ? ((static_cast<int64_t>(maxSy) << 8) / (drawH - 1)) : 0;

        for (int dy = 0; dy < drawH; ++dy)
        {
            const int64_t fy = dy * stepY;
            const int sy0 = static_cast<int>(fy >> 8);
            const int sy1 = std::min(sy0 + 1, maxSy);
            const int wy = static_cast<int>(fy & 0xFF);
            const int iwy = 256 - wy;

            const auto* row0 = reinterpret_cast<const uint32_t*>(pSrc + static_cast<size_t>(sy0) * srcW * 4);
            const auto* row1 = reinterpret_cast<const uint32_t*>(pSrc + static_cast<size_t>(sy1) * srcW * 4);
            auto* dstRow = reinterpret_cast<uint32_t*>(m_pScaledBgra + static_cast<size_t>(y0 + dy) * dstW * 4);

            int64_t fx = 0;
            for (int dx = 0; dx < drawW; ++dx, fx += stepX)
            {
                const int sx0 = static_cast<int>(fx >> 8);
                const int sx1 = std::min(sx0 + 1, maxSx);
                const int wx = static_cast<int>(fx & 0xFF);
                const int iwx = 256 - wx;

                const uint32_t c00 = row0[sx0];
                const uint32_t c10 = row0[sx1];
                const uint32_t c01 = row1[sx0];
                const uint32_t c11 = row1[sx1];

                const int w00 = iwx * iwy;
                const int w10 = wx * iwy;
                const int w01 = iwx * wy;
                const int w11 = wx * wy;

                const uint32_t b = ((c00 & 0xFF) * w00 + (c10 & 0xFF) * w10 +
                                    (c01 & 0xFF) * w01 + (c11 & 0xFF) * w11) >> 16;
                const uint32_t g = (((c00 >> 8) & 0xFF) * w00 + ((c10 >> 8) & 0xFF) * w10 +
                                    ((c01 >> 8) & 0xFF) * w01 + ((c11 >> 8) & 0xFF) * w11) >> 16;
                const uint32_t r = (((c00 >> 16) & 0xFF) * w00 + ((c10 >> 16) & 0xFF) * w10 +
                                    ((c01 >> 16) & 0xFF) * w01 + ((c11 >> 16) & 0xFF) * w11) >> 16;
                dstRow[x0 + dx] = 0xFF000000u | (r << 16) | (g << 8) | b;
            }
        }
        pReady = m_pScaledBgra;
    }

    if (subtype == MEDIASUBTYPE_YUY2)
    {
        const size_t srcStride = static_cast<size_t>(dstW) * 4;
        const size_t dstStride = static_cast<size_t>(dstW) * 2;
        for (int y = 0; y < dstH; ++y)
        {
            const BYTE* s = pReady + static_cast<size_t>(y) * srcStride;
            BYTE* d = pDest + static_cast<size_t>(y) * dstStride;
            for (int x = 0; x < dstW; x += 2)
            {
                const int b0 = s[0], g0 = s[1], r0 = s[2];
                const int b1 = s[4], g1 = s[5], r1 = s[6];
                d[0] = static_cast<BYTE>(BgraToY(b0, g0, r0));
                d[1] = static_cast<BYTE>(BgraToU((b0 + b1) >> 1, (g0 + g1) >> 1, (r0 + r1) >> 1));
                d[2] = static_cast<BYTE>(BgraToY(b1, g1, r1));
                d[3] = static_cast<BYTE>(BgraToV((b0 + b1) >> 1, (g0 + g1) >> 1, (r0 + r1) >> 1));
                s += 8;
                d += 4;
            }
        }
    }
    else if (subtype == MEDIASUBTYPE_NV12)
    {
        const size_t srcStride = static_cast<size_t>(dstW) * 4;
        BYTE* yPlane = pDest;
        BYTE* uvPlane = pDest + static_cast<size_t>(dstW) * static_cast<size_t>(dstH);
        for (int y = 0; y < dstH; ++y)
        {
            const BYTE* s = pReady + static_cast<size_t>(y) * srcStride;
            BYTE* dy = yPlane + static_cast<size_t>(y) * dstW;
            for (int x = 0; x < dstW; ++x)
            {
                dy[x] = static_cast<BYTE>(BgraToY(s[0], s[1], s[2]));
                s += 4;
            }
        }
        for (int y = 0; y < dstH; y += 2)
        {
            const BYTE* s0 = pReady + static_cast<size_t>(y) * srcStride;
            const BYTE* s1 = pReady + static_cast<size_t>(y + 1) * srcStride;
            BYTE* duv = uvPlane + static_cast<size_t>(y / 2) * dstW;
            for (int x = 0; x < dstW; x += 2)
            {
                const int b = (s0[0] + s0[4] + s1[0] + s1[4]) >> 2;
                const int g = (s0[1] + s0[5] + s1[1] + s1[5]) >> 2;
                const int r = (s0[2] + s0[6] + s1[2] + s1[6]) >> 2;
                duv[x] = static_cast<BYTE>(BgraToU(b, g, r));
                duv[x + 1] = static_cast<BYTE>(BgraToV(b, g, r));
                s0 += 8;
                s1 += 8;
            }
        }
    }
    else
    {
        // Bottom-up RGB32 row flip
        const size_t stride = static_cast<size_t>(dstW) * 4;
        for (int y = 0; y < dstH; ++y)
        {
            memcpy(pDest + static_cast<size_t>(dstH - 1 - y) * stride,
                   pReady + static_cast<size_t>(y) * stride,
                   stride);
        }
    }
}

bool CPhoneCamOutputPin::FillSampleFromSharedMemory(BYTE* pDest, int dstW, int dstH,
                                                    const GUID& subtype, size_t dstSize)
{
    EnsureSharedMemoryOpen();
    if (!m_pView) return false;

    const size_t expectedDst = ComputeSampleSize(dstW, dstH, subtype);
    if (dstSize < expectedDst) return false;

    const auto* hdr = reinterpret_cast<const volatile LONG*>(m_pView);
    LONG seqCheck = hdr[2];
    MemoryBarrier();
    if (!(seqCheck & 1))
    {
        const int w = static_cast<int>(hdr[0]);
        const int h = static_cast<int>(hdr[1]);
        const DWORD heartbeat = static_cast<DWORD>(hdr[3]);
        if (w <= 0 || h <= 0 || w > PCC_MAX_WIDTH || h > PCC_MAX_HEIGHT)
        {
            m_hasLastGood = false;
            m_hasOutputCache = false;
            m_lastDeliveredSeq = -1;
            return false;
        }
        if (heartbeat != 0 && (static_cast<DWORD>(GetTickCount64()) - heartbeat) > PCC_HEARTBEAT_STALE_MS)
        {
            m_hasLastGood = false;
            m_hasOutputCache = false;
            m_lastDeliveredSeq = -1;
            return false;
        }
        // Fast path: if sequence hasn't changed since last output frame, reuse converted output buffer!
        if (m_hasOutputCache && seqCheck == m_lastDeliveredSeq &&
            m_outputCacheW == dstW && m_outputCacheH == dstH && m_outputCacheSubtype == subtype &&
            m_outputCacheSize >= expectedDst)
        {
            memcpy(pDest, m_pOutputCache, expectedDst);
            return true;
        }
    }

    size_t neededMax = static_cast<size_t>(PCC_MAX_WIDTH) * PCC_MAX_HEIGHT * 4;
    if (!m_pScratch || m_scratchSize < neededMax)
    {
        delete[] m_pScratch;
        m_pScratch = new (std::nothrow) BYTE[neededMax];
        m_scratchSize = m_pScratch ? neededMax : 0;
    }
    if (!m_pScratch) return false;

    bool valid = false;
    int srcW = 0, srcH = 0;
    LONG acceptedSeq = -1;

    for (int attempt = 0; attempt < 3; ++attempt)
    {
        LONG seq1 = hdr[2];
        MemoryBarrier();
        if (seq1 & 1)
        {
            SwitchToThread();
            continue;
        }
        int w = static_cast<int>(hdr[0]);
        int h = static_cast<int>(hdr[1]);
        DWORD heartbeat = static_cast<DWORD>(hdr[3]);
        if (w <= 0 || h <= 0 || w > PCC_MAX_WIDTH || h > PCC_MAX_HEIGHT)
        {
            m_hasLastGood = false;
            m_hasOutputCache = false;
            m_lastDeliveredSeq = -1;
            return false;
        }
        if (heartbeat != 0 && (static_cast<DWORD>(GetTickCount64()) - heartbeat) > PCC_HEARTBEAT_STALE_MS)
        {
            m_hasLastGood = false;
            m_hasOutputCache = false;
            m_lastDeliveredSeq = -1;
            return false;
        }
        size_t bytes = static_cast<size_t>(w) * static_cast<size_t>(h) * 4;
        memcpy(m_pScratch, m_pView + PCC_SHM_HEADER_BYTES, bytes);
        MemoryBarrier();
        LONG seq2 = hdr[2];
        if (seq1 == seq2 && !(seq2 & 1))
        {
            srcW = w;
            srcH = h;
            acceptedSeq = seq2;
            m_lastSrcW = w;
            m_lastSrcH = h;
            m_hasLastGood = true;
            valid = true;
            break;
        }
    }

    if (!valid)
    {
        if (m_hasOutputCache && m_outputCacheW == dstW && m_outputCacheH == dstH &&
            m_outputCacheSubtype == subtype && m_outputCacheSize >= expectedDst)
        {
            memcpy(pDest, m_pOutputCache, expectedDst);
            return true;
        }
        if (!m_hasLastGood || m_lastSrcW <= 0 || m_lastSrcH <= 0)
            return false;
        srcW = m_lastSrcW;
        srcH = m_lastSrcH;
    }

    if (!m_pOutputCache || m_outputCacheSize < expectedDst)
    {
        delete[] m_pOutputCache;
        m_pOutputCache = new (std::nothrow) BYTE[expectedDst];
        m_outputCacheSize = m_pOutputCache ? expectedDst : 0;
    }

    if (m_pOutputCache && m_outputCacheSize >= expectedDst)
    {
        ConvertTopDownBgraToOutput(m_pScratch, srcW, srcH, m_pOutputCache, dstW, dstH, subtype);
        memcpy(pDest, m_pOutputCache, expectedDst);
        m_outputCacheW = dstW;
        m_outputCacheH = dstH;
        m_outputCacheSubtype = subtype;
        if (acceptedSeq >= 0)
        {
            m_lastDeliveredSeq = acceptedSeq;
            m_hasOutputCache = true;
        }
    }
    else
    {
        ConvertTopDownBgraToOutput(m_pScratch, srcW, srcH, pDest, dstW, dstH, subtype);
    }
    return true;
}

void CPhoneCamOutputPin::RenderStandbyBgraTopDown(BYTE* pDest, int dstW, int dstH)
{
    const int cx = dstW / 2;
    const int cy = dstH / 2;
    const int minDim = std::min(dstW, dstH);
    const int lensOuter = std::max(28, minDim / 9);
    const int lensInner = (lensOuter * 64) / 100;
    const int lensCore = (lensOuter * 34) / 100;
    const int bodyW = (lensOuter * 13) / 5;
    const int bodyH = (lensOuter * 9) / 5;
    const int bx0 = cx - bodyW / 2;
    const int by0 = cy - bodyH / 2 - minDim / 40;
    const int bx1 = bx0 + bodyW;
    const int by1 = by0 + bodyH;
    const int cornerR = std::max(8, lensOuter / 4);
    const int barW = bodyW * 2;
    const int barH = std::max(3, minDim / 150);
    const int barY0 = by1 + std::max(14, minDim / 30);
    const int barX0 = cx - barW / 2;
    const int dotX = bx1 - cornerR;
    const int dotY = by0 + cornerR;
    const int dotR = std::max(3, lensOuter / 12);

    const float invMaxDist = 1.0f / std::max(1.0f, static_cast<float>(std::max(cx, cy)));
    const int bodyCy = (by0 + by1) / 2;

    for (int vy = 0; vy < dstH; ++vy)
    {
        const float dyNorm = (vy - cy) * invMaxDist;
        auto* row = reinterpret_cast<uint32_t*>(pDest + static_cast<size_t>(vy) * dstW * 4);

        const bool inBarY = (vy >= barY0 && vy < barY0 + barH);
        const bool inBodyY = (vy >= by0 && vy < by1);

        for (int x = 0; x < dstW; ++x)
        {
            const float dxNorm = (x - cx) * invMaxDist;
            const float vig = std::min(1.0f, dxNorm * dxNorm + dyNorm * dyNorm);
            int r = static_cast<int>(20.0f - 11.0f * vig);
            int g = static_cast<int>(30.0f - 18.0f * vig);
            int b = static_cast<int>(36.0f - 21.0f * vig);

            if (inBarY && x >= barX0 && x < barX0 + barW)
            {
                const int mid = barX0 + barW / 2;
                const int dist = abs(x - mid);
                const float fade = 1.0f - std::min(1.0f, static_cast<float>(dist) / std::max(1, barW / 2));
                const float a = fade * fade;
                r = static_cast<int>(r + (45 - r) * a);
                g = static_cast<int>(g + (212 - g) * a);
                b = static_cast<int>(b + (191 - b) * a);
            }
            else if (inBodyY && x >= bx0 && x < bx1)
            {
                int rx = 0, ry = 0;
                if (x < bx0 + cornerR) rx = (bx0 + cornerR) - x;
                else if (x >= bx1 - cornerR) rx = x - (bx1 - cornerR - 1);
                if (vy < by0 + cornerR) ry = (by0 + cornerR) - vy;
                else if (vy >= by1 - cornerR) ry = vy - (by1 - cornerR - 1);
                const int cornerDistSq = rx * rx + ry * ry;
                if (cornerDistSq <= cornerR * cornerR)
                {
                    const bool isBorder = (x == bx0 || x == bx1 - 1 || vy == by0 || vy == by1 - 1) ||
                                          (rx > 0 && ry > 0 && cornerDistSq >= (cornerR - 1) * (cornerR - 1));
                    if (isBorder) { r = 38; g = 55; b = 64; }
                    else { r = 23; g = 33; b = 40; }

                    const int ldx = x - cx;
                    const int ldy = vy - bodyCy;
                    const int d2 = ldx * ldx + ldy * ldy;
                    if (d2 <= lensOuter * lensOuter && d2 >= (lensOuter - 3) * (lensOuter - 3))
                    {
                        r = 45; g = 212; b = 191;
                    }
                    else if (d2 <= lensInner * lensInner && d2 >= (lensInner - 2) * (lensInner - 2))
                    {
                        r = 56; g = 80; b = 92;
                    }
                    else if (d2 <= lensCore * lensCore)
                    {
                        r = 12; g = 18; b = 22;
                        const int hx = cx - lensCore / 3;
                        const int hy = bodyCy - lensCore / 3;
                        const int hd2 = (x - hx) * (x - hx) + (vy - hy) * (vy - hy);
                        const int hr = std::max(2, lensCore / 4);
                        if (hd2 <= hr * hr) { r = 90; g = 230; b = 215; }
                    }

                    const int ddx = x - dotX;
                    const int ddy = vy - dotY;
                    if (ddx * ddx + ddy * ddy <= dotR * dotR) { r = 45; g = 212; b = 191; }
                }
            }

            row[x] = 0xFF000000u | (static_cast<uint32_t>(r) << 16) |
                     (static_cast<uint32_t>(g) << 8) | static_cast<uint32_t>(b);
        }
    }
}

void CPhoneCamOutputPin::FillStandbySample(BYTE* pDest, int dstW, int dstH,
                                           const GUID& subtype, size_t dstSize)
{
    const size_t needed = ComputeSampleSize(dstW, dstH, subtype);
    if (dstSize < needed) return;

    if (!m_pStandbyCache || m_standbyCacheSize < needed ||
        m_standbyW != dstW || m_standbyH != dstH || m_standbySubtype != subtype)
    {
        delete[] m_pStandbyCache;
        m_pStandbyCache = new (std::nothrow) BYTE[needed];
        m_standbyCacheSize = m_pStandbyCache ? needed : 0;
        if (!m_pStandbyCache) return;

        const size_t bgraBytes = static_cast<size_t>(dstW) * static_cast<size_t>(dstH) * 4;
        BYTE* pTempBgra = new (std::nothrow) BYTE[bgraBytes];
        if (!pTempBgra) return;
        RenderStandbyBgraTopDown(pTempBgra, dstW, dstH);
        ConvertTopDownBgraToOutput(pTempBgra, dstW, dstH, m_pStandbyCache, dstW, dstH, subtype);
        delete[] pTempBgra;

        m_standbyW = dstW;
        m_standbyH = dstH;
        m_standbySubtype = subtype;
    }

    memcpy(pDest, m_pStandbyCache, needed);
}

void CPhoneCamOutputPin::RunStreamLoop()
{
    timeBeginPeriod(1);
    LARGE_INTEGER freq = {};
    QueryPerformanceFrequency(&freq);
    LARGE_INTEGER nextTick = {};
    QueryPerformanceCounter(&nextTick);

    while (m_bRunning)
    {
        IMemAllocator* pAlloc = nullptr;
        IMemInputPin* pMemInput = nullptr;
        int w = 0, h = 0;
        GUID subtype = MEDIASUBTYPE_RGB32;
        REFERENCE_TIME frameTime = 333333;

        EnterCriticalSection(&m_cs);
        if (!m_bRunning || !m_pAllocator || !m_pMemInputPin)
        {
            LeaveCriticalSection(&m_cs);
            break;
        }
        pAlloc = m_pAllocator;
        pAlloc->AddRef();
        pMemInput = m_pMemInputPin;
        pMemInput->AddRef();
        w = m_width;
        h = m_height;
        subtype = m_subtype;
        frameTime = m_frameTime;
        LeaveCriticalSection(&m_cs);

        IMediaSample* pSample = nullptr;
        HRESULT hr = pAlloc->GetBuffer(&pSample, nullptr, nullptr, 0);
        if (FAILED(hr) || !pSample)
        {
            pAlloc->Release();
            pMemInput->Release();
            if (!m_bRunning) break;
            WaitForSingleObject(m_hStopEvent, 10);
            continue;
        }

        BYTE* pData = nullptr;
        if (SUCCEEDED(pSample->GetPointer(&pData)) && pData)
        {
            const long cap = pSample->GetSize();
            const long needed = static_cast<long>(ComputeSampleSize(w, h, subtype));
            if (cap >= needed)
            {
                if (!FillSampleFromSharedMemory(pData, w, h, subtype, static_cast<size_t>(cap)))
                {
                    FillStandbySample(pData, w, h, subtype, static_cast<size_t>(cap));
                }
                pSample->SetActualDataLength(needed);
            }
        }

        REFERENCE_TIME rtStart = m_frameNumber * frameTime;
        REFERENCE_TIME rtStop = rtStart + frameTime;
        pSample->SetTime(&rtStart, &rtStop);
        pSample->SetSyncPoint(TRUE);
        pSample->SetPreroll(FALSE);
        pSample->SetDiscontinuity(m_firstFrame ? TRUE : FALSE);
        m_firstFrame = false;
        m_frameNumber++;

        hr = pMemInput->Receive(pSample);
        pSample->Release();
        pAlloc->Release();
        pMemInput->Release();

        if (FAILED(hr) && m_bRunning) break;

        LONGLONG intervalTicks = (freq.QuadPart * frameTime) / 10000000LL;
        if (intervalTicks <= 0) intervalTicks = 1;
        nextTick.QuadPart += intervalTicks;

        LARGE_INTEGER now = {};
        QueryPerformanceCounter(&now);
        LONGLONG remainTicks = nextTick.QuadPart - now.QuadPart;
        if (remainTicks > 0)
        {
            DWORD waitMs = static_cast<DWORD>((remainTicks * 1000LL) / freq.QuadPart);
            if (waitMs > 0)
            {
                if (WaitForSingleObject(m_hStopEvent, waitMs) == WAIT_OBJECT_0)
                    break;
            }
        }
        else if (-remainTicks > intervalTicks * 3)
        {
            nextTick = now;
        }
    }
    timeEndPeriod(1);
}

// ============================================================================
// CPhoneCamFilter
// ============================================================================

CPhoneCamFilter::CPhoneCamFilter()
{
    InitializeCriticalSection(&m_cs);
    wcscpy_s(m_name, PCC_FILTER_NAME);
    m_pPin = new (std::nothrow) CPhoneCamOutputPin(this);
    InterlockedIncrement(&g_cObjects);
}

CPhoneCamFilter::~CPhoneCamFilter()
{
    Stop();
    delete m_pPin;
    m_pPin = nullptr;
    if (m_pClock)
    {
        m_pClock->Release();
        m_pClock = nullptr;
    }
    DeleteCriticalSection(&m_cs);
    InterlockedDecrement(&g_cObjects);
}

HRESULT CPhoneCamFilter::CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (pUnkOuter) return CLASS_E_NOAGGREGATION;
    CPhoneCamFilter* p = new (std::nothrow) CPhoneCamFilter();
    if (!p) return E_OUTOFMEMORY;
    if (!p->m_pPin)
    {
        p->Release();
        return E_OUTOFMEMORY;
    }
    HRESULT hr = p->QueryInterface(riid, ppv);
    p->Release();
    return hr;
}

STDMETHODIMP CPhoneCamFilter::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    if (riid == IID_IUnknown || riid == IID_IPersist ||
        riid == IID_IMediaFilter || riid == IID_IBaseFilter)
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
    *ppv = nullptr;
    return E_NOINTERFACE;
}

STDMETHODIMP_(ULONG) CPhoneCamFilter::AddRef() { return static_cast<ULONG>(InterlockedIncrement(&m_cRef)); }
STDMETHODIMP_(ULONG) CPhoneCamFilter::Release()
{
    LONG r = InterlockedDecrement(&m_cRef);
    if (r == 0) delete this;
    return static_cast<ULONG>(r);
}

STDMETHODIMP CPhoneCamFilter::GetClassID(CLSID* pClassID)
{
    if (!pClassID) return E_POINTER;
    *pClassID = CLSID_PhoneCamConnect;
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::Stop()
{
    EnterCriticalSection(&m_cs);
    m_state = State_Stopped;
    CPhoneCamOutputPin* pin = m_pPin;
    LeaveCriticalSection(&m_cs);
    if (pin) return pin->Inactive();
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::Pause()
{
    EnterCriticalSection(&m_cs);
    FILTER_STATE prev = m_state;
    m_state = State_Paused;
    CPhoneCamOutputPin* pin = m_pPin;
    LeaveCriticalSection(&m_cs);
    if (prev == State_Stopped && pin)
    {
        HRESULT hr = pin->Active();
        if (FAILED(hr)) return hr;
    }
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::Run(REFERENCE_TIME)
{
    EnterCriticalSection(&m_cs);
    FILTER_STATE prev = m_state;
    m_state = State_Running;
    CPhoneCamOutputPin* pin = m_pPin;
    LeaveCriticalSection(&m_cs);
    if (prev == State_Stopped && pin)
    {
        return pin->Active();
    }
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::GetState(DWORD, FILTER_STATE* State)
{
    if (!State) return E_POINTER;
    EnterCriticalSection(&m_cs);
    *State = m_state;
    HRESULT hr = (m_state == State_Paused) ? VFW_S_CANT_CUE : S_OK;
    LeaveCriticalSection(&m_cs);
    return hr;
}

STDMETHODIMP CPhoneCamFilter::SetSyncSource(IReferenceClock* pClock)
{
    EnterCriticalSection(&m_cs);
    if (m_pClock) m_pClock->Release();
    m_pClock = pClock;
    if (m_pClock) m_pClock->AddRef();
    LeaveCriticalSection(&m_cs);
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::GetSyncSource(IReferenceClock** pClock)
{
    if (!pClock) return E_POINTER;
    EnterCriticalSection(&m_cs);
    *pClock = m_pClock;
    if (*pClock) (*pClock)->AddRef();
    LeaveCriticalSection(&m_cs);
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::EnumPins(IEnumPins** ppEnum)
{
    if (!ppEnum) return E_POINTER;
    CEnumPins* p = new (std::nothrow) CEnumPins(m_pPin, 0);
    if (!p) return E_OUTOFMEMORY;
    *ppEnum = p;
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::FindPin(LPCWSTR Id, IPin** ppPin)
{
    if (!Id || !ppPin) return E_POINTER;
    if (wcscmp(Id, PCC_PIN_ID) == 0 && m_pPin)
    {
        *ppPin = static_cast<IPin*>(m_pPin);
        (*ppPin)->AddRef();
        return S_OK;
    }
    *ppPin = nullptr;
    return VFW_E_NOT_FOUND;
}

STDMETHODIMP CPhoneCamFilter::QueryFilterInfo(FILTER_INFO* pInfo)
{
    if (!pInfo) return E_POINTER;
    EnterCriticalSection(&m_cs);
    wcscpy_s(pInfo->achName, m_name);
    pInfo->pGraph = m_pGraph;
    if (pInfo->pGraph) pInfo->pGraph->AddRef();
    LeaveCriticalSection(&m_cs);
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::JoinFilterGraph(IFilterGraph* pGraph, LPCWSTR pName)
{
    EnterCriticalSection(&m_cs);
    m_pGraph = pGraph;
    if (pName && pName[0] != L'\0')
        wcscpy_s(m_name, pName);
    else
        wcscpy_s(m_name, PCC_FILTER_NAME);
    LeaveCriticalSection(&m_cs);
    return S_OK;
}

STDMETHODIMP CPhoneCamFilter::QueryVendorInfo(LPWSTR* pVendorInfo)
{
    return CopyWideStringCoTask(L"PhoneCam Connect", pVendorInfo);
}

STDMETHODIMP_(ULONG) CPhoneCamFilter::GetMiscFlags()
{
    return AM_FILTER_MISC_FLAGS_IS_SOURCE;
}

// ============================================================================
// DLL Entry Points & Registration
// ============================================================================

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ulReason, LPVOID)
{
    if (ulReason == DLL_PROCESS_ATTACH)
    {
        g_hInst = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (rclsid != CLSID_PhoneCamConnect) return CLASS_E_CLASSNOTAVAILABLE;
    CClassFactory* pFactory = new (std::nothrow) CClassFactory();
    if (!pFactory) return E_OUTOFMEMORY;
    HRESULT hr = pFactory->QueryInterface(riid, ppv);
    pFactory->Release();
    return hr;
}

STDAPI DllCanUnloadNow()
{
    return (g_cObjects == 0 && g_cLocks == 0) ? S_OK : S_FALSE;
}

STDAPI DllRegisterServer()
{
    wchar_t modulePath[MAX_PATH] = {};
    if (GetModuleFileNameW(g_hInst, modulePath, MAX_PATH) == 0)
        return HRESULT_FROM_WIN32(GetLastError());

    wchar_t clsidStr[64] = {};
    if (StringFromGUID2(CLSID_PhoneCamConnect, clsidStr, 64) == 0)
        return E_FAIL;

    wchar_t clsidKeyPath[128] = {};
    swprintf_s(clsidKeyPath, L"CLSID\\%s", clsidStr);
    wchar_t inprocKeyPath[160] = {};
    swprintf_s(inprocKeyPath, L"CLSID\\%s\\InprocServer32", clsidStr);

    HKEY hKey = nullptr;
    LONG rc = RegCreateKeyExW(HKEY_CLASSES_ROOT, clsidKeyPath, 0, nullptr,
                              REG_OPTION_NON_VOLATILE, KEY_WRITE, nullptr, &hKey, nullptr);
    if (rc != ERROR_SUCCESS) return HRESULT_FROM_WIN32(rc);
    HRESULT hr = SetRegString(hKey, nullptr, PCC_FILTER_NAME);
    RegCloseKey(hKey);
    if (FAILED(hr)) return hr;

    rc = RegCreateKeyExW(HKEY_CLASSES_ROOT, inprocKeyPath, 0, nullptr,
                         REG_OPTION_NON_VOLATILE, KEY_WRITE, nullptr, &hKey, nullptr);
    if (rc != ERROR_SUCCESS) return HRESULT_FROM_WIN32(rc);
    hr = SetRegString(hKey, nullptr, modulePath);
    if (SUCCEEDED(hr)) hr = SetRegString(hKey, L"ThreadingModel", L"Both");
    RegCloseKey(hKey);
    if (FAILED(hr)) return hr;

    IFilterMapper2* pMapper = nullptr;
    hr = CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER,
                          IID_IFilterMapper2, reinterpret_cast<void**>(&pMapper));
    if (SUCCEEDED(hr))
    {
        REGPINTYPES pinTypes[3] = {
            { &MEDIATYPE_Video, &MEDIASUBTYPE_RGB32 },
            { &MEDIATYPE_Video, &MEDIASUBTYPE_YUY2 },
            { &MEDIATYPE_Video, &MEDIASUBTYPE_NV12 },
        };
        REGFILTERPINS2 pin = {};
        pin.dwFlags = REG_PINFLAG_B_OUTPUT;
        pin.cInstances = 1;
        pin.nMediaTypes = 3;
        pin.lpMediaType = pinTypes;
        pin.clsPinCategory = &PIN_CATEGORY_CAPTURE;

        REGFILTER2 rf = {};
        rf.dwVersion = 2;
        rf.dwMerit = MERIT_DO_NOT_USE;
        rf.cPins2 = 1;
        rf.rgPins2 = &pin;

        IMoniker* pMoniker = nullptr;
        hr = pMapper->RegisterFilter(CLSID_PhoneCamConnect, PCC_FILTER_NAME,
                                     &pMoniker, &CLSID_VideoInputDeviceCategory,
                                     PCC_FILTER_NAME, &rf);
        if (pMoniker) pMoniker->Release();
        pMapper->Release();
    }
    return hr;
}

STDAPI DllUnregisterServer()
{
    IFilterMapper2* pMapper = nullptr;
    HRESULT hr = CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER,
                                  IID_IFilterMapper2, reinterpret_cast<void**>(&pMapper));
    if (SUCCEEDED(hr))
    {
        pMapper->UnregisterFilter(&CLSID_VideoInputDeviceCategory, PCC_FILTER_NAME, CLSID_PhoneCamConnect);
        pMapper->Release();
    }

    wchar_t clsidStr[64] = {};
    if (StringFromGUID2(CLSID_PhoneCamConnect, clsidStr, 64) > 0)
    {
        wchar_t clsidKeyPath[128] = {};
        swprintf_s(clsidKeyPath, L"CLSID\\%s", clsidStr);
        DeleteRegistryTree(HKEY_CLASSES_ROOT, clsidKeyPath);
    }
    return S_OK;
}
