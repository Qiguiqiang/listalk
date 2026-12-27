// SPDX-License-Identifier: Apache-2.0
// Checks the system camera, in one of two ways:
//   SourceChecks.exe LisTalkCamSystem64.dll
//     the DLL itself, with made-up pictures. No registration, no service, no phone.
//   SourceChecks.exe --camera LisTalkCam
//     what an app gets from the camera of that name on this PC right now.
#define NOMINMAX
#include "../DirectShowCamera/BgrOutput.h"
#include <windows.h> // the ones below rely on it
#include <cstdio>
#include <cstdlib>
#include <functional>
#include <ks.h>
#include <ksproxy.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <sddl.h>
#include <string>
#include <vector>
#include <wrl/client.h>
using Microsoft::WRL::ComPtr;

static void Want(bool ok, const char *what) {
  printf("%s %s\n", ok ? "PASS" : "FAIL", what);
  fflush(stdout);
  if (!ok) exit(1);
}

const CLSID kCamera = {0xd04c3d2e, 0x0c28, 0x442c, {0x99, 0x5b, 0x94, 0xf8, 0xe1, 0xab, 0x8b, 0x9a}};
const GUID kFrames = {0x45e33f38, 0x2333, 0x471b, {0x95, 0x8a, 0x7a, 0xa4, 0xe9, 0x4b, 0xd2, 0x2b}};
const GUID kUser = {0xd0023c5a, 0xd087, 0x4dd4, {0xb9, 0x0c, 0x52, 0x4f, 0x3c, 0x1f, 0x3c, 0xe2}};

static std::wstring UserSid() {
  HANDLE t = nullptr;
  OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &t);
  DWORD n = 0;
  GetTokenInformation(t, TokenUser, nullptr, 0, &n);
  std::vector<BYTE> b(n);
  GetTokenInformation(t, TokenUser, b.data(), n, &n);
  CloseHandle(t);
  wchar_t *sid = nullptr;
  ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER *>(b.data())->User.Sid, &sid);
  std::wstring out = sid;
  LocalFree(sid);
  return out;
}

static uint64_t NowUs() {
  LARGE_INTEGER t, f;
  QueryPerformanceCounter(&t);
  QueryPerformanceFrequency(&f);
  return uint64_t(t.QuadPart / f.QuadPart * 1000000 + t.QuadPart % f.QuadPart * 1000000 / f.QuadPart);
}

struct Publisher { // the app's side of the shared memory
  HANDLE h = nullptr;
  uint8_t *p = nullptr;
  explicit Publisher(const wchar_t *name) : h(OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name)) {
    p = h ? static_cast<uint8_t *>(MapViewOfFile(h, FILE_MAP_WRITE, 0, 0, srvcam::kTotalBytes)) : nullptr;
  }
  ~Publisher() {
    if (p) UnmapViewOfFile(p);
    if (h) CloseHandle(h);
  }
  void Red() {
    std::vector<uint8_t> px(320 * 180 * 4, 0);
    for (size_t i = 2; i < px.size(); i += 4) px[i] = 255;
    srvcam::WriterPublish(p, px.data(), 320, 180, 320 * 4, 30, 0, false, NowUs());
  }
  void Off() { srvcam::StoreU32(p + srvcam::kOffActive, 0); }
};

struct Shape {
  GUID sub{};
  UINT32 w = 0, h = 0, num = 0, den = 1;
  explicit Shape(IMFMediaType *t) {
    t->GetGUID(MF_MT_SUBTYPE, &sub);
    MFGetAttributeSize(t, MF_MT_FRAME_SIZE, &w, &h);
    MFGetAttributeRatio(t, MF_MT_FRAME_RATE, &num, &den);
  }
  std::string Name() const {
    char s[80];
    snprintf(s, sizeof s, "%ux%u %.4s %u/s", w, h, reinterpret_cast<const char *>(&sub.Data1), num / (den ? den : 1));
    return s;
  }
};

enum class Seen { Nothing, Red, Card, Black, Other };

// The next picture. The middle is red while sharing; the card has text there and
// a dark, not quite black, background.
static Seen Next(IMFSourceReader *reader, const Shape &s, LONGLONG *at = nullptr) {
  for (int i = 0; i < 20; ++i) {
    DWORD stream = 0, flags = 0;
    LONGLONG when = 0;
    ComPtr<IMFSample> sample;
    const auto hr = reader->ReadSample(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, &stream, &flags, &when, &sample);
    if (FAILED(hr) || (flags & MF_SOURCE_READERF_ERROR)) {
      printf("     ReadSample 0x%08lx, flags 0x%lx\n", hr, flags);
      return Seen::Nothing;
    }
    if (!sample) continue;
    ComPtr<IMFMediaBuffer> buffer;
    BYTE *b = nullptr;
    DWORD n = 0;
    if (FAILED(sample->ConvertToContiguousBuffer(&buffer)) || FAILED(buffer->Lock(&b, nullptr, &n))) return Seen::Nothing;
    const bool yuy2 = s.sub == MFVideoFormat_YUY2, nv12 = s.sub == MFVideoFormat_NV12;
    Seen seen = Seen::Other;
    if (n == (yuy2 ? s.w * s.h * 2 : s.w * s.h * 3 / 2) && (yuy2 || nv12)) {
      const size_t mid = size_t(s.h / 2) * s.w + s.w / 2;
      seen = abs(b[yuy2 ? mid * 2 : mid] - 82) < 3 ? Seen::Red : b[0] <= 16 ? Seen::Black : Seen::Card;
    } else {
      printf("     %lu bytes for %s\n", n, s.Name().c_str());
    }
    buffer->Unlock();
    if (at) *at = when;
    return seen;
  }
  return Seen::Nothing;
}
static bool Turns(IMFSourceReader *reader, const Shape &s, Seen to, const std::function<void()> &meanwhile = [] {}) {
  for (int i = 0; i < 60; ++i) {
    meanwhile();
    if (Next(reader, s) == to) return true;
  }
  return false;
}

static std::wstring Memory(IUnknown *source) {
  ComPtr<IKsControl> ask;
  KSPROPERTY which{};
  which.Set = kFrames;
  which.Flags = KSPROPERTY_TYPE_GET;
  wchar_t name[200]{};
  ULONG n = 0;
  if (FAILED(source->QueryInterface(IID_PPV_ARGS(&ask)))) return {};
  Want(ask->KsProperty(&which, sizeof which, nullptr, 0, &n) == HRESULT_FROM_WIN32(ERROR_MORE_DATA) && n && n < sizeof name &&
           ask->KsProperty(&which, sizeof which, name, 4, &n) == HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER) &&
           SUCCEEDED(ask->KsProperty(&which, sizeof which, name, sizeof name, &n)), "the camera names its memory");
  which.Set = GUID{};
  Want(ask->KsProperty(&which, sizeof which, name, sizeof name, &n) == HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND), "other questions get no answer");
  return name;
}

static MediaEventType Event(IMFMediaEventGenerator *from, ComPtr<IUnknown> *what = nullptr) {
  ComPtr<IMFMediaEvent> e;
  MediaEventType type = MEUnknown;
  PROPVARIANT v{};
  if (FAILED(from->GetEvent(0, &e)) || FAILED(e->GetType(&type))) return MEError;
  if (what && SUCCEEDED(e->GetValue(&v)) && v.vt == VT_UNKNOWN) *what = v.punkVal;
  PropVariantClear(&v);
  return type;
}
// Starts it, and looks at how the stream is announced. "Updated" is for a pipeline that has it.
static bool Announces(IMFMediaSource *source, MediaEventType wanted, ComPtr<IMFMediaStream2> &stream) {
  ComPtr<IMFPresentationDescriptor> all;
  ComPtr<IUnknown> what;
  const PROPVARIANT now{};
  if (FAILED(source->CreatePresentationDescriptor(&all)) || FAILED(source->Start(all.Get(), nullptr, &now))) return false;
  for (;;) {
    const auto type = Event(source, &what);
    if (type == MEError) return false;
    if (type == MENewStream || type == MEUpdatedStream)
      return type == wanted && what && SUCCEEDED(what.As(&stream)) && Event(stream.Get()) == MEStreamStarted;
  }
}

static void DllChecks(const wchar_t *path) {
  const auto dll = LoadLibraryW(path);
  Want(dll != nullptr, "DLL loads");
  using GetClass = HRESULT(STDAPICALLTYPE *)(REFCLSID, REFIID, void **);
  const auto get = reinterpret_cast<GetClass>(GetProcAddress(dll, "DllGetClassObject"));
  std::wstring memory;
  {
    ComPtr<IClassFactory> factory;
    ComPtr<IMFActivate> activate;
    ComPtr<IMFMediaSourceEx> source;
    Want(get && SUCCEEDED(get(kCamera, IID_PPV_ARGS(&factory))) && SUCCEEDED(factory->CreateInstance(nullptr, IID_PPV_ARGS(&activate))),
         "camera is created");
    activate->SetString(kUser, UserSid().c_str());
    Want(SUCCEEDED(activate->ActivateObject(IID_PPV_ARGS(&source))), "an app opens it");
    memory = Memory(source.Get());
    Publisher phone(memory.c_str());
    Want(phone.p && srvcam::ChannelValid(phone.p), "the app can write to it");

    ComPtr<IMFSourceReader> reader;
    Want(SUCCEEDED(MFCreateSourceReaderFromMediaSource(source.Get(), nullptr, &reader)), "Media Foundation reads it");
    int formats = 0;
    for (;; ++formats) {
      ComPtr<IMFMediaType> type;
      if (FAILED(reader->GetNativeMediaType(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), formats, &type))) break;
      const Shape s(type.Get());
      phone.Off();
      Want(SUCCEEDED(reader->SetCurrentMediaType(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), nullptr, type.Get())), s.Name().c_str());
      Want(Turns(reader.Get(), s, Seen::Card), "  no phone: a card, not black");
      Want(Turns(reader.Get(), s, Seen::Red, [&] { phone.Red(); }), "  sharing: the phone picture");
      phone.Off();
      Want(Turns(reader.Get(), s, Seen::Card), "  switched off: the card again");
    }
    Want(formats == 6, "six formats");

    ComPtr<IMFMediaType> type;
    reader->GetCurrentMediaType(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), &type);
    const Shape s(type.Get());
    LONGLONG from = 0, to = 0;
    Next(reader.Get(), s, &from);
    const uint64_t began = NowUs();
    for (int i = 0; i < 60; ++i) Next(reader.Get(), s, &to);
    const double took = double(NowUs() - began) / 1000, stamped = double(to - from) / 10000;
    printf("     60 pictures in %.0f ms, stamped over %.0f ms\n", took, stamped);
    Want(took > 1900 && took < 2150 && stamped > 1900 && stamped < 2150, "30 pictures a second");
    Want(GetTickCount() - srvcam::LoadU32(phone.p + srvcam::kOffLookedMs) < 500, "the app can tell that somebody looks");
    phone.Red();
    Want(Turns(reader.Get(), s, Seen::Red) && Turns(reader.Get(), s, Seen::Card), "phone gone without a word: the card, not a frozen picture");

    reader.Reset();
    source->Shutdown();
    DWORD what = 0;
    Want(source->GetCharacteristics(&what) == MF_E_SHUTDOWN, "closed");
    ComPtr<IMFMediaSource> again;
    Want(SUCCEEDED(activate->ActivateObject(IID_PPV_ARGS(&again))) && SUCCEEDED(again->GetCharacteristics(&what)) &&
             what == MFMEDIASOURCE_IS_LIVE && Memory(again.Get()) != memory, "and opened again, with memory of its own");
    ComPtr<IMFMediaStream2> stream;
    Want(Announces(again.Get(), MENewStream, stream) && Announces(again.Get(), MEUpdatedStream, stream), "started, and started differently");
    // The camera service halts only the stream when the camera stays open for more programs.
    MF_STREAM_STATE state{};
    Want(SUCCEEDED(stream->SetStreamState(MF_STREAM_STATE_STOPPED)) && SUCCEEDED(stream->GetStreamState(&state)) &&
             state == MF_STREAM_STATE_STOPPED && FAILED(stream->RequestSample(nullptr)), "halted: no pictures");
    Want(SUCCEEDED(stream->SetStreamState(MF_STREAM_STATE_RUNNING)) && SUCCEEDED(stream->RequestSample(nullptr)) &&
             Event(stream.Get()) == MEMediaSample, "going on: a picture, and nothing said about an end");
    Want(SUCCEEDED(again->Stop()) && Event(stream.Get()) == MEStreamStopped && Announces(again.Get(), MENewStream, stream),
         "stopped, and started for the next program");
    stream.Reset();
    activate->ShutdownObject();
  }
  const auto idle = reinterpret_cast<HRESULT(STDAPICALLTYPE *)()>(GetProcAddress(dll, "DllCanUnloadNow"));
  bool free = false;
  for (int i = 0; i < 100 && !free; ++i, Sleep(20)) free = idle && idle() == S_OK; // MF lets go on its own threads
  Want(free, "nothing left behind");
  Want(!Publisher(memory.c_str()).p, "and the memory is gone");
}

static int Watch(const wchar_t *name) {
  ComPtr<IMFAttributes> ask;
  IMFActivate **all = nullptr;
  UINT32 n = 0;
  MFCreateAttributes(&ask, 1);
  ask->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
  MFEnumDeviceSources(ask.Get(), &all, &n);
  ComPtr<IMFActivate> ours;
  for (UINT32 i = 0; i < n; ++i) {
    wchar_t *label = nullptr;
    UINT32 len = 0;
    all[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &label, &len);
    printf("camera %u: %ls\n", i, label ? label : L"?");
    if (label && !ours && wcsncmp(label, name, wcslen(name)) == 0) ours = all[i];
    CoTaskMemFree(label);
    all[i]->Release();
  }
  CoTaskMemFree(all);
  Want(ours != nullptr, "the camera is on the list");
  ComPtr<IMFMediaSource> source;
  auto hr = ours->ActivateObject(IID_PPV_ARGS(&source));
  printf("     opening it: 0x%08lx\n", hr);
  Want(SUCCEEDED(hr), "an app opens it");
  ComPtr<IMFSourceReader> reader;
  Want(SUCCEEDED(MFCreateSourceReaderFromMediaSource(source.Get(), nullptr, &reader)), "Media Foundation reads it");
  ComPtr<IMFMediaType> type;
  reader->GetCurrentMediaType(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), &type);
  const Shape s(type.Get());
  printf("     %s\n", s.Name().c_str());
  for (int second = 0; second < 5; ++second) {
    int pictures = 0;
    const uint64_t until = NowUs() + 1000000;
    for (; NowUs() < until; ++pictures)
      if (Next(reader.Get(), s) == Seen::Nothing) Want(false, "pictures arrive (one program at a time can use a camera)");
    printf("     %d in one second\n", pictures);
  }
  source->Shutdown();
  return 0;
}

int wmain(int argc, wchar_t **argv) {
  CoInitializeEx(nullptr, COINIT_MULTITHREADED);
  Want(SUCCEEDED(MFStartup(MF_VERSION)), "Media Foundation");
  if (argc == 3 && !wcscmp(argv[1], L"--camera")) return Watch(argv[2]);
  if (argc < 2) return 2;
  DllChecks(argv[1]);
  MFShutdown();
  puts("ALL PASS");
  return 0;
}
