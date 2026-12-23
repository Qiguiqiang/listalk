// Build-time only: get actual REGFILTER2 registration data from the Windows
// Filter Mapper. No registry mutations; the MSI declares its own exact values.
#include <cstdio>
#include <dshow.h>
#include <windows.h>
const GUID iidFilterData = {0x97f7c4d4,
                            0x547b,
                            0x4a5f,
                            {0x83, 0x32, 0x53, 0x64, 0x30, 0xad, 0x2e, 0x4d}};
struct IFilterBlob : IUnknown {
  virtual HRESULT STDMETHODCALLTYPE ParseFilterData(BYTE *, ULONG, BYTE **) = 0;
  virtual HRESULT STDMETHODCALLTYPE CreateFilterData(REGFILTER2 *, BYTE **,
                                                     ULONG *) = 0;
};
int main() {
  auto init = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
  if (FAILED(init))
    return 1;
  IFilterBlob *blob = nullptr;
  auto hr = CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER,
                             iidFilterData, (void **)&blob);
  REGPINTYPES type{&MEDIATYPE_Video, &MEDIASUBTYPE_RGB24};
  REGFILTERPINS2 pin{};
  pin.dwFlags = REG_PINFLAG_B_OUTPUT;
  pin.cInstances = 1;
  pin.nMediaTypes = 1;
  pin.lpMediaType = &type;
  pin.clsPinCategory = &PIN_CATEGORY_CAPTURE;
  REGFILTER2 f{};
  f.dwVersion = 2;
  f.dwMerit = MERIT_DO_NOT_USE;
  f.cPins2 = 1;
  f.rgPins2 = &pin;
  BYTE *b = nullptr;
  ULONG n = 0;
  if (SUCCEEDED(hr))
    hr = blob->CreateFilterData(&f, &b, &n);
  if (SUCCEEDED(hr) && b && n && n < 65536) {
    for (ULONG i = 0; i < n; ++i)
      printf("%02X", b[i]);
    puts("");
  } else {
    fprintf(stderr, "Filter Mapper HRESULT: 0x%08lx\n", (unsigned long)hr);
    hr = E_FAIL;
  }
  if (blob)
    blob->Release();
  CoTaskMemFree(b);
  CoUninitialize();
  return FAILED(hr) ? 1 : 0;
}
