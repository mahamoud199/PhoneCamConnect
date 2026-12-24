// Verification harness for PhoneCamConnectFilter.dll (runs without admin rights).
// Loads the DLL directly, instantiates CLSID_PhoneCamConnect via DllGetClassObject,
// verifies DirectShow interfaces, pin/media types (RGB32, YUY2, NV12), IAMStreamConfig,
// IKsPropertySet, state transitions, and clean COM unloading.
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <dshow.h>
#include <initguid.h>
#include <stdio.h>
#include <stdint.h>

DEFINE_GUID(CLSID_PhoneCamConnect,
    0x7e3a1c2e, 0x9b4d, 0x4f6a, 0xa1, 0xc2, 0x50, 0x48, 0x6f, 0x6e, 0x65, 0x43);

typedef HRESULT (STDAPICALLTYPE *PFN_DllGetClassObject)(REFCLSID, REFIID, void**);
typedef HRESULT (STDAPICALLTYPE *PFN_DllCanUnloadNow)();

static void Check(bool cond, const char* msg)
{
    if (!cond)
    {
        fprintf(stderr, "FAIL: %s\n", msg);
        exit(1);
    }
    printf("PASS: %s\n", msg);
}

int wmain(int argc, wchar_t* argv[])
{
    const wchar_t* dllPath = (argc > 1) ? argv[1] : L"PhoneCamConnectFilter.dll";
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    Check(SUCCEEDED(hr), "CoInitializeEx");

    HMODULE hMod = LoadLibraryW(dllPath);
    Check(hMod != nullptr, "LoadLibraryW(PhoneCamConnectFilter.dll)");

    auto pGetClassObj = reinterpret_cast<PFN_DllGetClassObject>(GetProcAddress(hMod, "DllGetClassObject"));
    auto pCanUnload = reinterpret_cast<PFN_DllCanUnloadNow>(GetProcAddress(hMod, "DllCanUnloadNow"));
    Check(pGetClassObj != nullptr && pCanUnload != nullptr, "Exported DllGetClassObject & DllCanUnloadNow");
    Check(GetProcAddress(hMod, "DllRegisterServer") != nullptr, "Exported DllRegisterServer");
    Check(GetProcAddress(hMod, "DllUnregisterServer") != nullptr, "Exported DllUnregisterServer");

    {
        IClassFactory* pFactory = nullptr;
        hr = pGetClassObj(CLSID_PhoneCamConnect, IID_IClassFactory, reinterpret_cast<void**>(&pFactory));
        Check(SUCCEEDED(hr) && pFactory, "DllGetClassObject(CLSID_PhoneCamConnect)");

        IBaseFilter* pFilter = nullptr;
        hr = pFactory->CreateInstance(nullptr, IID_IBaseFilter, reinterpret_cast<void**>(&pFilter));
        pFactory->Release();
        Check(SUCCEEDED(hr) && pFilter, "CreateInstance(IBaseFilter)");

        CLSID clsid = {};
        Check(SUCCEEDED(pFilter->GetClassID(&clsid)) && clsid == CLSID_PhoneCamConnect, "GetClassID matches");

        IAMFilterMiscFlags* pMisc = nullptr;
        hr = pFilter->QueryInterface(IID_IAMFilterMiscFlags, reinterpret_cast<void**>(&pMisc));
        Check(SUCCEEDED(hr) && (pMisc->GetMiscFlags() & AM_FILTER_MISC_FLAGS_IS_SOURCE) != 0,
              "IAMFilterMiscFlags IS_SOURCE");
        if (pMisc) pMisc->Release();

        IEnumPins* pEnumPins = nullptr;
        hr = pFilter->EnumPins(&pEnumPins);
        Check(SUCCEEDED(hr) && pEnumPins, "EnumPins");

        IPin* pPin = nullptr;
        ULONG fetched = 0;
        hr = pEnumPins->Next(1, &pPin, &fetched);
        pEnumPins->Release();
        Check(hr == S_OK && fetched == 1 && pPin, "Output pin enumerated");

        PIN_DIRECTION dir = PINDIR_INPUT;
        Check(SUCCEEDED(pPin->QueryDirection(&dir)) && dir == PINDIR_OUTPUT, "Pin direction is OUTPUT");

        IKsPropertySet* pKs = nullptr;
        hr = pPin->QueryInterface(IID_IKsPropertySet, reinterpret_cast<void**>(&pKs));
        Check(SUCCEEDED(hr) && pKs, "QueryInterface(IKsPropertySet)");
        GUID category = {};
        DWORD returned = 0;
        hr = pKs->Get(AMPROPSETID_Pin, AMPROPERTY_PIN_CATEGORY, nullptr, 0, &category, sizeof(category), &returned);
        Check(SUCCEEDED(hr) && returned == sizeof(GUID) && category == PIN_CATEGORY_CAPTURE,
              "PIN_CATEGORY_CAPTURE reported");
        pKs->Release();

        IAMStreamConfig* pCfg = nullptr;
        hr = pPin->QueryInterface(IID_IAMStreamConfig, reinterpret_cast<void**>(&pCfg));
        Check(SUCCEEDED(hr) && pCfg, "QueryInterface(IAMStreamConfig)");
        int count = 0, size = 0;
        Check(SUCCEEDED(pCfg->GetNumberOfCapabilities(&count, &size)) && count == 12 &&
                  size == static_cast<int>(sizeof(VIDEO_STREAM_CONFIG_CAPS)),
              "GetNumberOfCapabilities == 12 (RGB32 + YUY2 + NV12)");

        bool sawRgb32 = false, sawYuy2 = false, sawNv12 = false;
        for (int i = 0; i < count; ++i)
        {
            AM_MEDIA_TYPE* pCapMt = nullptr;
            VIDEO_STREAM_CONFIG_CAPS capScc = {};
            hr = pCfg->GetStreamCaps(i, &pCapMt, reinterpret_cast<BYTE*>(&capScc));
            bool validSub = pCapMt && (pCapMt->subtype == MEDIASUBTYPE_RGB32 ||
                                       pCapMt->subtype == MEDIASUBTYPE_YUY2 ||
                                       pCapMt->subtype == MEDIASUBTYPE_NV12);
            Check(SUCCEEDED(hr) && validSub, "GetStreamCaps(i) valid subtype");
            if (pCapMt->subtype == MEDIASUBTYPE_RGB32) sawRgb32 = true;
            if (pCapMt->subtype == MEDIASUBTYPE_YUY2) sawYuy2 = true;
            if (pCapMt->subtype == MEDIASUBTYPE_NV12) sawNv12 = true;
            Check(SUCCEEDED(pCfg->SetFormat(pCapMt)) && pPin->QueryAccept(pCapMt) == S_OK,
                  "SetFormat + QueryAccept succeeded");
            if (pCapMt->pbFormat) CoTaskMemFree(pCapMt->pbFormat);
            CoTaskMemFree(pCapMt);
        }
        Check(sawRgb32 && sawYuy2 && sawNv12, "RGB32, YUY2, and NV12 all exposed");

        // Restore default RGB32 1280x720@30
        AM_MEDIA_TYPE* pmt = nullptr;
        VIDEO_STREAM_CONFIG_CAPS caps = {};
        hr = pCfg->GetStreamCaps(0, &pmt, reinterpret_cast<BYTE*>(&caps));
        Check(SUCCEEDED(hr) && pmt && pmt->subtype == MEDIASUBTYPE_RGB32, "GetStreamCaps(0) default RGB32");
        Check(SUCCEEDED(pCfg->SetFormat(pmt)), "SetFormat(1280x720@30 RGB32)");
        if (pmt->pbFormat) CoTaskMemFree(pmt->pbFormat);
        CoTaskMemFree(pmt);
        pCfg->Release();

        FILTER_STATE st = State_Running;
        Check(pFilter->GetState(0, &st) == S_OK && st == State_Stopped, "Initial state Stopped");
        Check(SUCCEEDED(pFilter->Pause()), "Pause succeeded");
        Check(pFilter->GetState(0, &st) == VFW_S_CANT_CUE && st == State_Paused, "Paused returns VFW_S_CANT_CUE");
        Check(SUCCEEDED(pFilter->Stop()), "Stop succeeded");

        pPin->Release();
        pFilter->Release();
    }

    Check(pCanUnload() == S_OK, "DllCanUnloadNow == S_OK (no leaked COM refs)");
    FreeLibrary(hMod);
    CoUninitialize();
    printf("All DirectShow filter checks passed.\n");
    return 0;
}
