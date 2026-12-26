// SPDX-License-Identifier: Apache-2.0
// Checks the camera DLL the way an app uses it, with made-up pictures. Loads
// the DLL directly: no registration, no real camera, no phone.
//   CameraChecks.exe LisTalkCamera64.dll
#define NOMINMAX
#include "BgrOutput.h"
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <dshow.h>
#include <sddl.h>
#include <string>
#include <vector>
#include <windows.h>
using namespace listalk;

static void Want(bool ok, const char *what) {
  printf("%s %s\n", ok ? "PASS" : "FAIL", what);
  if (!ok) exit(1);
}

// ---------------------------------------------------------------- pixels

static std::vector<uint8_t> Bars(int w, int h) { // left half red, right half green
  std::vector<uint8_t> p(size_t(w) * h * 4, 255);
  for (int i = 0; i < w * h; ++i) {
    const bool left = i % w < w / 2;
    p[i * 4] = 0;
    p[i * 4 + 1] = left ? 0 : 255;
    p[i * 4 + 2] = left ? 255 : 0;
  }
  return p;
}
static char At(const Canvas &c, int x, int y) {
  const uint8_t *p = &c.px[(size_t(y) * c.w + x) * 4];
  return p[2] > 200 && p[1] < 50 ? 'R' : p[1] > 200 && p[2] < 50 ? 'G' : p[0] + p[1] + p[2] < 30 ? '-' : '?';
}
static std::string Look(const Canvas &c) { // centre-left, centre-right, centre-top, centre-bottom, corner
  return {At(c, c.w / 2 - c.w / 8, c.h / 2), At(c, c.w / 2 + c.w / 8, c.h / 2), At(c, c.w / 2, c.h / 8),
          At(c, c.w / 2, c.h * 7 / 8), At(c, 2, 2)};
}

static void PixelChecks() {
  Canvas c;
  c.Reset(640, 360);
  const auto wide = Bars(320, 180);
  Fit(wide.data(), 320, 180, 0, false, c);
  Want(At(c, 100, 180) == 'R' && At(c, 540, 180) == 'G' && At(c, 2, 2) == 'R', "same shape fills the picture");
  Fit(wide.data(), 320, 180, 180, false, c);
  Want(At(c, 100, 180) == 'G' && At(c, 540, 180) == 'R', "upside-down phone");
  Fit(wide.data(), 320, 180, 90, false, c); // turned clockwise: the left half ends up on top
  Want(At(c, 320, 60) == 'R' && At(c, 320, 300) == 'G' && At(c, 100, 180) == '-', "upright phone, bars at the sides");
  Fit(wide.data(), 320, 180, 270, false, c);
  Want(At(c, 320, 60) == 'G' && At(c, 320, 300) == 'R' && Look(c)[4] == '-', "upright phone the other way round");
  Fit(wide.data(), 320, 180, 0, true, c);
  Want(At(c, 100, 180) == 'G' && At(c, 540, 180) == 'R', "mirrored picture");
  const auto square = Bars(200, 200);
  Fit(square.data(), 200, 200, 0, false, c);
  Want(At(c, 60, 180) == '-' && At(c, 250, 180) == 'R' && At(c, 390, 180) == 'G' && At(c, 600, 180) == '-', "never stretched");

  std::vector<uint8_t> same(640 * 360 * 4);
  for (size_t i = 0; i < same.size(); ++i) same[i] = i % 4 == 3 ? 0 : uint8_t(i * 7 + i / 911);
  Fit(same.data(), 640, 360, 0, false, c);
  Want(std::equal(same.begin(), same.end(), c.px.begin()), "same size is copied exactly");

  Fit(wide.data(), 320, 180, 0, false, c);
  std::vector<uint8_t> out(FrameBytes(Pixel::Bgr24, 640, 360));
  Convert(c, Pixel::Bgr24, out.data());
  Want(out[2] > 200 && out[639 * 3 + 1] > 200, "RGB24");
  const auto red = [](uint8_t y, uint8_t u, uint8_t v) { return abs(y - 82) < 3 && abs(u - 90) < 3 && abs(v - 240) < 3; };
  out.assign(FrameBytes(Pixel::Yuy2, 640, 360), 0);
  Convert(c, Pixel::Yuy2, out.data());
  Want(red(out[0], out[1], out[3]) && red(out[2], out[1], out[3]), "YUY2 red");
  out.assign(FrameBytes(Pixel::Nv12, 640, 360), 0);
  Convert(c, Pixel::Nv12, out.data());
  Want(red(out[0], out[640 * 360], out[640 * 360 + 1]), "NV12 red");
  out.assign(FrameBytes(Pixel::I420, 640, 360), 0);
  Convert(c, Pixel::I420, out.data());
  Want(red(out[0], out[640 * 360], out[640 * 360 * 5 / 4]), "I420 red");
}

// ------------------------------------------------------ publisher and consumer

struct Publisher { // the app's side of the shared memory
  HANDLE h = nullptr;
  uint8_t *p = nullptr;
  Publisher() {
    HANDLE t = nullptr;
    OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &t);
    DWORD n = 0;
    GetTokenInformation(t, TokenUser, nullptr, 0, &n);
    std::vector<BYTE> b(n);
    GetTokenInformation(t, TokenUser, b.data(), n, &n);
    CloseHandle(t);
    wchar_t *sid = nullptr;
    ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER *>(b.data())->User.Sid, &sid);
    h = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, srvcam::kTotalBytes,
                           (std::wstring(L"Local\\LisTalk.CameraFrames.v2.") + sid).c_str());
    Want(h && GetLastError() != ERROR_ALREADY_EXISTS, "no other publisher (quit LisTalkCam first)");
    LocalFree(sid);
    p = static_cast<uint8_t *>(MapViewOfFile(h, FILE_MAP_WRITE, 0, 0, srvcam::kTotalBytes));
    srvcam::WriterInit(p);
  }
  ~Publisher() {
    UnmapViewOfFile(p);
    CloseHandle(h);
  }
  void Red() {
    LARGE_INTEGER t, f;
    QueryPerformanceCounter(&t);
    QueryPerformanceFrequency(&f);
    std::vector<uint8_t> px(320 * 180 * 4, 0);
    for (size_t i = 2; i < px.size(); i += 4) px[i] = 255;
    srvcam::WriterPublish(p, px.data(), 320, 180, 320 * 4, 30, 0, false,
                          t.QuadPart / f.QuadPart * 1000000 + t.QuadPart % f.QuadPart * 1000000 / f.QuadPart);
  }
  void Off() { srvcam::StoreU32(p + srvcam::kOffActive, 0); }
};

struct Sink final : IPin, IMemInputPin { // the least an app's own input pin has to do
  std::atomic<int> red{0}, card{0}, black{0}, samples{0};
  std::atomic<long long> firstStart{-1}, lastStart{-1};
  GUID subtype{};
  int w = 0, h = 0;
  size_t bytes = 0;
  IMemAllocator *alloc = nullptr;
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    *p = id == IID_IUnknown || id == IID_IPin ? static_cast<void *>(static_cast<IPin *>(this))
         : id == IID_IMemInputPin             ? static_cast<void *>(static_cast<IMemInputPin *>(this))
                                              : nullptr;
    return *p ? S_OK : E_NOINTERFACE;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return 2; }
  STDMETHODIMP_(ULONG) Release() override { return 1; }
  STDMETHODIMP Connect(IPin *, const AM_MEDIA_TYPE *) override { return E_NOTIMPL; }
  STDMETHODIMP ReceiveConnection(IPin *, const AM_MEDIA_TYPE *mt) override {
    const auto v = reinterpret_cast<const VIDEOINFOHEADER *>(mt->pbFormat);
    subtype = mt->subtype;
    w = v->bmiHeader.biWidth;
    h = v->bmiHeader.biHeight;
    bytes = mt->lSampleSize;
    return S_OK;
  }
  STDMETHODIMP Disconnect() override {
    if (alloc) alloc->Release();
    alloc = nullptr;
    return S_OK;
  }
  STDMETHODIMP ConnectedTo(IPin **) override { return VFW_E_NOT_CONNECTED; }
  STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE *) override { return E_NOTIMPL; }
  STDMETHODIMP QueryPinInfo(PIN_INFO *) override { return E_NOTIMPL; }
  STDMETHODIMP QueryDirection(PIN_DIRECTION *p) override { *p = PINDIR_INPUT; return S_OK; }
  STDMETHODIMP QueryId(LPWSTR *) override { return E_NOTIMPL; }
  STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE *) override { return S_OK; }
  STDMETHODIMP EnumMediaTypes(IEnumMediaTypes **) override { return E_NOTIMPL; }
  STDMETHODIMP QueryInternalConnections(IPin **, ULONG *) override { return E_NOTIMPL; }
  STDMETHODIMP EndOfStream() override { return S_OK; }
  STDMETHODIMP BeginFlush() override { return S_OK; }
  STDMETHODIMP EndFlush() override { return S_OK; }
  STDMETHODIMP NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override { return S_OK; }
  STDMETHODIMP GetAllocator(IMemAllocator **) override { return VFW_E_NO_ALLOCATOR; }
  STDMETHODIMP NotifyAllocator(IMemAllocator *a, BOOL) override {
    a->AddRef();
    if (alloc) alloc->Release();
    alloc = a;
    return S_OK;
  }
  STDMETHODIMP GetAllocatorRequirements(ALLOCATOR_PROPERTIES *) override { return E_NOTIMPL; }
  STDMETHODIMP Receive(IMediaSample *s) override {
    BYTE *b = nullptr;
    s->GetPointer(&b);
    if (size_t(s->GetActualDataLength()) != bytes) return E_FAIL;
    REFERENCE_TIME a = 0, z = 0;
    if (SUCCEEDED(s->GetTime(&a, &z))) {
      if (firstStart < 0) firstStart = a;
      lastStart = a;
    }
    // The middle of the picture is red while sharing; the card has text there
    // and a dark, not quite black, background.
    const size_t mid = size_t(h / 2) * w + w / 2;
    bool isRed, isBlack;
    if (subtype == MEDIASUBTYPE_RGB24) {
      const BYTE *m = b + size_t(h / 2) * ((w * 3 + 3) & ~3) + size_t(w / 2) * 3;
      isRed = m[2] > 200 && m[1] < 50;
      isBlack = b[0] + b[1] + b[2] == 0;
    } else {
      const BYTE y = subtype == MEDIASUBTYPE_YUY2 ? b[mid * 2] : b[mid];
      isRed = abs(y - 82) < 3;
      isBlack = b[0] <= 16;
    }
    ++samples;
    ++(isRed ? red : isBlack ? black : card);
    return S_OK;
  }
  STDMETHODIMP ReceiveMultiple(IMediaSample **s, long n, long *got) override {
    for (*got = 0; *got < n; ++*got)
      if (FAILED(Receive(s[*got]))) return E_FAIL;
    return S_OK;
  }
  STDMETHODIMP ReceiveCanBlock() override { return S_FALSE; }
};

static bool Grows(std::atomic<int> &v, int by) {
  const int from = v;
  for (int i = 0; i < 100; ++i, Sleep(30))
    if (v >= from + by) return true;
  return false;
}

static void DllChecks(const wchar_t *path) {
  const auto dll = LoadLibraryW(path);
  Want(dll != nullptr, "DLL loads");
  using GetClass = HRESULT(STDAPICALLTYPE *)(REFCLSID, REFIID, void **);
  const auto get = reinterpret_cast<GetClass>(GetProcAddress(dll, "DllGetClassObject"));
  const CLSID id = {0x6498238a, 0xa223, 0x4ec8, {0xb9, 0x25, 0x11, 0x3a, 0xf8, 0xc5, 0x2b, 0x32}};
  IClassFactory *factory = nullptr;
  IBaseFilter *source = nullptr;
  Want(get && SUCCEEDED(get(id, IID_IClassFactory, reinterpret_cast<void **>(&factory))) &&
           SUCCEEDED(factory->CreateInstance(nullptr, IID_IBaseFilter, reinterpret_cast<void **>(&source))),
       "camera is created");
  IEnumPins *pins = nullptr;
  IPin *pin = nullptr;
  source->EnumPins(&pins);
  Want(pins && pins->Next(1, &pin, nullptr) == S_OK, "one capture pin");
  pins->Release();
  IKsPropertySet *props = nullptr;
  GUID category{};
  DWORD len = 0;
  pin->QueryInterface(IID_IKsPropertySet, reinterpret_cast<void **>(&props));
  Want(props && SUCCEEDED(props->Get(AMPROPSETID_Pin, AMPROPERTY_PIN_CATEGORY, nullptr, 0, &category, sizeof category, &len)) &&
           category == PIN_CATEGORY_CAPTURE, "pin says it is a camera");
  props->Release();
  IAMStreamConfig *config = nullptr;
  pin->QueryInterface(IID_IAMStreamConfig, reinterpret_cast<void **>(&config));
  int count = 0, size = 0;
  Want(config && SUCCEEDED(config->GetNumberOfCapabilities(&count, &size)) && count == 12 &&
           size == sizeof(VIDEO_STREAM_CONFIG_CAPS), "twelve formats");

  Publisher phone;
  for (int i = 0; i < count; ++i) {
    Sink app;
    AM_MEDIA_TYPE *mt = nullptr;
    VIDEO_STREAM_CONFIG_CAPS caps{};
    config->GetStreamCaps(i, &mt, reinterpret_cast<BYTE *>(&caps));
    char name[80];
    snprintf(name, sizeof name, "%dx%d %.4s", int(caps.MaxOutputSize.cx), int(caps.MaxOutputSize.cy),
             mt->subtype == MEDIASUBTYPE_RGB24 ? "RGB" : reinterpret_cast<const char *>(&mt->subtype.Data1));
    Want(SUCCEEDED(config->SetFormat(mt)) && SUCCEEDED(pin->Connect(&app, nullptr)) && app.subtype == mt->subtype &&
             app.w == caps.MaxOutputSize.cx, name);
    CoTaskMemFree(mt->pbFormat);
    CoTaskMemFree(mt);
    phone.Off();
    source->Run(0);
    Want(Grows(app.card, 2) && !app.red, "  no phone: a card, not black");
    phone.Red();
    Want(Grows(app.red, 2), "  sharing: the phone picture");
    phone.Off();
    Want(Grows(app.card, 2) && !app.black, "  switched off: the card again");
    source->Stop();
    const int after = app.samples;
    Sleep(100);
    Want(app.samples == after, "  nothing after stop");
    Want(pin->Disconnect() == S_OK, "  disconnects");
    app.Disconnect();
  }

  // Choosing nothing: what the simplest apps do.
  Sink app;
  config->SetFormat(nullptr);
  AM_MEDIA_TYPE open{};
  open.majortype = MEDIATYPE_Video;
  open.subtype = MEDIASUBTYPE_RGB24;
  Want(SUCCEEDED(pin->Connect(&app, &open)) && app.w == 1280 && app.subtype == MEDIASUBTYPE_RGB24, "half-open request");
  IReferenceClock *clock = nullptr;
  CoCreateInstance(CLSID_SystemClock, nullptr, CLSCTX_INPROC_SERVER, IID_IReferenceClock, reinterpret_cast<void **>(&clock));
  REFERENCE_TIME now = 0;
  clock->GetTime(&now);
  source->SetSyncSource(clock);
  phone.Red();
  source->Run(now);
  Sleep(1000);
  const int inOneSecond = app.samples;
  printf("     %d pictures in one second, stamped %.0f to %.0f ms\n", inOneSecond, app.firstStart / 1e4, app.lastStart / 1e4);
  Want(inOneSecond >= 26 && inOneSecond <= 34, "about 30 pictures a second");
  Want(app.lastStart > 9000000 && app.lastStart < 11000000, "stamped with the graph clock");
  Sleep(1200);
  Want(Grows(app.card, 1), "phone gone without a word: the card, not a frozen picture");
  Want(source->Pause() == S_OK && source->Run(now) == S_OK && Grows(app.samples, 2), "pause and resume");
  source->Stop();
  pin->Disconnect();
  app.Disconnect();
  source->SetSyncSource(nullptr);
  clock->Release();
  config->Release();
  pin->Release();
  source->Release();
  factory->Release();
  const auto idle = reinterpret_cast<HRESULT(STDAPICALLTYPE *)()>(GetProcAddress(dll, "DllCanUnloadNow"));
  Want(idle && idle() == S_OK, "nothing left behind");
}

int wmain(int argc, wchar_t **argv) {
  PixelChecks();
  if (argc > 1) {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    DllChecks(argv[1]);
    CoUninitialize();
  }
  puts("ALL PASS");
  return 0;
}
