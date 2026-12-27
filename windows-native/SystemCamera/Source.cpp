// SPDX-License-Identifier: Apache-2.0
// "LisTalkCam" as a camera of Windows 11 itself, so that every app lists it. The
// app asks Windows for a virtual camera (SystemCamera.cs), and Windows' camera
// service loads this DLL for the pictures as soon as an app opens that camera.
// It cannot switch the phone camera on, touches no device and registers nothing.
#define NOMINMAX
#include "../DirectShowCamera/Pictures.h"
#include <atomic>
#include <chrono>
#include <deque>
#include <iterator>
#include <ks.h>
#include <ksmedia.h>
#include <ksproxy.h>
#include <memory>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mutex>
#include <new>
#include <sddl.h>
#include <thread>
#include <wrl/client.h>

namespace {
using listalk::FrameBytes;
using listalk::Pixel;
using Microsoft::WRL::ComPtr;

const CLSID kCamera = {0xd04c3d2e, 0x0c28, 0x442c, {0x99, 0x5b, 0x94, 0xf8, 0xe1, 0xab, 0x8b, 0x9a}};
// What the app says about the camera when it creates it, see SystemCamera.cs.
// Windows keeps this where everybody on the PC can read it: no secrets here.
const GUID kUser = {0xd0023c5a, 0xd087, 0x4dd4, {0xb9, 0x0c, 0x52, 0x4f, 0x3c, 0x1f, 0x3c, 0xe2}};
const GUID kChinese = {0x54233bb2, 0x6c3a, 0x41ad, {0xa9, 0xe8, 0x2e, 0xe1, 0x54, 0x4f, 0xb5, 0x65}};
// What it asks the camera afterwards: property 0, the name of the shared memory.
const GUID kFrames = {0x45e33f38, 0x2333, 0x471b, {0x95, 0x8a, 0x7a, 0xa4, 0xe9, 0x4b, 0xd2, 0x2b}};

// The first entry is what an app gets when it does not choose.
struct Format {
  Pixel pixel;
  UINT32 w, h;
};
constexpr Format kFormats[] = {
    {Pixel::Nv12, 1280, 720}, {Pixel::Yuy2, 1280, 720}, {Pixel::Nv12, 640, 480},
    {Pixel::Yuy2, 640, 480},  {Pixel::Nv12, 640, 360},  {Pixel::Yuy2, 640, 360},
};
constexpr DWORD kFormatCount = DWORD(std::size(kFormats));
constexpr UINT32 kFps = 30;
constexpr LONGLONG kInterval = 10000000 / kFps; // in 100 ns

std::atomic<long> objects{0};
struct Counted {
  Counted() { ++objects; }
  ~Counted() { --objects; }
};

const GUID &Subtype(Pixel p) { return p == Pixel::Nv12 ? MFVideoFormat_NV12 : MFVideoFormat_YUY2; }

HRESULT NewType(const Format &f, IMFMediaType **out) {
  ComPtr<IMFMediaType> t;
  const auto hr = MFCreateMediaType(&t);
  if (FAILED(hr)) return hr;
  const UINT32 bytes = UINT32(FrameBytes(f.pixel, int(f.w), int(f.h)));
  t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
  t->SetGUID(MF_MT_SUBTYPE, Subtype(f.pixel));
  MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, f.w, f.h);
  MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, kFps, 1);
  MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
  t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
  t->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
  t->SetUINT32(MF_MT_FIXED_SIZE_SAMPLES, TRUE);
  t->SetUINT32(MF_MT_SAMPLE_SIZE, bytes);
  t->SetUINT32(MF_MT_DEFAULT_STRIDE, f.pixel == Pixel::Nv12 ? f.w : f.w * 2);
  t->SetUINT32(MF_MT_AVG_BITRATE, bytes * 8 * kFps);
  // What Convert() writes. Without these an app would guess from the size.
  t->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT601);
  t->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
  t->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
  t->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
  *out = t.Detach();
  return S_OK;
}

const Format *Find(IMFMediaType *t) {
  GUID sub{};
  UINT32 w = 0, h = 0;
  if (!t || FAILED(t->GetGUID(MF_MT_SUBTYPE, &sub)) || FAILED(MFGetAttributeSize(t, MF_MT_FRAME_SIZE, &w, &h))) return nullptr;
  for (const auto &f : kFormats)
    if (sub == Subtype(f.pixel) && w == f.w && h == f.h) return &f;
  return nullptr;
}

std::wstring Text(IMFAttributes *a, REFGUID key) {
  wchar_t *s = nullptr;
  UINT32 n = 0;
  if (FAILED(a->GetAllocatedString(key, &s, &n))) return {};
  std::wstring out(s, n);
  CoTaskMemFree(s);
  return out;
}

// ------------------------------------------------------------------- pictures

// Shared memory for the pictures. The service cannot see what the app creates in
// the user's session, but the app can open what is created here, in session 0.
// Every source makes its own and opens no other. This DLL serves everybody who
// is logged on to the PC, and so nobody can make it show somebody else's phone.
class Channel {
  HANDLE map = nullptr;
  uint8_t *view = nullptr;

public:
  std::wstring name;

  explicit Channel(const std::wstring &user) {
    PSID sid = nullptr;
    GUID id;
    wchar_t text[40];
    if (!ConvertStringSidToSidW(user.c_str(), &sid)) return;
    LocalFree(sid);
    if (FAILED(CoCreateGuid(&id)) || !StringFromGUID2(id, text, int(std::size(text)))) return;
    // The camera service, and reading and writing for the one user. 0x6 = map for both.
    SECURITY_ATTRIBUTES sa{sizeof sa, nullptr, FALSE};
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW((L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;0x6;;;" + user + L")").c_str(),
                                                              SDDL_REVISION_1, &sa.lpSecurityDescriptor, nullptr))
      return;
    // Only services may create a Global name. Local is for SourceChecks.cpp, which runs as a user.
    for (const wchar_t *space : {L"Global\\", L"Local\\"}) {
      name = std::wstring(space) + L"LisTalkCam.Frames." + text;
      map = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, srvcam::kTotalBytes, name.c_str());
      if (map) break;
    }
    LocalFree(sa.lpSecurityDescriptor);
    view = map ? static_cast<uint8_t *>(MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, srvcam::kTotalBytes)) : nullptr;
    if (view) srvcam::Stamp(view);
    Look();
  }
  ~Channel() {
    if (view) UnmapViewOfFile(view);
    if (map) CloseHandle(map);
  }
  Channel(const Channel &) = delete;
  // The newest picture is wanted: the app only sends while somebody looks.
  const uint8_t *Look() {
    if (view) srvcam::StoreU32(view + srvcam::kOffLookedMs, GetTickCount());
    return view;
  }
};

// ------------------------------------------------------------------ COM pieces

// The event half of a source and of a stream, on MF's own queue. Once that is
// shut down it answers MF_E_SHUTDOWN by itself.
template <class I> class Events : public I {
protected:
  ComPtr<IMFMediaEventQueue> queue;

public:
  STDMETHODIMP GetEvent(DWORD flags, IMFMediaEvent **e) override { return queue->GetEvent(flags, e); }
  STDMETHODIMP BeginGetEvent(IMFAsyncCallback *c, IUnknown *state) override { return queue->BeginGetEvent(c, state); }
  STDMETHODIMP EndGetEvent(IMFAsyncResult *r, IMFMediaEvent **e) override { return queue->EndGetEvent(r, e); }
  STDMETHODIMP QueueEvent(MediaEventType t, REFGUID kind, HRESULT hr, const PROPVARIANT *v) override {
    return queue->QueueEventParamVar(t, kind, hr, v);
  }
  HRESULT Tell(MediaEventType what) {
    PROPVARIANT now{};
    now.vt = VT_I8;
    now.hVal.QuadPart = MFGetSystemTime();
    return queue->QueueEventParamVar(what, GUID_NULL, S_OK, &now);
  }
};

class Source;

// The only stream. Part of its source, whose reference count it shares.
class Stream final : public Events<IMFMediaStream2> {
  Source &src;
  std::mutex mu;                       // guards the two below
  std::deque<ComPtr<IUnknown>> asked;  // one token, or null, for each picture the pipeline waits for
  MF_STREAM_STATE state = MF_STREAM_STATE_STOPPED;
  const Format *format = &kFormats[0];
  std::thread worker;
  const HANDLE halt = CreateEventW(nullptr, TRUE, FALSE, nullptr);

  static HRESULT NewSample(const std::vector<uint8_t> &picture, IUnknown *token, bool first, IMFSample **out) {
    ComPtr<IMFMediaBuffer> buffer;
    ComPtr<IMFSample> s;
    BYTE *to = nullptr;
    auto hr = MFCreateMemoryBuffer(DWORD(picture.size()), &buffer);
    if (SUCCEEDED(hr)) hr = buffer->Lock(&to, nullptr, nullptr);
    if (SUCCEEDED(hr)) {
      std::copy(picture.begin(), picture.end(), to);
      buffer->Unlock();
      hr = buffer->SetCurrentLength(DWORD(picture.size()));
    }
    if (SUCCEEDED(hr)) hr = MFCreateSample(&s);
    if (SUCCEEDED(hr)) hr = s->AddBuffer(buffer.Get());
    if (SUCCEEDED(hr)) hr = s->SetSampleTime(MFGetSystemTime());
    if (SUCCEEDED(hr)) hr = s->SetSampleDuration(kInterval);
    if (SUCCEEDED(hr)) hr = s->SetUINT32(MFSampleExtension_CleanPoint, TRUE);
    if (SUCCEEDED(hr) && first) hr = s->SetUINT32(MFSampleExtension_Discontinuity, TRUE);
    if (SUCCEEDED(hr) && token) hr = s->SetUnknown(MFSampleExtension_Token, token);
    if (SUCCEEDED(hr)) *out = s.Detach();
    return hr;
  }

  void Produce(Format f);

public:
  ComPtr<IMFAttributes> attributes;
  ComPtr<IMFStreamDescriptor> descriptor;

  explicit Stream(Source &s) : src(s) {}
  ~Stream() { CloseHandle(halt); }

  HRESULT Init() {
    ComPtr<IMFMediaType> types[kFormatCount];
    IMFMediaType *list[kFormatCount];
    ComPtr<IMFMediaTypeHandler> handler;
    auto hr = halt ? MFCreateEventQueue(&queue) : E_OUTOFMEMORY;
    for (DWORD i = 0; SUCCEEDED(hr) && i < kFormatCount; ++i) {
      hr = NewType(kFormats[i], &types[i]);
      list[i] = types[i].Get();
    }
    if (SUCCEEDED(hr)) hr = MFCreateStreamDescriptor(0, kFormatCount, list, &descriptor);
    if (SUCCEEDED(hr)) hr = descriptor->GetMediaTypeHandler(&handler);
    if (SUCCEEDED(hr)) hr = handler->SetCurrentMediaType(list[0]);
    if (SUCCEEDED(hr)) hr = MFCreateAttributes(&attributes, 4);
    // A capture stream of a colour camera that several apps may use at once.
    for (IMFAttributes *a : {attributes.Get(), static_cast<IMFAttributes *>(descriptor.Get())}) {
      if (SUCCEEDED(hr)) hr = a->SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, PINNAME_VIDEO_CAPTURE);
      if (SUCCEEDED(hr)) hr = a->SetUINT32(MF_DEVICESTREAM_STREAM_ID, 0);
      if (SUCCEEDED(hr)) hr = a->SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1);
      if (SUCCEEDED(hr)) hr = a->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color);
    }
    return hr;
  }

  // Starting and stopping is up to the source, one at a time, under its `control`. The events that go
  // with it are the source's affair, too: Windows takes a "stopped" for the end of the stream.
  HRESULT Run(const Format *f) {
    Halt();
    ResetEvent(halt);
    format = f;
    try {
      worker = std::thread([this, f] {
        const auto com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        try {
          Produce(*f);
        } catch (...) { // out of memory must not take the camera service down
          queue->QueueEventParamVar(MEError, GUID_NULL, E_OUTOFMEMORY, nullptr);
        }
        if (SUCCEEDED(com)) CoUninitialize();
      });
    } catch (...) {
      return E_OUTOFMEMORY;
    }
    std::lock_guard guard(mu);
    state = MF_STREAM_STATE_RUNNING;
    return S_OK;
  }
  void Halt() {
    {
      std::lock_guard guard(mu);
      state = MF_STREAM_STATE_STOPPED;
      asked.clear();
    }
    SetEvent(halt);
    if (worker.joinable()) worker.join();
  }
  void Shutdown() {
    Halt();
    if (queue) queue->Shutdown();
  }

  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = id == __uuidof(IUnknown) || id == __uuidof(IMFMediaEventGenerator) || id == __uuidof(IMFMediaStream) ||
                 id == __uuidof(IMFMediaStream2)
             ? static_cast<IMFMediaStream2 *>(this)
             : nullptr;
    if (!*p) return E_NOINTERFACE;
    AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override;
  STDMETHODIMP_(ULONG) Release() override;
  STDMETHODIMP GetMediaSource(IMFMediaSource **p) override;
  STDMETHODIMP GetStreamDescriptor(IMFStreamDescriptor **p) override {
    return p ? descriptor.CopyTo(p) : E_POINTER;
  }
  STDMETHODIMP RequestSample(IUnknown *token) override {
    std::lock_guard guard(mu);
    if (state == MF_STREAM_STATE_STOPPED) return MF_E_MEDIA_SOURCE_WRONGSTATE;
    asked.emplace_back(token);
    return S_OK;
  }
  STDMETHODIMP SetStreamState(MF_STREAM_STATE to) override;
  STDMETHODIMP GetStreamState(MF_STREAM_STATE *p) override {
    if (!p) return E_POINTER;
    std::lock_guard guard(mu);
    *p = state;
    return S_OK;
  }
};

class Source final : public Events<IMFMediaSourceEx>, public IMFGetService, public IKsControl, Counted {
  std::atomic<ULONG> refs{1};
  std::mutex control; // one start, stop or shutdown at a time
  bool gone = false;
  bool known = false; // the pipeline has the stream. After a stop there may be another one, which does not.
  ComPtr<IMFAttributes> attributes;
  ComPtr<IMFPresentationDescriptor> descriptor;
  Stream stream{*this};
  friend class Stream;

public:
  const std::unique_ptr<Channel> channel;
  const bool chinese;

  Source(std::unique_ptr<Channel> c, bool zh) : channel(std::move(c)), chinese(zh) {}
  ~Source() { Shutdown(); }

  HRESULT Init(IMFAttributes *from) {
    IMFStreamDescriptor *one = nullptr;
    auto hr = MFCreateEventQueue(&queue);
    if (SUCCEEDED(hr)) hr = stream.Init();
    if (SUCCEEDED(hr)) one = stream.descriptor.Get();
    if (SUCCEEDED(hr)) hr = MFCreatePresentationDescriptor(1, &one, &descriptor);
    if (SUCCEEDED(hr)) hr = descriptor->SelectStream(0);
    if (SUCCEEDED(hr)) hr = MFCreateAttributes(&attributes, 8);
    if (SUCCEEDED(hr)) hr = from->CopyAllItems(attributes.Get());
    if (FAILED(hr)) return hr;
    // One plain profile for everything, like a simple webcam. Works without it, too.
    ComPtr<IMFSensorProfileCollection> profiles;
    ComPtr<IMFSensorProfile> profile;
    if (SUCCEEDED(MFCreateSensorProfileCollection(&profiles)) &&
        SUCCEEDED(MFCreateSensorProfile(KSCAMERAPROFILE_Legacy, 0, nullptr, &profile)) &&
        SUCCEEDED(profile->AddProfileFilter(0, L"((RES==;FRT<=30,1;SUT==))")) && SUCCEEDED(profiles->AddProfile(profile.Get())))
      attributes->SetUnknown(MF_DEVICEMFT_SENSORPROFILE_COLLECTION, profiles.Get());
    return S_OK;
  }

  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = nullptr;
    if (id == __uuidof(IUnknown) || id == __uuidof(IMFMediaEventGenerator) || id == __uuidof(IMFMediaSource) ||
        id == __uuidof(IMFMediaSourceEx))
      *p = static_cast<IMFMediaSourceEx *>(this);
    else if (id == __uuidof(IMFGetService)) *p = static_cast<IMFGetService *>(this);
    else if (id == __uuidof(IKsControl)) *p = static_cast<IKsControl *>(this);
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

  STDMETHODIMP GetCharacteristics(DWORD *p) override {
    if (!p) return E_POINTER;
    *p = MFMEDIASOURCE_IS_LIVE;
    std::lock_guard guard(control);
    return gone ? MF_E_SHUTDOWN : S_OK;
  }
  STDMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor **p) override {
    if (!p) return E_POINTER;
    std::lock_guard guard(control);
    return gone ? MF_E_SHUTDOWN : descriptor->Clone(p);
  }
  STDMETHODIMP Start(IMFPresentationDescriptor *wanted, const GUID *unit, const PROPVARIANT *from) override {
    if (!wanted || !from) return E_INVALIDARG;
    if (unit && *unit != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;
    ComPtr<IMFStreamDescriptor> chosen;
    ComPtr<IMFMediaTypeHandler> handler;
    ComPtr<IMFMediaType> type;
    BOOL on = FALSE;
    auto hr = wanted->GetStreamDescriptorByIndex(0, &on, &chosen);
    if (SUCCEEDED(hr)) hr = chosen->GetMediaTypeHandler(&handler);
    if (SUCCEEDED(hr)) hr = handler->GetCurrentMediaType(&type);
    const Format *f = SUCCEEDED(hr) ? Find(type.Get()) : nullptr;
    if (SUCCEEDED(hr) && on && !f) hr = MF_E_INVALIDMEDIATYPE;
    if (FAILED(hr)) return hr;

    std::lock_guard guard(control);
    if (gone) return MF_E_SHUTDOWN;
    if (!on) stream.Halt();
    else {
      hr = queue->QueueEventParamUnk(known ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK, static_cast<IMFMediaStream2 *>(&stream));
      if (SUCCEEDED(hr)) hr = stream.Run(f);
      if (SUCCEEDED(hr)) hr = stream.Tell(MEStreamStarted);
    }
    known = on;
    return SUCCEEDED(hr) ? Tell(MESourceStarted) : hr;
  }
  STDMETHODIMP Stop() override {
    std::lock_guard guard(control);
    if (gone) return MF_E_SHUTDOWN;
    stream.Halt();
    const auto hr = known ? stream.Tell(MEStreamStopped) : S_OK;
    known = false;
    return SUCCEEDED(hr) ? Tell(MESourceStopped) : hr;
  }
  STDMETHODIMP Pause() override { return MF_E_INVALID_STATE_TRANSITION; } // a live picture cannot wait
  STDMETHODIMP Shutdown() override {
    std::lock_guard guard(control);
    if (gone) return MF_E_SHUTDOWN;
    gone = true;
    stream.Shutdown();
    if (queue) queue->Shutdown();
    return S_OK;
  }
  bool Gone() {
    std::lock_guard guard(control);
    return gone;
  }

  STDMETHODIMP GetSourceAttributes(IMFAttributes **p) override { return p ? attributes.CopyTo(p) : E_POINTER; }
  STDMETHODIMP GetStreamAttributes(DWORD id, IMFAttributes **p) override {
    return !p ? E_POINTER : id ? MF_E_INVALIDSTREAMNUMBER : stream.attributes.CopyTo(p);
  }
  STDMETHODIMP SetD3DManager(IUnknown *) override { return S_OK; } // the pictures are in ordinary memory

  STDMETHODIMP GetService(REFGUID, REFIID, void **p) override {
    if (p) *p = nullptr;
    return MF_E_UNSUPPORTED_SERVICE;
  }
  STDMETHODIMP KsProperty(PKSPROPERTY p, ULONG n, void *to, ULONG room, ULONG *used) override {
    // No zoom, exposure and so on: that is set on the phone.
    if (!p || n < sizeof *p || p->Set != kFrames) return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
    if (p->Id || !(p->Flags & KSPROPERTY_TYPE_GET)) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
    const ULONG need = ULONG((channel->name.size() + 1) * sizeof(wchar_t));
    if (used) *used = need;
    if (room < need || !to) return HRESULT_FROM_WIN32(room ? ERROR_INSUFFICIENT_BUFFER : ERROR_MORE_DATA);
    std::copy_n(reinterpret_cast<const uint8_t *>(channel->name.c_str()), need, static_cast<uint8_t *>(to));
    return S_OK;
  }
  STDMETHODIMP KsMethod(PKSMETHOD, ULONG, void *, ULONG, ULONG *) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
  STDMETHODIMP KsEvent(PKSEVENT, ULONG, void *, ULONG, ULONG *) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
};

ULONG Stream::AddRef() { return src.AddRef(); }
ULONG Stream::Release() { return src.Release(); }
HRESULT Stream::GetMediaSource(IMFMediaSource **p) {
  if (!p) return E_POINTER;
  (*p = &src)->AddRef();
  return S_OK;
}
// The camera service does this when the last program has stopped looking and the camera stays open.
HRESULT Stream::SetStreamState(MF_STREAM_STATE to) {
  std::lock_guard one(src.control);
  if (src.gone) return MF_E_SHUTDOWN;
  if (to == MF_STREAM_STATE_STOPPED) {
    Halt();
    return S_OK;
  }
  if (to == MF_STREAM_STATE_RUNNING && !worker.joinable()) return Run(format);
  if (!worker.joinable() || (to != MF_STREAM_STATE_PAUSED && to != MF_STREAM_STATE_RUNNING)) return MF_E_INVALID_STATE_TRANSITION;
  std::lock_guard guard(mu);
  state = to;
  return S_OK;
}

void Stream::Produce(Format f) {
  using clock = std::chrono::steady_clock;
  using Ticks = std::chrono::duration<int64_t, std::ratio<1, 10000000>>;
  struct Handle {
    HANDLE h;
    ~Handle() { CloseHandle(h); }
  } timer{CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS)};
  if (!timer.h) throw std::bad_alloc();
  listalk::Pictures pictures(f.pixel, int(f.w), int(f.h), src.chinese);
  const HANDLE either[] = {halt, timer.h};
  bool first = true;
  for (auto next = clock::now();;) {
    next = std::max(next + Ticks(kInterval), clock::now());
    LARGE_INTEGER wait;
    wait.QuadPart = std::min<int64_t>(-1, std::chrono::duration_cast<Ticks>(clock::now() - next).count());
    SetWaitableTimer(timer.h, &wait, 0, nullptr, nullptr, FALSE);
    if (WaitForMultipleObjects(2, either, FALSE, INFINITE) != WAIT_OBJECT_0 + 1) return;
    ComPtr<IUnknown> token;
    {
      std::lock_guard guard(mu);
      if (state != MF_STREAM_STATE_RUNNING || asked.empty()) continue;
      token = std::move(asked.front());
      asked.pop_front();
    }
    ComPtr<IMFSample> sample;
    auto hr = NewSample(pictures.Next(src.channel->Look()), token.Get(), first, &sample);
    if (SUCCEEDED(hr)) hr = queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.Get());
    if (FAILED(hr)) queue->QueueEventParamVar(MEError, GUID_NULL, hr, nullptr);
    first = false;
  }
}

// What Windows creates first. It hands over what the app has said about the
// camera as attributes, then asks for the source.
class Activate final : public IMFActivate, Counted {
  std::atomic<ULONG> refs{1};
  std::mutex mu;
  ComPtr<IMFAttributes> a;
  ComPtr<Source> source;

public:
  HRESULT Init() { return MFCreateAttributes(&a, 8); }

  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = id == __uuidof(IUnknown) || id == __uuidof(IMFAttributes) || id == __uuidof(IMFActivate) ? static_cast<IMFActivate *>(this)
                                                                                                  : nullptr;
    if (!*p) return E_NOINTERFACE;
    AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return ++refs; }
  STDMETHODIMP_(ULONG) Release() override {
    const auto n = --refs;
    if (!n) delete this;
    return n;
  }

  STDMETHODIMP ActivateObject(REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = nullptr;
    std::lock_guard guard(mu);
    if (!source || source->Gone()) {
      source.Reset();
      try {
        auto channel = std::make_unique<Channel>(Text(a.Get(), kUser));
        source.Attach(new Source(std::move(channel), MFGetAttributeUINT32(a.Get(), kChinese, 0) != 0));
      } catch (...) {
        return E_OUTOFMEMORY;
      }
      const auto hr = source->Init(a.Get());
      if (FAILED(hr)) {
        source.Reset();
        return hr;
      }
    }
    return source->QueryInterface(id, p);
  }
  STDMETHODIMP ShutdownObject() override {
    std::lock_guard guard(mu);
    if (source) source->Shutdown();
    source.Reset();
    return S_OK;
  }
  STDMETHODIMP DetachObject() override {
    std::lock_guard guard(mu);
    source.Reset();
    return S_OK;
  }

#define PASS(name, params, args)                                                                                                 \
  STDMETHODIMP name params override { return a->name args; }
  PASS(GetItem, (REFGUID k, PROPVARIANT *v), (k, v))
  PASS(GetItemType, (REFGUID k, MF_ATTRIBUTE_TYPE *t), (k, t))
  PASS(CompareItem, (REFGUID k, REFPROPVARIANT v, BOOL *same), (k, v, same))
  PASS(Compare, (IMFAttributes * o, MF_ATTRIBUTES_MATCH_TYPE t, BOOL *same), (o, t, same))
  PASS(GetUINT32, (REFGUID k, UINT32 *v), (k, v))
  PASS(GetUINT64, (REFGUID k, UINT64 *v), (k, v))
  PASS(GetDouble, (REFGUID k, double *v), (k, v))
  PASS(GetGUID, (REFGUID k, GUID *v), (k, v))
  PASS(GetStringLength, (REFGUID k, UINT32 *n), (k, n))
  PASS(GetString, (REFGUID k, LPWSTR s, UINT32 room, UINT32 *n), (k, s, room, n))
  PASS(GetAllocatedString, (REFGUID k, LPWSTR *s, UINT32 *n), (k, s, n))
  PASS(GetBlobSize, (REFGUID k, UINT32 *n), (k, n))
  PASS(GetBlob, (REFGUID k, UINT8 *b, UINT32 room, UINT32 *n), (k, b, room, n))
  PASS(GetAllocatedBlob, (REFGUID k, UINT8 **b, UINT32 *n), (k, b, n))
  PASS(GetUnknown, (REFGUID k, REFIID id, LPVOID *p), (k, id, p))
  PASS(SetItem, (REFGUID k, REFPROPVARIANT v), (k, v))
  PASS(DeleteItem, (REFGUID k), (k))
  PASS(DeleteAllItems, (), ())
  PASS(SetUINT32, (REFGUID k, UINT32 v), (k, v))
  PASS(SetUINT64, (REFGUID k, UINT64 v), (k, v))
  PASS(SetDouble, (REFGUID k, double v), (k, v))
  PASS(SetGUID, (REFGUID k, REFGUID v), (k, v))
  PASS(SetString, (REFGUID k, LPCWSTR v), (k, v))
  PASS(SetBlob, (REFGUID k, const UINT8 *b, UINT32 n), (k, b, n))
  PASS(SetUnknown, (REFGUID k, IUnknown *v), (k, v))
  PASS(LockStore, (), ())
  PASS(UnlockStore, (), ())
  PASS(GetCount, (UINT32 * n), (n))
  PASS(GetItemByIndex, (UINT32 i, GUID *k, PROPVARIANT *v), (i, k, v))
  PASS(CopyAllItems, (IMFAttributes * to), (to))
#undef PASS
};

class Factory final : public IClassFactory, Counted {
  std::atomic<ULONG> refs{1};

public:
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = id == __uuidof(IUnknown) || id == __uuidof(IClassFactory) ? static_cast<IClassFactory *>(this) : nullptr;
    if (!*p) return E_NOINTERFACE;
    AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return ++refs; }
  STDMETHODIMP_(ULONG) Release() override {
    const auto n = --refs;
    if (!n) delete this;
    return n;
  }
  STDMETHODIMP CreateInstance(IUnknown *outer, REFIID id, void **p) override {
    if (!p) return E_POINTER;
    *p = nullptr;
    if (outer) return CLASS_E_NOAGGREGATION;
    ComPtr<Activate> made;
    made.Attach(new (std::nothrow) Activate);
    const auto hr = made ? made->Init() : E_OUTOFMEMORY;
    return SUCCEEDED(hr) ? made->QueryInterface(id, p) : hr;
  }
  STDMETHODIMP LockServer(BOOL lock) override {
    objects += lock ? 1 : -1;
    return S_OK;
  }
};
} // namespace

// Exported by name through Source.def, as COM expects.
STDAPI DllGetClassObject(REFCLSID cls, REFIID id, LPVOID *p) {
  if (!p) return E_POINTER;
  *p = nullptr;
  if (cls != kCamera) return CLASS_E_CLASSNOTAVAILABLE;
  ComPtr<Factory> f;
  f.Attach(new (std::nothrow) Factory);
  return f ? f->QueryInterface(id, p) : E_OUTOFMEMORY;
}
STDAPI DllCanUnloadNow(void) { return objects.load() == 0 ? S_OK : S_FALSE; }
