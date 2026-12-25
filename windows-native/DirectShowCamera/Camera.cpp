// SPDX-License-Identifier: Apache-2.0
// "LisTalk Camera": a user-mode DirectShow capture source that shows the phone
// picture LisTalk publishes for the current Windows user. Whichever app opens
// the camera loads this DLL. It cannot switch the phone camera on, touches no
// device and registers nothing itself: LisTalk writes the per-user
// registration (DesktopCamera.cs).
#define NOMINMAX
#include "BgrOutput.h"
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cwchar>
#include <dshow.h>
#include <iterator>
#include <mutex>
#include <new>
#include <sddl.h>
#include <string>
#include <thread>
#include <vector>
#include <windows.h>

namespace {
using listalk::Canvas;
using listalk::FrameBytes;
using listalk::Pixel;

const CLSID kCamera = {0x6498238a, 0xa223, 0x4ec8, {0xb9, 0x25, 0x11, 0x3a, 0xf8, 0xc5, 0x2b, 0x32}};
const wchar_t kName[] = L"LisTalk Camera";
const GUID kI420 = {0x30323449, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}};

// The first entry is what an app gets when it does not choose.
struct Format {
  Pixel pixel;
  int w, h;
};
constexpr Format kFormats[] = {
    {Pixel::Yuy2, 1280, 720}, {Pixel::Nv12, 1280, 720}, {Pixel::I420, 1280, 720}, {Pixel::Bgr24, 1280, 720},
    {Pixel::Yuy2, 640, 480},  {Pixel::Nv12, 640, 480},  {Pixel::I420, 640, 480},  {Pixel::Bgr24, 640, 480},
    {Pixel::Yuy2, 640, 360},  {Pixel::Nv12, 640, 360},  {Pixel::I420, 640, 360},  {Pixel::Bgr24, 640, 360},
};
constexpr int kFormatCount = int(std::size(kFormats));
constexpr REFERENCE_TIME kFastest = 333333, kSlowest = 2000000; // 30 to 5 pictures a second

std::atomic<long> objects{0};
struct Counted {
  Counted() { ++objects; }
  ~Counted() { --objects; }
};
template <typename T> void Drop(T *&p) {
  if (p) {
    p->Release();
    p = nullptr;
  }
}

// ---------------------------------------------------------------- media types

const GUID &Subtype(Pixel p) {
  switch (p) {
  case Pixel::Yuy2: return MEDIASUBTYPE_YUY2;
  case Pixel::Nv12: return MEDIASUBTYPE_NV12;
  case Pixel::I420: return kI420;
  default: return MEDIASUBTYPE_RGB24;
  }
}

HRESULT Fill(AM_MEDIA_TYPE *mt, const Format &f, REFERENCE_TIME interval) {
  if (!mt) return E_POINTER;
  *mt = {};
  auto v = static_cast<VIDEOINFOHEADER *>(CoTaskMemAlloc(sizeof(VIDEOINFOHEADER)));
  if (!v) return E_OUTOFMEMORY;
  const DWORD bytes = DWORD(FrameBytes(f.pixel, f.w, f.h));
  *v = {};
  v->AvgTimePerFrame = interval;
  v->dwBitRate = DWORD(std::min<int64_t>(int64_t(bytes) * 8 * 10000000 / interval, 0xffffffffLL));
  v->bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
  v->bmiHeader.biWidth = f.w;
  v->bmiHeader.biHeight = f.h;
  v->bmiHeader.biPlanes = 1;
  v->bmiHeader.biBitCount = f.pixel == Pixel::Bgr24 ? 24 : f.pixel == Pixel::Yuy2 ? 16 : 12;
  v->bmiHeader.biCompression = f.pixel == Pixel::Bgr24 ? BI_RGB : Subtype(f.pixel).Data1;
  v->bmiHeader.biSizeImage = bytes;
  mt->majortype = MEDIATYPE_Video;
  mt->subtype = Subtype(f.pixel);
  mt->formattype = FORMAT_VideoInfo;
  mt->bFixedSizeSamples = TRUE;
  mt->lSampleSize = bytes;
  mt->cbFormat = sizeof(*v);
  mt->pbFormat = reinterpret_cast<BYTE *>(v);
  return S_OK;
}

HRESULT NewType(AM_MEDIA_TYPE **p, const Format &f, REFERENCE_TIME interval) {
  if (!p) return E_POINTER;
  *p = static_cast<AM_MEDIA_TYPE *>(CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE)));
  if (!*p) return E_OUTOFMEMORY;
  const auto hr = Fill(*p, f, interval);
  if (FAILED(hr)) {
    CoTaskMemFree(*p);
    *p = nullptr;
  }
  return hr;
}

void FreeType(AM_MEDIA_TYPE &mt) {
  CoTaskMemFree(mt.pbFormat);
  if (mt.pUnk) mt.pUnk->Release();
  mt = {};
}

const VIDEOINFOHEADER *Header(const AM_MEDIA_TYPE *m) {
  return m->formattype == FORMAT_VideoInfo && m->pbFormat && m->cbFormat >= sizeof(VIDEOINFOHEADER)
             ? reinterpret_cast<const VIDEOINFOHEADER *>(m->pbFormat)
             : nullptr;
}

// Whether `m`, complete or with open fields, allows this format.
bool Allows(const AM_MEDIA_TYPE *m, const Format &f, bool complete) {
  if (!m) return !complete;
  const bool openMajor = !complete && m->majortype == GUID_NULL, openSub = !complete && m->subtype == GUID_NULL;
  if ((!openMajor && m->majortype != MEDIATYPE_Video) || (!openSub && m->subtype != Subtype(f.pixel))) return false;
  const auto v = Header(m);
  if (!v) return !complete && (m->formattype == GUID_NULL || (m->formattype == FORMAT_VideoInfo && !m->cbFormat));
  // Rates are rounded differently everywhere, so leave some room at both ends.
  return v->bmiHeader.biWidth == f.w && v->bmiHeader.biHeight == f.h &&
         (!v->AvgTimePerFrame || (v->AvgTimePerFrame > kFastest - 3400 && v->AvgTimePerFrame < kSlowest + 3400));
}

int Find(const AM_MEDIA_TYPE *m) {
  for (int i = 0; i < kFormatCount; ++i)
    if (Allows(m, kFormats[i], true)) return i;
  return -1;
}

REFERENCE_TIME IntervalOf(const AM_MEDIA_TYPE *m, REFERENCE_TIME fallback) {
  const auto v = m ? Header(m) : nullptr;
  return v && v->AvgTimePerFrame ? std::clamp(v->AvgTimePerFrame, kFastest, kSlowest) : fallback;
}

// ------------------------------------------------------------------- pictures

std::wstring MappingName() {
  HANDLE t = nullptr;
  if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &t)) return {};
  DWORD n = 0;
  GetTokenInformation(t, TokenUser, nullptr, 0, &n);
  std::vector<BYTE> b(n);
  const bool ok = n && GetTokenInformation(t, TokenUser, b.data(), n, &n);
  CloseHandle(t);
  wchar_t *sid = nullptr;
  if (!ok || !ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER *>(b.data())->User.Sid, &sid)) return {};
  std::wstring out = L"Local\\LisTalk.CameraFrames.v2.";
  out += sid;
  LocalFree(sid);
  return out;
}

// Shown while no phone is sharing. A black picture would look like a fault.
void DrawCard(Canvas &c) {
  BITMAPINFO bi{};
  bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
  bi.bmiHeader.biWidth = c.w;
  bi.bmiHeader.biHeight = -c.h;
  bi.bmiHeader.biPlanes = 1;
  bi.bmiHeader.biBitCount = 32;
  void *bits = nullptr;
  HDC dc = CreateCompatibleDC(nullptr);
  HBITMAP bmp = dc ? CreateDIBSection(dc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0) : nullptr;
  if (bmp && bits) {
    const auto oldBmp = SelectObject(dc, bmp);
    const auto box = [&](int x, int y, int w, int h, COLORREF color) {
      RECT r{x, y, x + w, y + h};
      HBRUSH b = CreateSolidBrush(color);
      FillRect(dc, &r, b);
      DeleteObject(b);
    };
    box(0, 0, c.w, c.h, RGB(11, 14, 19));
    const int unit = std::max(1, c.h / 120), bars[] = {10, 19, 26, 15, 9};
    int x = c.w / 2 - 16 * unit;
    for (int bar : bars) {
      box(x, c.h * 2 / 5 - bar * unit, 4 * unit, bar * unit, RGB(44, 232, 165));
      x += 7 * unit;
    }
    const bool zh = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE;
    SetBkMode(dc, TRANSPARENT);
    const auto text = [&](const wchar_t *s, int top, int size, COLORREF color) {
      HFONT font = CreateFontW(-size, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS,
                               CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY, DEFAULT_PITCH,
                               zh ? L"Microsoft YaHei UI" : L"Segoe UI");
      const auto old = SelectObject(dc, font);
      SetTextColor(dc, color);
      RECT r{0, top, c.w, top + size * 2};
      DrawTextW(dc, s, -1, &r, DT_CENTER | DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX);
      SelectObject(dc, old);
      DeleteObject(font);
    };
    text(zh ? L"手机摄像头未开启" : L"Phone camera is off", c.h / 2 - c.h / 40, c.h / 16, RGB(242, 245, 249));
    text(zh ? L"在手机上打开 LisTalk，开启「摄像头 → 电脑」" : L"Open LisTalk on your phone and switch on “Camera → PC”",
         c.h / 2 + c.h / 9, c.h / 27, RGB(154, 167, 184));
    GdiFlush();
    std::copy_n(static_cast<const uint8_t *>(bits), c.px.size(), c.px.data());
    SelectObject(dc, oldBmp);
  }
  if (bmp) DeleteObject(bmp);
  if (dc) DeleteDC(dc);
}

uint64_t NowUs() {
  LARGE_INTEGER t{}, f{};
  QueryPerformanceCounter(&t);
  QueryPerformanceFrequency(&f);
  return uint64_t(t.QuadPart / f.QuadPart * 1000000 + t.QuadPart % f.QuadPart * 1000000 / f.QuadPart);
}

// The current picture in the negotiated format, converted only when it changes.
class Pictures {
  const std::wstring object = MappingName();
  const Format f;
  Canvas canvas;
  std::vector<uint8_t> scratch = std::vector<uint8_t>(srvcam::kMaxFrameBytes), out;
  uint64_t shown = ~0ull;

public:
  explicit Pictures(const Format &format) : f(format), out(FrameBytes(format.pixel, format.w, format.h)) {
    canvas.Reset(f.w, f.h);
  }
  const std::vector<uint8_t> &Next() {
    // Opened for one picture at a time: a reader must not keep the frames of
    // an ended share alive, nor stand in the way of the next one.
    HANDLE map = object.empty() ? nullptr : OpenFileMappingW(FILE_MAP_READ, FALSE, object.c_str());
    auto view = map ? static_cast<const uint8_t *>(MapViewOfFile(map, FILE_MAP_READ, 0, 0, srvcam::kTotalBytes)) : nullptr;
    const uint64_t live = listalk::LiveFrame(view, NowUs());
    if (live != shown && (!live || listalk::Render(view, scratch, canvas))) {
      if (!live) DrawCard(canvas);
      listalk::Convert(canvas, f.pixel, out.data());
      shown = live;
    }
    if (view) UnmapViewOfFile(view);
    if (map) CloseHandle(map);
    return out;
  }
};

// A renderer may hand out surfaces wider than the picture and says so on the
// sample. Returns the bytes written, 0 if the surface is too small.
size_t CopyOut(const Format &f, int surface, const std::vector<uint8_t> &from, BYTE *to, size_t room) {
  if (surface <= f.w) {
    if (room < from.size()) return 0;
    std::copy(from.begin(), from.end(), to);
    return from.size();
  }
  const size_t need = FrameBytes(f.pixel, surface, f.h);
  if (room < need) return 0;
  const uint8_t *s = from.data();
  const auto plane = [&](size_t row, size_t stride, int rows) {
    for (int y = 0; y < rows; ++y, s += row, to += stride) std::copy_n(s, row, to);
  };
  if (f.pixel == Pixel::Yuy2) plane(size_t(f.w) * 2, size_t(surface) * 2, f.h);
  else if (f.pixel == Pixel::Bgr24) plane((size_t(f.w) * 3 + 3) & ~size_t(3), (size_t(surface) * 3 + 3) & ~size_t(3), f.h);
  else {
    plane(f.w, surface, f.h);
    if (f.pixel == Pixel::Nv12) plane(f.w, surface, f.h / 2);
    else plane(f.w / 2, surface / 2, f.h);
  }
  return need;
}

// ------------------------------------------------------------------ COM pieces

template <class I> class Unknown : public I, Counted {
  std::atomic<ULONG> refs{1};

public:
  virtual ~Unknown() = default;
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = id == IID_IUnknown || id == __uuidof(I) ? static_cast<I *>(this) : nullptr;
    if (!*p) return E_NOINTERFACE;
    this->AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return ++refs; }
  STDMETHODIMP_(ULONG) Release() override {
    const auto n = --refs;
    if (!n) delete this;
    return n;
  }
};

// Both enumerators walk a fixed list; `Make` hands out one element.
template <class I, class T> class List : public Unknown<I> {
protected:
  ULONG at = 0;
  virtual ULONG Count() const = 0;
  virtual HRESULT Make(ULONG i, T *out) = 0;

public:
  STDMETHODIMP Next(ULONG n, T *out, ULONG *got) override {
    if (!out || (!got && n != 1)) return E_POINTER;
    ULONG k = 0;
    while (k < n && at < Count()) {
      const auto hr = Make(at, out + k);
      if (FAILED(hr)) {
        if (got) *got = k;
        return hr;
      }
      ++at;
      ++k;
    }
    if (got) *got = k;
    return k == n ? S_OK : S_FALSE;
  }
  STDMETHODIMP Skip(ULONG n) override {
    const ULONG left = Count() - at;
    at += std::min(n, left);
    return n <= left ? S_OK : S_FALSE;
  }
  STDMETHODIMP Reset() override {
    at = 0;
    return S_OK;
  }
};

class Pins final : public List<IEnumPins, IPin *> {
  IPin *pin;
  ULONG Count() const override { return 1; }
  HRESULT Make(ULONG, IPin **out) override {
    (*out = pin)->AddRef();
    return S_OK;
  }

public:
  Pins(IPin *p, ULONG from) : pin(p) {
    pin->AddRef();
    at = from;
  }
  ~Pins() override { pin->Release(); }
  STDMETHODIMP Clone(IEnumPins **p) override {
    if (!p) return E_POINTER;
    *p = new (std::nothrow) Pins(pin, at);
    return *p ? S_OK : E_OUTOFMEMORY;
  }
};

class Types final : public List<IEnumMediaTypes, AM_MEDIA_TYPE *> {
  const std::vector<int> order;
  const REFERENCE_TIME interval;
  ULONG Count() const override { return ULONG(order.size()); }
  HRESULT Make(ULONG i, AM_MEDIA_TYPE **out) override { return NewType(out, kFormats[order[i]], interval); }

public:
  Types(std::vector<int> list, REFERENCE_TIME t, ULONG from) : order(std::move(list)), interval(t) { at = from; }
  STDMETHODIMP Clone(IEnumMediaTypes **p) override {
    if (!p) return E_POINTER;
    *p = new (std::nothrow) Types(order, interval, at);
    return *p ? S_OK : E_OUTOFMEMORY;
  }
};

class Source;
class Pin final : public IPin, public IAMStreamConfig, public IKsPropertySet {
public:
  Source &src;
  IPin *peer = nullptr;
  IMemInputPin *input = nullptr;
  IMemAllocator *alloc = nullptr;
  int format = 0;                     // connected, or next to connect
  REFERENCE_TIME interval = kFastest;
  bool chosen = false;                // the app picked it through SetFormat

  explicit Pin(Source &s) : src(s) {}
  ~Pin() { Detach(); }
  void Detach() {
    Drop(peer);
    Drop(input);
    Drop(alloc);
  }
  std::vector<int> Order() const {
    if (chosen) return {format};
    std::vector<int> all(kFormatCount);
    for (int i = 0; i < kFormatCount; ++i) all[i] = i;
    return all;
  }
  HRESULT Join(IPin *p, int f, REFERENCE_TIME t);

  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = nullptr;
    if (id == IID_IUnknown || id == IID_IPin) *p = static_cast<IPin *>(this);
    else if (id == IID_IAMStreamConfig) *p = static_cast<IAMStreamConfig *>(this);
    else if (id == IID_IKsPropertySet) *p = static_cast<IKsPropertySet *>(this);
    else return E_NOINTERFACE;
    AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override;
  STDMETHODIMP_(ULONG) Release() override;

  STDMETHODIMP Connect(IPin *p, const AM_MEDIA_TYPE *mt) override;
  STDMETHODIMP Disconnect() override;
  STDMETHODIMP ReceiveConnection(IPin *, const AM_MEDIA_TYPE *) override { return VFW_E_INVALID_DIRECTION; }
  STDMETHODIMP ConnectedTo(IPin **p) override {
    if (!p) return E_POINTER;
    *p = peer;
    if (!peer) return VFW_E_NOT_CONNECTED;
    peer->AddRef();
    return S_OK;
  }
  STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE *p) override {
    if (!p) return E_POINTER;
    if (peer) return Fill(p, kFormats[format], interval);
    *p = {};
    return VFW_E_NOT_CONNECTED;
  }
  STDMETHODIMP QueryPinInfo(PIN_INFO *p) override;
  STDMETHODIMP QueryDirection(PIN_DIRECTION *p) override {
    if (!p) return E_POINTER;
    *p = PINDIR_OUTPUT;
    return S_OK;
  }
  STDMETHODIMP QueryId(LPWSTR *p) override {
    if (!p) return E_POINTER;
    *p = static_cast<wchar_t *>(CoTaskMemAlloc(sizeof(L"Capture")));
    if (!*p) return E_OUTOFMEMORY;
    wcscpy_s(*p, std::size(L"Capture"), L"Capture");
    return S_OK;
  }
  STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE *m) override { return m && Find(m) >= 0 ? S_OK : S_FALSE; }
  STDMETHODIMP EnumMediaTypes(IEnumMediaTypes **p) override {
    if (!p) return E_POINTER;
    *p = new (std::nothrow) Types(Order(), interval, 0);
    return *p ? S_OK : E_OUTOFMEMORY;
  }
  STDMETHODIMP QueryInternalConnections(IPin **, ULONG *) override { return E_NOTIMPL; }
  STDMETHODIMP EndOfStream() override { return E_UNEXPECTED; }
  STDMETHODIMP BeginFlush() override { return E_UNEXPECTED; }
  STDMETHODIMP EndFlush() override { return E_UNEXPECTED; }
  STDMETHODIMP NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override { return E_UNEXPECTED; }

  STDMETHODIMP GetFormat(AM_MEDIA_TYPE **p) override { return NewType(p, kFormats[format], interval); }
  STDMETHODIMP SetFormat(AM_MEDIA_TYPE *m) override;
  STDMETHODIMP GetNumberOfCapabilities(int *n, int *size) override {
    if (!n || !size) return E_POINTER;
    *n = kFormatCount;
    *size = sizeof(VIDEO_STREAM_CONFIG_CAPS);
    return S_OK;
  }
  STDMETHODIMP GetStreamCaps(int i, AM_MEDIA_TYPE **m, BYTE *b) override {
    if (!m || !b) return E_POINTER;
    *m = nullptr;
    if (i < 0) return E_INVALIDARG;
    if (i >= kFormatCount) return S_FALSE;
    const auto &f = kFormats[i];
    auto *c = reinterpret_cast<VIDEO_STREAM_CONFIG_CAPS *>(b);
    *c = {};
    c->guid = FORMAT_VideoInfo;
    c->InputSize = c->MinCroppingSize = c->MaxCroppingSize = c->MinOutputSize = c->MaxOutputSize = {f.w, f.h};
    c->MinFrameInterval = kFastest;
    c->MaxFrameInterval = kSlowest;
    const int64_t bits = int64_t(FrameBytes(f.pixel, f.w, f.h)) * 8 * 10000000;
    c->MinBitsPerSecond = LONG(std::min<int64_t>(bits / kSlowest, LONG_MAX));
    c->MaxBitsPerSecond = LONG(std::min<int64_t>(bits / kFastest, LONG_MAX));
    return NewType(m, f, kFastest);
  }

  // Without the capture category many apps do not treat the pin as a camera.
  STDMETHODIMP Set(REFGUID, DWORD, void *, DWORD, void *, DWORD) override { return E_NOTIMPL; }
  STDMETHODIMP QuerySupported(REFGUID g, DWORD i, DWORD *p) override {
    if (g != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
    if (i != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
    if (p) *p = KSPROPERTY_SUPPORT_GET;
    return S_OK;
  }
  STDMETHODIMP Get(REFGUID g, DWORD i, void *, DWORD, void *out, DWORD n, DWORD *used) override {
    if (g != AMPROPSETID_Pin) return E_PROP_SET_UNSUPPORTED;
    if (i != AMPROPERTY_PIN_CATEGORY) return E_PROP_ID_UNSUPPORTED;
    if (!out && !used) return E_POINTER;
    if (used) *used = sizeof(GUID);
    if (!out) return S_OK;
    if (n < sizeof(GUID)) return E_UNEXPECTED;
    *static_cast<GUID *>(out) = PIN_CATEGORY_CAPTURE;
    return S_OK;
  }
};

class Source final : public IBaseFilter, public IAMFilterMiscFlags, Counted {
  std::atomic<ULONG> refs{1};
  IReferenceClock *clock = nullptr;
  std::wstring label = kName;
  std::thread worker;
  std::atomic<REFERENCE_TIME> runAt{0};

  void Produce() {
    Pictures pictures(kFormats[pin.format]);
    const Format f = kFormats[pin.format];
    const auto step = std::chrono::nanoseconds(pin.interval * 100);
    REFERENCE_TIME last = -pin.interval;
    int surface = f.w;
    bool first = true;
    auto next = std::chrono::steady_clock::now();
    while (state != State_Stopped) {
      if (state != State_Running) {
        Sleep(10);
        next = std::chrono::steady_clock::now();
        continue;
      }
      IMediaSample *s = nullptr;
      if (SUCCEEDED(pin.alloc->GetBuffer(&s, nullptr, nullptr, 0)) && s) {
        AM_MEDIA_TYPE *changed = nullptr;
        if (s->GetMediaType(&changed) == S_OK && changed) {
          if (const auto v = Header(changed)) surface = v->bmiHeader.biWidth;
          FreeType(*changed);
          CoTaskMemFree(changed);
        }
        BYTE *b = nullptr;
        const size_t n = SUCCEEDED(s->GetPointer(&b)) ? CopyOut(f, surface, pictures.Next(), b, size_t(s->GetSize())) : 0;
        if (n) {
          // Live pictures carry the moment they are shown, on the graph's clock.
          REFERENCE_TIME start = last + pin.interval, now = 0;
          {
            std::lock_guard guard(mu);
            if (clock && SUCCEEDED(clock->GetTime(&now))) start = std::max(last + 1, now - runAt);
          }
          REFERENCE_TIME end = start + pin.interval;
          last = start;
          s->SetTime(&start, &end);
          s->SetActualDataLength(long(n));
          s->SetSyncPoint(TRUE);
          s->SetDiscontinuity(first);
          first = false;
          if (state == State_Running) pin.input->Receive(s);
        }
        s->Release();
      }
      next += step;
      const auto now = std::chrono::steady_clock::now();
      if (next < now) next = now;
      std::this_thread::sleep_until(next);
    }
  }

public:
  std::recursive_mutex mu;
  IFilterGraph *graph = nullptr; // not counted: the graph owns the filter
  bool stopping = false;
  std::atomic<FILTER_STATE> state{State_Stopped};
  Pin pin{*this};

  ~Source() {
    Stop();
    Drop(clock);
  }
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = nullptr;
    if (id == IID_IUnknown || id == IID_IBaseFilter || id == IID_IMediaFilter || id == IID_IPersist)
      *p = static_cast<IBaseFilter *>(this);
    else if (id == IID_IAMFilterMiscFlags) *p = static_cast<IAMFilterMiscFlags *>(this);
    else return E_NOINTERFACE;
    AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return ++refs; }
  STDMETHODIMP_(ULONG) Release() override {
    const auto n = --refs;
    if (!n) delete this;
    return n;
  }
  STDMETHODIMP_(ULONG) GetMiscFlags() override { return AM_FILTER_MISC_FLAGS_IS_SOURCE; }
  STDMETHODIMP GetClassID(CLSID *p) override {
    if (!p) return E_POINTER;
    *p = kCamera;
    return S_OK;
  }
  STDMETHODIMP Stop() override {
    {
      std::lock_guard guard(mu);
      if (stopping) return S_FALSE;
      if (worker.joinable() && worker.get_id() == std::this_thread::get_id()) return VFW_E_WRONG_STATE;
      stopping = true;
      state = State_Stopped;
    }
    // Not under the lock: this waits for the worker, which may be inside
    // another filter. The connection cannot change while `stopping` is set.
    if (pin.peer) pin.peer->BeginFlush();
    if (pin.alloc) pin.alloc->Decommit();
    if (worker.joinable()) worker.join();
    if (pin.peer) pin.peer->EndFlush();
    std::lock_guard guard(mu);
    stopping = false;
    return S_OK;
  }
  STDMETHODIMP Pause() override {
    std::lock_guard guard(mu);
    if (stopping) return VFW_E_WRONG_STATE;
    if (state == State_Stopped && pin.alloc) {
      const auto hr = pin.alloc->Commit();
      if (FAILED(hr)) return hr;
    }
    state = State_Paused;
    return S_OK;
  }
  STDMETHODIMP Run(REFERENCE_TIME start) override {
    std::lock_guard guard(mu);
    if (stopping) return VFW_E_WRONG_STATE;
    runAt = start;
    if (state == State_Running) return S_OK;
    if (state == State_Stopped) {
      const auto hr = Pause();
      if (FAILED(hr)) return hr;
    }
    state = State_Running;
    if (pin.input && pin.alloc && !worker.joinable()) {
      try {
        worker = std::thread([this] {
          const auto com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
          try {
            Produce();
          } catch (...) { // out of memory must not take the host app down
          }
          if (SUCCEEDED(com)) CoUninitialize();
        });
      } catch (...) {
        state = State_Paused;
        return E_OUTOFMEMORY;
      }
    }
    return S_OK;
  }
  STDMETHODIMP GetState(DWORD, FILTER_STATE *p) override {
    if (!p) return E_POINTER;
    *p = state;
    return state == State_Paused ? VFW_S_CANT_CUE : S_OK; // a live source has nothing to show while paused
  }
  STDMETHODIMP SetSyncSource(IReferenceClock *c) override {
    std::lock_guard guard(mu);
    if (c) c->AddRef();
    Drop(clock);
    clock = c;
    return S_OK;
  }
  STDMETHODIMP GetSyncSource(IReferenceClock **c) override {
    if (!c) return E_POINTER;
    std::lock_guard guard(mu);
    *c = clock;
    if (clock) clock->AddRef();
    return S_OK;
  }
  STDMETHODIMP EnumPins(IEnumPins **p) override {
    if (!p) return E_POINTER;
    *p = new (std::nothrow) Pins(&pin, 0);
    return *p ? S_OK : E_OUTOFMEMORY;
  }
  STDMETHODIMP FindPin(LPCWSTR id, IPin **p) override {
    if (!id || !p) return E_POINTER;
    *p = nullptr;
    if (wcscmp(id, L"Capture")) return VFW_E_NOT_FOUND;
    *p = &pin;
    pin.AddRef();
    return S_OK;
  }
  STDMETHODIMP QueryFilterInfo(FILTER_INFO *p) override {
    if (!p) return E_POINTER;
    std::lock_guard guard(mu);
    wcsncpy_s(p->achName, label.c_str(), _TRUNCATE);
    p->pGraph = graph;
    if (graph) graph->AddRef();
    return S_OK;
  }
  STDMETHODIMP JoinFilterGraph(IFilterGraph *g, LPCWSTR n) override {
    std::lock_guard guard(mu);
    graph = g;
    label = n ? n : kName;
    return S_OK;
  }
  STDMETHODIMP QueryVendorInfo(LPWSTR *) override { return E_NOTIMPL; }
};

ULONG Pin::AddRef() { return src.AddRef(); }
ULONG Pin::Release() { return src.Release(); }

HRESULT Pin::QueryPinInfo(PIN_INFO *p) {
  if (!p) return E_POINTER;
  p->pFilter = &src;
  src.AddRef();
  p->dir = PINDIR_OUTPUT;
  wcscpy_s(p->achName, L"Capture");
  return S_OK;
}

HRESULT Pin::Connect(IPin *p, const AM_MEDIA_TYPE *m) {
  if (!p) return E_POINTER;
  std::lock_guard guard(src.mu);
  if (src.stopping || src.state != State_Stopped) return VFW_E_NOT_STOPPED;
  if (peer) return VFW_E_ALREADY_CONNECTED;
  HRESULT hr = VFW_E_TYPE_NOT_ACCEPTED;
  for (int i : Order()) {
    if (!Allows(m, kFormats[i], false)) continue;
    hr = Join(p, i, IntervalOf(m, interval));
    if (SUCCEEDED(hr)) break;
  }
  return hr;
}

HRESULT Pin::Join(IPin *p, int f, REFERENCE_TIME t) {
  AM_MEDIA_TYPE mt{};
  auto hr = Fill(&mt, kFormats[f], t);
  if (FAILED(hr)) return hr;
  hr = p->QueryInterface(IID_IMemInputPin, reinterpret_cast<void **>(&input));
  if (SUCCEEDED(hr)) hr = p->ReceiveConnection(this, &mt);
  FreeType(mt);
  if (FAILED(hr)) {
    Drop(input);
    return hr;
  }
  hr = input->GetAllocator(&alloc);
  if (FAILED(hr))
    hr = CoCreateInstance(CLSID_MemoryAllocator, nullptr, CLSCTX_INPROC_SERVER, IID_IMemAllocator,
                          reinterpret_cast<void **>(&alloc));
  const long bytes = long(FrameBytes(kFormats[f].pixel, kFormats[f].w, kFormats[f].h));
  ALLOCATOR_PROPERTIES want{3, bytes, 1, 0}, got{}, need{};
  if (SUCCEEDED(hr) && SUCCEEDED(input->GetAllocatorRequirements(&need))) {
    want.cbAlign = std::max(want.cbAlign, need.cbAlign);
    want.cbPrefix = need.cbPrefix;
    want.cBuffers = std::max(want.cBuffers, need.cBuffers);
    want.cbBuffer = std::max(want.cbBuffer, need.cbBuffer);
  }
  if (SUCCEEDED(hr)) hr = alloc->SetProperties(&want, &got);
  if (SUCCEEDED(hr) && got.cbBuffer < bytes) hr = E_FAIL;
  if (SUCCEEDED(hr)) hr = input->NotifyAllocator(alloc, FALSE);
  if (FAILED(hr)) {
    p->Disconnect();
    Drop(alloc);
    Drop(input);
    return hr;
  }
  peer = p;
  peer->AddRef();
  format = f;
  interval = t;
  return S_OK;
}

HRESULT Pin::Disconnect() {
  std::lock_guard guard(src.mu);
  if (src.stopping || src.state != State_Stopped) return VFW_E_NOT_STOPPED;
  if (!peer) return S_FALSE;
  Detach();
  return S_OK;
}

HRESULT Pin::SetFormat(AM_MEDIA_TYPE *m) {
  std::lock_guard guard(src.mu);
  if (src.stopping || src.state != State_Stopped) return VFW_E_NOT_STOPPED;
  if (!m) { // back to our own preference
    chosen = false;
    return S_OK;
  }
  const int f = Find(m);
  if (f < 0) return VFW_E_INVALIDMEDIATYPE;
  const auto t = IntervalOf(m, kFastest);
  if (peer && f == format && t == interval) return S_OK;
  if (peer && peer->QueryAccept(m) != S_OK) return VFW_E_INVALIDMEDIATYPE;
  format = f;
  interval = t;
  chosen = true;
  return peer && src.graph ? src.graph->Reconnect(this) : S_OK;
}

class Factory final : public Unknown<IClassFactory> {
public:
  STDMETHODIMP CreateInstance(IUnknown *outer, REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = nullptr;
    if (outer) return CLASS_E_NOAGGREGATION;
    auto *s = new (std::nothrow) Source;
    if (!s) return E_OUTOFMEMORY;
    const auto hr = s->QueryInterface(id, p);
    s->Release();
    return hr;
  }
  STDMETHODIMP LockServer(BOOL lock) override {
    objects += lock ? 1 : -1;
    return S_OK;
  }
};
} // namespace

// Exported by name through Camera.def, as COM expects.
STDAPI DllGetClassObject(REFCLSID cls, REFIID id, LPVOID *p) {
  if (!p) return E_POINTER;
  *p = nullptr;
  if (cls != kCamera) return CLASS_E_CLASSNOTAVAILABLE;
  auto *f = new (std::nothrow) Factory;
  if (!f) return E_OUTOFMEMORY;
  const auto hr = f->QueryInterface(id, p);
  f->Release();
  return hr;
}
STDAPI DllCanUnloadNow(void) { return objects.load() == 0 ? S_OK : S_FALSE; }
