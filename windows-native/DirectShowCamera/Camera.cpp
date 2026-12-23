// SPDX-License-Identifier: Apache-2.0
// LisTalk's own user-mode 64-bit DirectShow capture source. No device access,
// hooks, service, third-party webcam, or kernel driver. No registration side
// effects in this DLL.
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
#include <type_traits>
#include <vector>
#include <windows.h>
using namespace std::chrono_literals;
namespace {
const CLSID cam = {0x6498238a,
                   0xa223,
                   0x4ec8,
                   {0xb9, 0x25, 0x11, 0x3a, 0xf8, 0xc5, 0x2b, 0x32}};
const wchar_t name[] = L"LisTalk Phone Camera";
constexpr int W = 640, H = 480, Bytes = W * H * 3;
constexpr REFERENCE_TIME Interval = 833333;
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
HRESULT Media(AM_MEDIA_TYPE *mt) {
  if (!mt)
    return E_POINTER;
  *mt = {};
  auto v = reinterpret_cast<VIDEOINFOHEADER *>(
      CoTaskMemAlloc(sizeof(VIDEOINFOHEADER)));
  if (!v)
    return E_OUTOFMEMORY;
  *v = {};
  v->AvgTimePerFrame = Interval;
  v->bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
  v->bmiHeader.biWidth = W;
  v->bmiHeader.biHeight = H;
  v->bmiHeader.biPlanes = 1;
  v->bmiHeader.biBitCount = 24;
  v->bmiHeader.biCompression = BI_RGB;
  v->bmiHeader.biSizeImage = Bytes;
  mt->majortype = MEDIATYPE_Video;
  mt->subtype = MEDIASUBTYPE_RGB24;
  mt->formattype = FORMAT_VideoInfo;
  mt->bFixedSizeSamples = TRUE;
  mt->lSampleSize = Bytes;
  mt->cbFormat = sizeof(*v);
  mt->pbFormat = reinterpret_cast<BYTE *>(v);
  return S_OK;
}
bool Accept(const AM_MEDIA_TYPE *m) {
  if (!m || m->majortype != MEDIATYPE_Video ||
      m->subtype != MEDIASUBTYPE_RGB24 || m->formattype != FORMAT_VideoInfo ||
      !m->pbFormat || m->cbFormat < sizeof(VIDEOINFOHEADER))
    return false;
  auto v = (const VIDEOINFOHEADER *)m->pbFormat;
  return v->bmiHeader.biWidth == W && v->bmiHeader.biHeight == H &&
         v->bmiHeader.biPlanes == 1 && v->bmiHeader.biBitCount == 24 &&
         v->bmiHeader.biCompression == BI_RGB &&
         (!v->AvgTimePerFrame || v->AvgTimePerFrame == Interval);
}
bool CanComplete(const AM_MEDIA_TYPE *m) {
  if (!m)
    return true;
  if ((m->majortype != GUID_NULL && m->majortype != MEDIATYPE_Video) ||
      (m->subtype != GUID_NULL && m->subtype != MEDIASUBTYPE_RGB24))
    return false;
  if (m->formattype == GUID_NULL)
    return !m->cbFormat;
  if (m->formattype != FORMAT_VideoInfo)
    return false;
  if (!m->cbFormat)
    return true;
  auto full = *m;
  full.majortype = MEDIATYPE_Video;
  full.subtype = MEDIASUBTYPE_RGB24;
  return Accept(&full);
}
HRESULT NewMedia(AM_MEDIA_TYPE **p) {
  if (!p)
    return E_POINTER;
  *p = (AM_MEDIA_TYPE *)CoTaskMemAlloc(sizeof(AM_MEDIA_TYPE));
  if (!*p)
    return E_OUTOFMEMORY;
  auto hr = Media(*p);
  if (FAILED(hr)) {
    CoTaskMemFree(*p);
    *p = nullptr;
  }
  return hr;
}
std::wstring MappingName() {
  HANDLE t = nullptr;
  if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &t))
    return {};
  DWORD n = 0;
  GetTokenInformation(t, TokenUser, nullptr, 0, &n);
  std::vector<BYTE> b(n);
  bool ok = n && GetTokenInformation(t, TokenUser, b.data(), n, &n);
  CloseHandle(t);
  if (!ok)
    return {};
  wchar_t *sid = nullptr;
  if (!ConvertSidToStringSidW(((TOKEN_USER *)b.data())->User.Sid, &sid))
    return {};
  std::wstring out = L"Local\\LisTalk.CameraFrames.v2.";
  out += sid;
  LocalFree(sid);
  return out;
}
// Consumers open/release the named mapping on each sample. No long-lived reader
// can keep a revoked session alive or prevent a newly consenting session
// opening.
class Reader {
  std::wstring obj = MappingName();
  std::vector<BYTE> raw = std::vector<BYTE>(srvcam::kMaxFrameBytes);

public:
  void Fill(BYTE *out) {
    std::fill_n(out, Bytes, 0);
    if (obj.empty())
      return;
    auto map = OpenFileMappingW(FILE_MAP_READ, FALSE, obj.c_str());
    if (!map)
      return;
    auto view = (const BYTE *)MapViewOfFile(map, FILE_MAP_READ, 0, 0,
                                            srvcam::kTotalBytes);
    LARGE_INTEGER t{}, freq{};
    QueryPerformanceCounter(&t);
    QueryPerformanceFrequency(&freq);
    auto now = uint64_t((t.QuadPart / freq.QuadPart) * 1000000 +
                        (t.QuadPart % freq.QuadPart) * 1000000 / freq.QuadPart);
    listalk::Render(view, raw.data(), raw.size(), out, now);
    if (view)
      UnmapViewOfFile(view);
    CloseHandle(map);
  }
};
template <class I, class T> class Enumerator final : public I, Counted {
  std::atomic<ULONG> refs{1};
  IPin *pin;
  bool consumed;

public:
  Enumerator(IPin *p, bool used = false) : pin(p), consumed(used) {
    if (pin)
      pin->AddRef();
  }
  ~Enumerator() { Drop(pin); }
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p)
      return E_POINTER;
    *p = nullptr;
    if (id == IID_IUnknown || id == __uuidof(I)) {
      *p = static_cast<I *>(this);
      AddRef();
      return S_OK;
    }
    return E_NOINTERFACE;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return ++refs; }
  STDMETHODIMP_(ULONG) Release() override {
    auto n = --refs;
    if (!n)
      delete this;
    return n;
  }
  STDMETHODIMP Next(ULONG count, T *out, ULONG *got) override {
    if (!out || (!got && count != 1))
      return E_POINTER;
    if (got)
      *got = 0;
    if (!count)
      return S_OK;
    if (consumed)
      return S_FALSE;
    if constexpr (std::is_same_v<T, IPin *>) {
      *out = pin;
      pin->AddRef();
    } else {
      auto hr = NewMedia(out);
      if (FAILED(hr))
        return hr;
    }
    consumed = true;
    if (got)
      *got = 1;
    return count == 1 ? S_OK : S_FALSE;
  }
  STDMETHODIMP Skip(ULONG n) override {
    if (!n)
      return S_OK;
    bool had = !consumed;
    consumed = true;
    return had && n == 1 ? S_OK : S_FALSE;
  }
  STDMETHODIMP Reset() override {
    consumed = false;
    return S_OK;
  }
  STDMETHODIMP Clone(I **p) override {
    if (!p)
      return E_POINTER;
    *p = new (std::nothrow) Enumerator(pin, consumed);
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
  explicit Pin(Source &s) : src(s) {}
  ~Pin() {
    Drop(peer);
    Drop(input);
    Drop(alloc);
  }
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p)
      return E_POINTER;
    *p = nullptr;
    if (id == IID_IUnknown || id == IID_IPin)
      *p = (IPin *)this;
    else if (id == IID_IAMStreamConfig)
      *p = (IAMStreamConfig *)this;
    else if (id == IID_IKsPropertySet)
      *p = (IKsPropertySet *)this;
    else
      return E_NOINTERFACE;
    AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override;
  STDMETHODIMP_(ULONG) Release() override;
  STDMETHODIMP Connect(IPin *p, const AM_MEDIA_TYPE *mt) override;
  STDMETHODIMP Disconnect() override;
  STDMETHODIMP ReceiveConnection(IPin *, const AM_MEDIA_TYPE *) override {
    return VFW_E_INVALID_DIRECTION;
  }
  STDMETHODIMP ConnectedTo(IPin **p) override {
    if (!p)
      return E_POINTER;
    *p = peer;
    if (!peer)
      return VFW_E_NOT_CONNECTED;
    peer->AddRef();
    return S_OK;
  }
  STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE *p) override {
    return peer ? Media(p) : VFW_E_NOT_CONNECTED;
  }
  STDMETHODIMP QueryPinInfo(PIN_INFO *p) override;
  STDMETHODIMP QueryDirection(PIN_DIRECTION *p) override {
    if (!p)
      return E_POINTER;
    *p = PINDIR_OUTPUT;
    return S_OK;
  }
  STDMETHODIMP QueryId(LPWSTR *p) override {
    if (!p)
      return E_POINTER;
    *p = (wchar_t *)CoTaskMemAlloc(sizeof(L"Capture"));
    if (!*p)
      return E_OUTOFMEMORY;
    wcscpy(*p, L"Capture");
    return S_OK;
  }
  STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE *m) override {
    return Accept(m) ? S_OK : S_FALSE;
  }
  STDMETHODIMP EnumMediaTypes(IEnumMediaTypes **p) override {
    if (!p)
      return E_POINTER;
    *p = new (std::nothrow)
        Enumerator<IEnumMediaTypes, AM_MEDIA_TYPE *>(nullptr);
    return *p ? S_OK : E_OUTOFMEMORY;
  }
  STDMETHODIMP QueryInternalConnections(IPin **, ULONG *) override {
    return E_NOTIMPL;
  }
  STDMETHODIMP EndOfStream() override { return E_UNEXPECTED; }
  STDMETHODIMP BeginFlush() override { return E_UNEXPECTED; }
  STDMETHODIMP EndFlush() override { return E_UNEXPECTED; }
  STDMETHODIMP NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override {
    return E_UNEXPECTED;
  }
  STDMETHODIMP GetFormat(AM_MEDIA_TYPE **p) override { return NewMedia(p); }
  STDMETHODIMP SetFormat(AM_MEDIA_TYPE *m) override {
    return Accept(m) ? S_OK : VFW_E_TYPE_NOT_ACCEPTED;
  }
  STDMETHODIMP GetNumberOfCapabilities(int *n, int *s) override {
    if (!n || !s)
      return E_POINTER;
    *n = 1;
    *s = sizeof(VIDEO_STREAM_CONFIG_CAPS);
    return S_OK;
  }
  STDMETHODIMP GetStreamCaps(int i, AM_MEDIA_TYPE **m, BYTE *b) override {
    if (!m || !b)
      return E_POINTER;
    *m = nullptr;
    if (i != 0)
      return S_FALSE;
    auto *c = (VIDEO_STREAM_CONFIG_CAPS *)b;
    *c = {};
    c->guid = FORMAT_VideoInfo;
    c->InputSize = c->MinCroppingSize = c->MaxCroppingSize = c->MinOutputSize =
        c->MaxOutputSize = {W, H};
    c->MinFrameInterval = c->MaxFrameInterval = Interval;
    c->MinBitsPerSecond = c->MaxBitsPerSecond = Bytes * 8 * 12;
    return NewMedia(m);
  }
  STDMETHODIMP Set(REFGUID, DWORD, void *, DWORD, void *, DWORD) override {
    return E_NOTIMPL;
  }
  STDMETHODIMP QuerySupported(REFGUID g, DWORD i, DWORD *p) override {
    if (!p)
      return E_POINTER;
    if (g != AMPROPSETID_Pin || i != AMPROPERTY_PIN_CATEGORY)
      return E_NOTIMPL;
    *p = KSPROPERTY_SUPPORT_GET;
    return S_OK;
  }
  STDMETHODIMP Get(REFGUID g, DWORD i, void *, DWORD, void *out, DWORD n,
                   DWORD *used) override {
    if (g != AMPROPSETID_Pin || i != AMPROPERTY_PIN_CATEGORY)
      return E_NOTIMPL;
    if (used)
      *used = sizeof(GUID);
    if (!out)
      return used ? S_OK : E_POINTER;
    if (n < sizeof(GUID))
      return E_INVALIDARG;
    memcpy(out, &PIN_CATEGORY_CAPTURE, sizeof(GUID));
    return S_OK;
  }
};
class Source final : public IBaseFilter, Counted {
  std::atomic<ULONG> refs{1};
  IFilterGraph *graph = nullptr;
  IReferenceClock *clock = nullptr;
  std::wstring label = name;
  std::thread worker;

public:
  std::recursive_mutex mu;
  bool stopping = false;
  std::atomic<FILTER_STATE> state{State_Stopped};
  Pin pin{*this};
  ~Source() {
    Stop();
    Drop(clock);
  }
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p)
      return E_POINTER;
    *p = nullptr;
    if (id == IID_IUnknown || id == IID_IBaseFilter || id == IID_IMediaFilter ||
        id == IID_IPersist) {
      *p = (IBaseFilter *)this;
      AddRef();
      return S_OK;
    }
    return E_NOINTERFACE;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return ++refs; }
  STDMETHODIMP_(ULONG) Release() override {
    auto n = --refs;
    if (!n)
      delete this;
    return n;
  }
  STDMETHODIMP GetClassID(CLSID *p) override {
    if (!p)
      return E_POINTER;
    *p = cam;
    return S_OK;
  }
  STDMETHODIMP Stop() override {
    {
      std::lock_guard guard(mu);
      if (stopping)
        return S_FALSE;
      if (worker.joinable() && worker.get_id() == std::this_thread::get_id())
        return VFW_E_WRONG_STATE;
      stopping = true;
      state = State_Stopped;
    }
    // Do not hold the state mutex while calling foreign filters or waiting for
    // streaming to leave Receive. Pin references remain stable until stopping
    // clears.
    if (pin.peer)
      pin.peer->BeginFlush();
    if (pin.alloc)
      pin.alloc->Decommit();
    if (worker.joinable())
      worker.join();
    if (pin.peer)
      pin.peer->EndFlush();
    {
      std::lock_guard guard(mu);
      stopping = false;
    }
    return S_OK;
  }
  STDMETHODIMP Pause() override {
    std::lock_guard guard(mu);
    if (stopping)
      return VFW_E_WRONG_STATE;
    if (state == State_Stopped && pin.alloc) {
      auto hr = pin.alloc->Commit();
      if (FAILED(hr))
        return hr;
    }
    state = State_Paused;
    return S_OK;
  }
  STDMETHODIMP Run(REFERENCE_TIME) override {
    std::lock_guard guard(mu);
    if (stopping)
      return VFW_E_WRONG_STATE;
    if (state == State_Running)
      return S_OK;
    if (state == State_Stopped) {
      auto hr = Pause();
      if (FAILED(hr))
        return hr;
    }
    state = State_Running;
    if (pin.input && pin.alloc && !worker.joinable())
      try {
        worker = std::thread([this] {
          CoInitializeEx(nullptr, COINIT_MULTITHREADED);
          try {
            Reader reader;
            int64_t frame = 0;
            auto next = std::chrono::steady_clock::now();
            while (state != State_Stopped) {
              if (state != State_Running) {
                Sleep(10);
                next = std::chrono::steady_clock::now();
                continue;
              }
              IMediaSample *s = nullptr;
              if (SUCCEEDED(pin.alloc->GetBuffer(&s, nullptr, nullptr, 0)) &&
                  s) {
                BYTE *b = nullptr;
                if (s->GetSize() >= Bytes && SUCCEEDED(s->GetPointer(&b))) {
                  reader.Fill(b);
                  REFERENCE_TIME start = frame * Interval,
                                 end = (++frame) * Interval;
                  s->SetTime(&start, &end);
                  s->SetActualDataLength(Bytes);
                  s->SetSyncPoint(TRUE);
                  s->SetDiscontinuity(frame == 1);
                  if (state == State_Running)
                    pin.input->Receive(s);
                }
                s->Release();
              }
              next += std::chrono::microseconds(83333);
              auto now = std::chrono::steady_clock::now();
              if (next < now)
                next = now;
              std::this_thread::sleep_until(next);
            }
          } catch (...) { /* cannot unwind across COM or the producer thread */
          }
          CoUninitialize();
        });
      } catch (...) {
        state = State_Paused;
        return E_OUTOFMEMORY;
      }
    return S_OK;
  }
  STDMETHODIMP GetState(DWORD, FILTER_STATE *p) override {
    if (!p)
      return E_POINTER;
    *p = state;
    return state == State_Paused ? VFW_S_CANT_CUE : S_OK;
  }
  STDMETHODIMP SetSyncSource(IReferenceClock *c) override {
    std::lock_guard guard(mu);
    if (c)
      c->AddRef();
    Drop(clock);
    clock = c;
    return S_OK;
  }
  STDMETHODIMP GetSyncSource(IReferenceClock **c) override {
    if (!c)
      return E_POINTER;
    std::lock_guard guard(mu);
    *c = clock;
    if (clock)
      clock->AddRef();
    return S_OK;
  }
  STDMETHODIMP EnumPins(IEnumPins **p) override {
    if (!p)
      return E_POINTER;
    *p = new (std::nothrow) Enumerator<IEnumPins, IPin *>(&pin);
    return *p ? S_OK : E_OUTOFMEMORY;
  }
  STDMETHODIMP FindPin(LPCWSTR id, IPin **p) override {
    if (!id || !p)
      return E_POINTER;
    *p = nullptr;
    if (wcscmp(id, L"Capture"))
      return VFW_E_NOT_FOUND;
    *p = &pin;
    pin.AddRef();
    return S_OK;
  }
  STDMETHODIMP QueryFilterInfo(FILTER_INFO *p) override {
    if (!p)
      return E_POINTER;
    std::lock_guard guard(mu);
    wcsncpy(p->achName, label.c_str(), std::size(p->achName) - 1);
    p->achName[std::size(p->achName) - 1] = 0;
    p->pGraph = graph;
    if (graph)
      graph->AddRef();
    return S_OK;
  }
  STDMETHODIMP JoinFilterGraph(IFilterGraph *g, LPCWSTR n) override {
    std::lock_guard guard(mu);
    graph = g;
    label = n ? n : name;
    return S_OK;
  }
  STDMETHODIMP QueryVendorInfo(LPWSTR *) override { return E_NOTIMPL; }
};
ULONG Pin::AddRef() { return src.AddRef(); }
ULONG Pin::Release() { return src.Release(); }
HRESULT Pin::QueryPinInfo(PIN_INFO *p) {
  if (!p)
    return E_POINTER;
  p->pFilter = &src;
  src.AddRef();
  p->dir = PINDIR_OUTPUT;
  wcscpy(p->achName, L"Capture");
  return S_OK;
}
HRESULT Pin::Connect(IPin *p, const AM_MEDIA_TYPE *m) {
  if (!p)
    return E_POINTER;
  std::lock_guard guard(src.mu);
  if (src.stopping || src.state != State_Stopped)
    return VFW_E_NOT_STOPPED;
  if (peer)
    return VFW_E_ALREADY_CONNECTED;
  if (!CanComplete(m))
    return VFW_E_TYPE_NOT_ACCEPTED;
  AM_MEDIA_TYPE mt{};
  auto hr = Media(&mt);
  if (FAILED(hr))
    return hr;
  hr = p->QueryInterface(IID_IMemInputPin, (void **)&input);
  if (SUCCEEDED(hr))
    hr = p->ReceiveConnection(this, &mt);
  CoTaskMemFree(mt.pbFormat);
  if (FAILED(hr)) {
    Drop(input);
    return hr;
  }
  hr = input->GetAllocator(&alloc);
  if (FAILED(hr))
    hr = CoCreateInstance(CLSID_MemoryAllocator, nullptr, CLSCTX_INPROC_SERVER,
                          IID_IMemAllocator, (void **)&alloc);
  ALLOCATOR_PROPERTIES want{3, Bytes, 1, 0}, got{}, need{};
  if (SUCCEEDED(hr) && SUCCEEDED(input->GetAllocatorRequirements(&need))) {
    want.cbAlign = std::max(want.cbAlign, need.cbAlign);
    want.cbPrefix = need.cbPrefix;
    want.cBuffers = std::max(want.cBuffers, need.cBuffers);
    want.cbBuffer = std::max(want.cbBuffer, need.cbBuffer);
  }
  if (SUCCEEDED(hr))
    hr = alloc->SetProperties(&want, &got);
  if (SUCCEEDED(hr) && got.cbBuffer < Bytes)
    hr = E_FAIL;
  if (SUCCEEDED(hr))
    hr = input->NotifyAllocator(alloc, FALSE);
  if (FAILED(hr)) {
    p->Disconnect();
    Drop(alloc);
    Drop(input);
    return hr;
  }
  peer = p;
  peer->AddRef();
  return S_OK;
}
HRESULT Pin::Disconnect() {
  std::lock_guard guard(src.mu);
  if (src.stopping || src.state != State_Stopped)
    return VFW_E_NOT_STOPPED;
  if (!peer)
    return S_FALSE;
  Drop(peer);
  Drop(input);
  Drop(alloc);
  return S_OK;
}
class Factory final : public IClassFactory, Counted {
  std::atomic<ULONG> refs{1};

public:
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p)
      return E_POINTER;
    *p = nullptr;
    if (id != IID_IUnknown && id != IID_IClassFactory)
      return E_NOINTERFACE;
    *p = (IClassFactory *)this;
    AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return ++refs; }
  STDMETHODIMP_(ULONG) Release() override {
    auto n = --refs;
    if (!n)
      delete this;
    return n;
  }
  STDMETHODIMP CreateInstance(IUnknown *outer, REFIID id, void **p) override {
    if (!p)
      return E_POINTER;
    *p = nullptr;
    if (outer)
      return CLASS_E_NOAGGREGATION;
    auto *s = new (std::nothrow) Source;
    if (!s)
      return E_OUTOFMEMORY;
    auto hr = s->QueryInterface(id, p);
    s->Release();
    return hr;
  }
  STDMETHODIMP LockServer(BOOL l) override {
    if (l)
      ++objects;
    else
      --objects;
    return S_OK;
  }
};
} // namespace
extern "C" __declspec(dllexport) HRESULT WINAPI DllGetClassObject(REFCLSID cls,
                                                                  REFIID id,
                                                                  void **p) {
  if (!p)
    return E_POINTER;
  *p = nullptr;
  if (cls != cam)
    return CLASS_E_CLASSNOTAVAILABLE;
  auto *f = new (std::nothrow) Factory;
  if (!f)
    return E_OUTOFMEMORY;
  auto hr = f->QueryInterface(id, p);
  f->Release();
  return hr;
}
extern "C" __declspec(dllexport) HRESULT WINAPI DllCanUnloadNow() {
  return objects.load() == 0 ? S_OK : S_FALSE;
}
