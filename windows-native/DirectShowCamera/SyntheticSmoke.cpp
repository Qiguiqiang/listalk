// SPDX-License-Identifier: Apache-2.0
// Opens only LisTalk's own COM filter in a disposable CI user. Never bind a
// real camera.
#include "../VirtualCamera/FrameChannelCore.h"
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <dshow.h>
#include <memory>
#include <sddl.h>
#include <stdexcept>
#include <string>
#include <vector>
#include <windows.h>

const CLSID ours = {0x6498238a,
                    0xa223,
                    0x4ec8,
                    {0xb9, 0x25, 0x11, 0x3a, 0xf8, 0xc5, 0x2b, 0x32}};
void want(bool ok, const char *m) {
  if (!ok)
    throw std::runtime_error(m);
  printf("PASS %s\n", m);
}
void check(HRESULT hr, const char *m) {
  if (FAILED(hr)) {
    fprintf(stderr, "%s HRESULT 0x%08lx\n", m, (unsigned long)hr);
    throw std::runtime_error(m);
  }
}
template <class T> struct Ptr {
  T *p = nullptr;
  ~Ptr() {
    if (p)
      p->Release();
  }
  T *operator->() { return p; }
  T **put() {
    if (p)
      p->Release();
    p = nullptr;
    return &p;
  }
};
bool Find(IBaseFilter **src) {
  Ptr<ICreateDevEnum> dev;
  check(CoCreateInstance(CLSID_SystemDeviceEnum, nullptr, CLSCTX_INPROC_SERVER,
                         IID_ICreateDevEnum, (void **)dev.put()),
        "system device enumerator");
  Ptr<IEnumMoniker> en;
  auto hr =
      dev->CreateClassEnumerator(CLSID_VideoInputDeviceCategory, en.put(), 0);
  if (hr == S_FALSE)
    return false;
  check(hr, "video category");
  Ptr<IMoniker> mk;
  while (en->Next(1, mk.put(), nullptr) == S_OK) {
    Ptr<IPropertyBag> bag;
    if (FAILED(mk->BindToStorage(nullptr, nullptr, IID_IPropertyBag,
                                 (void **)bag.put())))
      continue;
    VARIANT v;
    VariantInit(&v);
    hr = bag->Read(L"CLSID", &v, nullptr);
    CLSID id{};
    bool yes = SUCCEEDED(hr) && V_VT(&v) == VT_BSTR &&
               SUCCEEDED(CLSIDFromString(V_BSTR(&v), &id)) && id == ours;
    VariantClear(&v);
    if (!yes)
      continue;
    if (src) {
      check(bag->Read(L"FriendlyName", &v, nullptr), "name");
      want(V_VT(&v) == VT_BSTR &&
               wcscmp(V_BSTR(&v), L"LisTalk Phone Camera") == 0,
           "published camera friendly name");
      VariantClear(&v);
      check(mk->BindToObject(nullptr, nullptr, IID_IBaseFilter, (void **)src),
            "bind selected LisTalk device");
    }
    return true;
  }
  return false;
}
// Capture stable instance identities, not friendly names or class IDs alone.
// This code never calls BindToObject. Keep the private snapshot in an ephemeral
// file and report counts only; hardware paths must not enter CI logs/artifacts.
void SnapshotOthers(const wchar_t *destination, unsigned expectedOurs) {
  Ptr<ICreateDevEnum> sys;
  check(CoCreateInstance(CLSID_SystemDeviceEnum, nullptr, CLSCTX_INPROC_SERVER,
                         IID_ICreateDevEnum, (void **)sys.put()),
        "enumerate video category");
  Ptr<IBindCtx> ctx;
  check(CreateBindCtx(0, ctx.put()), "create moniker context");
  Ptr<IEnumMoniker> en;
  auto hr =
      sys->CreateClassEnumerator(CLSID_VideoInputDeviceCategory, en.put(), 0);
  std::vector<std::wstring> ids;
  unsigned ourCount = 0;
  if (hr != S_FALSE) {
    check(hr, "video inventory");
    Ptr<IMoniker> mk;
    for (;;) {
      hr = en->Next(1, mk.put(), nullptr);
      if (hr == S_FALSE)
        break;
      check(hr, "read next device identity");
      LPOLESTR raw = nullptr;
      check(mk->GetDisplayName(ctx.p, nullptr, &raw),
            "stable moniker identity");
      std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> owned(raw,
                                                               &CoTaskMemFree);
      if (!raw || !*raw)
        throw std::runtime_error("empty device identity");
      bool oursFound = false;
      Ptr<IPropertyBag> bag;
      if (SUCCEEDED(mk->BindToStorage(ctx.p, nullptr, IID_IPropertyBag,
                                      (void **)bag.put()))) {
        VARIANT v;
        VariantInit(&v);
        CLSID id{};
        oursFound = SUCCEEDED(bag->Read(L"CLSID", &v, nullptr)) &&
                    V_VT(&v) == VT_BSTR && V_BSTR(&v) &&
                    SUCCEEDED(CLSIDFromString(V_BSTR(&v), &id)) && id == ours;
        VariantClear(&v);
      }
      if (oursFound)
        ++ourCount;
      else
        ids.emplace_back(raw);
    }
  }
  want(ourCount == expectedOurs,
       "exactly the expected number of LisTalk devices");
  std::sort(ids.begin(),
            ids.end()); // compare multisets: separate instances stay separate.
  std::unique_ptr<FILE, decltype(&fclose)> file(_wfopen(destination, L"wb"),
                                                &fclose);
  if (!file)
    throw std::runtime_error("cannot create temporary inventory");
  auto write = [&](const void *data, size_t size) {
    if (fwrite(data, 1, size, file.get()) != size)
      throw std::runtime_error("incomplete inventory");
  };
  const uint32_t count = static_cast<uint32_t>(ids.size());
  write(&count, sizeof(count));
  for (const auto &id : ids) {
    uint32_t n = static_cast<uint32_t>(id.size());
    write(&n, sizeof(n));
    write(id.data(), n * sizeof(wchar_t));
  }
  if (fflush(file.get()))
    throw std::runtime_error("inventory flush failed");
  printf("Inventory: %u non-LisTalk devices; identities not logged.\n", count);
}
struct Map {
  HANDLE h = nullptr;
  BYTE *p = nullptr;
  Map() {
    HANDLE t = nullptr;
    want(OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &t),
         "fixture account identity");
    DWORD n = 0;
    GetTokenInformation(t, TokenUser, nullptr, 0, &n);
    std::vector<BYTE> b(n);
    want(GetTokenInformation(t, TokenUser, b.data(), n, &n), "fixture SID");
    CloseHandle(t);
    wchar_t *sid = nullptr;
    want(ConvertSidToStringSidW(((TOKEN_USER *)b.data())->User.Sid, &sid),
         "fixture SID text");
    std::wstring name = L"Local\\LisTalk.CameraFrames.v2.";
    name += sid;
    std::wstring sd = L"D:P(A;;GA;;;";
    sd += sid;
    sd += L")";
    LocalFree(sid);
    PSECURITY_DESCRIPTOR desc = nullptr;
    want(ConvertStringSecurityDescriptorToSecurityDescriptorW(
             sd.c_str(), SDDL_REVISION_1, &desc, nullptr),
         "owner-only mapping DACL");
    SECURITY_ATTRIBUTES sa{sizeof(sa), desc, FALSE};
    h = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0,
                           srvcam::kTotalBytes, name.c_str());
    auto last = GetLastError();
    LocalFree(desc);
    want(h && last != ERROR_ALREADY_EXISTS,
         "isolated, fresh unpublished mapping");
    p = (BYTE *)MapViewOfFile(h, FILE_MAP_WRITE, 0, 0, srvcam::kTotalBytes);
    want(p, "map synthetic frames");
    srvcam::WriterInit(p);
  }
  ~Map() {
    if (p) {
      srvcam::StoreU32(p + srvcam::kOffActive, 0);
      UnmapViewOfFile(p);
    }
    if (h)
      CloseHandle(h);
  }
  void Red() {
    LARGE_INTEGER t, f;
    QueryPerformanceCounter(&t);
    QueryPerformanceFrequency(&f);
    auto us = t.QuadPart / f.QuadPart * 1000000 +
              t.QuadPart % f.QuadPart * 1000000 / f.QuadPart;
    std::vector<BYTE> bgra(320 * 240 * 4);
    for (size_t i = 0; i < bgra.size(); i += 4) {
      bgra[i + 2] = 240;
      bgra[i + 3] = 255;
    }
    srvcam::WriterPublish(p, bgra.data(), 320, 240, 320 * 4, 12, 0, false, us);
  }
};
struct Sink final : IPin, IMemInputPin {
  std::atomic<ULONG> refs{1};
  std::atomic<int> red{0}, black{0};
  Ptr<IMemAllocator> allocator;
  STDMETHODIMP QueryInterface(REFIID id, void **p) override {
    if (!p)
      return E_POINTER;
    *p = nullptr;
    if (id == IID_IUnknown || id == IID_IPin)
      *p = (IPin *)this;
    else if (id == IID_IMemInputPin)
      *p = (IMemInputPin *)this;
    else
      return E_NOINTERFACE;
    AddRef();
    return S_OK;
  }
  STDMETHODIMP_(ULONG) AddRef() override { return ++refs; }
  STDMETHODIMP_(ULONG) Release() override { return --refs; } // stack fixture
  STDMETHODIMP Connect(IPin *, const AM_MEDIA_TYPE *) override {
    return E_NOTIMPL;
  }
  STDMETHODIMP ReceiveConnection(IPin *, const AM_MEDIA_TYPE *mt) override {
    return QueryAccept(mt) == S_OK ? S_OK : VFW_E_TYPE_NOT_ACCEPTED;
  }
  STDMETHODIMP Disconnect() override { return S_OK; }
  STDMETHODIMP ConnectedTo(IPin **) override { return VFW_E_NOT_CONNECTED; }
  STDMETHODIMP ConnectionMediaType(AM_MEDIA_TYPE *) override {
    return E_NOTIMPL;
  }
  STDMETHODIMP QueryPinInfo(PIN_INFO *) override { return E_NOTIMPL; }
  STDMETHODIMP QueryDirection(PIN_DIRECTION *p) override {
    *p = PINDIR_INPUT;
    return S_OK;
  }
  STDMETHODIMP QueryId(LPWSTR *) override { return E_NOTIMPL; }
  STDMETHODIMP QueryAccept(const AM_MEDIA_TYPE *m) override {
    return m && m->subtype == MEDIASUBTYPE_RGB24 ? S_OK : S_FALSE;
  }
  STDMETHODIMP EnumMediaTypes(IEnumMediaTypes **) override { return E_NOTIMPL; }
  STDMETHODIMP QueryInternalConnections(IPin **, ULONG *) override {
    return E_NOTIMPL;
  }
  STDMETHODIMP EndOfStream() override { return S_OK; }
  STDMETHODIMP BeginFlush() override { return S_OK; }
  STDMETHODIMP EndFlush() override { return S_OK; }
  STDMETHODIMP NewSegment(REFERENCE_TIME, REFERENCE_TIME, double) override {
    return S_OK;
  }
  STDMETHODIMP GetAllocator(IMemAllocator **p) override {
    if (!p)
      return E_POINTER;
    *p = nullptr;
    return VFW_E_NO_ALLOCATOR;
  }
  STDMETHODIMP NotifyAllocator(IMemAllocator *a, BOOL) override {
    if (!a)
      return E_POINTER;
    a->AddRef();
    *allocator.put() = a;
    return S_OK;
  }
  STDMETHODIMP GetAllocatorRequirements(ALLOCATOR_PROPERTIES *) override {
    return E_NOTIMPL;
  }
  STDMETHODIMP Receive(IMediaSample *s) override {
    BYTE *b = nullptr;
    if (FAILED(s->GetPointer(&b)) || s->GetActualDataLength() != 640 * 480 * 3)
      return E_FAIL;
    auto mid = b + (240 * 640 + 320) * 3;
    if (mid[0] == 0 && mid[1] == 0 && mid[2] >= 230)
      ++red;
    else if (mid[0] == 0 && mid[1] == 0 && mid[2] == 0)
      ++black;
    return S_OK;
  }
  STDMETHODIMP ReceiveMultiple(IMediaSample **s, long n, long *got) override {
    *got = 0;
    for (long i = 0; i < n; i++) {
      if (FAILED(Receive(s[i])))
        return E_FAIL;
      ++*got;
    }
    return S_OK;
  }
  STDMETHODIMP ReceiveCanBlock() override { return S_FALSE; }
};
bool Wait(const std::atomic<int> &v, int min) {
  for (int i = 0; i < 100; i++) {
    if (v.load() >= min)
      return true;
    Sleep(30);
  }
  return false;
}
struct Runtime {
  IBaseFilter *f;
  IPin *p;
  ~Runtime() {
    f->Stop();
    p->Disconnect();
  }
};
int wmain(int argc, wchar_t **argv) {
  bool snap = argc == 4 && !wcscmp(argv[1], L"--snapshot-other") &&
              (!wcscmp(argv[3], L"0") || !wcscmp(argv[3], L"1"));
  if (!snap && (argc != 2 || (wcscmp(argv[1], L"--present") &&
                              wcscmp(argv[1], L"--absent"))))
    return 2;
  check(CoInitializeEx(nullptr, COINIT_MULTITHREADED), "initialize COM");
  int rc = 1;
  try {
    if (snap) {
      SnapshotOthers(argv[2], argv[3][0] - L'0');
      CoUninitialize();
      return 0;
    }
    if (!wcscmp(argv[1], L"--absent")) {
      want(!Find(nullptr), "camera not enumerated");
      CoUninitialize();
      return 0;
    }
    {
      Ptr<IBaseFilter> source;
      want(Find(source.put()), "device enumerated in video-input category");
      Ptr<IEnumPins> en;
      check(source->EnumPins(en.put()), "enumerate source pins");
      Ptr<IPin> pin;
      want(en->Next(1, pin.put(), nullptr) == S_OK, "capture pin present");
      Ptr<IKsPropertySet> cat;
      check(pin->QueryInterface(IID_IKsPropertySet, (void **)cat.put()),
            "capture pin category");
      GUID id{};
      DWORD len = 0;
      check(cat->Get(AMPROPSETID_Pin, AMPROPERTY_PIN_CATEGORY, nullptr, 0, &id,
                     sizeof(id), &len),
            "read pin category");
      want(id == PIN_CATEGORY_CAPTURE, "capture category advertised");
      Ptr<IAMStreamConfig> conf;
      check(pin->QueryInterface(IID_IAMStreamConfig, (void **)conf.put()),
            "format negotiation");
      AM_MEDIA_TYPE *m = nullptr;
      VIDEO_STREAM_CONFIG_CAPS caps{};
      check(conf->GetStreamCaps(0, &m, (BYTE *)&caps), "video format");
      want(caps.MinOutputSize.cx == 640 && caps.MinOutputSize.cy == 480 &&
               m->subtype == MEDIASUBTYPE_RGB24,
           "640x480 RGB24 capture output");
      CoTaskMemFree(m->pbFormat);
      CoTaskMemFree(m);
      Sink sink;
      AM_MEDIA_TYPE partial{};
      partial.majortype = MEDIATYPE_Video;
      partial.subtype = MEDIASUBTYPE_YUY2;
      want(FAILED(pin->Connect(&sink, &partial)),
           "incompatible subtype rejected");
      partial.subtype = GUID_NULL;
      check(pin->Connect(&sink, &partial), "partial video format negotiated");
      check(pin->Disconnect(), "disconnect first graph");
      check(pin->Connect(&sink, nullptr), "connect real COM capture pin");
      Runtime stop{source.p, pin.p};
      check(source->Run(0), "run source");
      want(Wait(sink.black, 2),
           "inactive source yields black, opens no camera");
      Map map;
      map.Red();
      want(Wait(sink.red, 2),
           "external DirectShow consumer receives synthetic red pixels");
      check(source->Pause(), "pause source");
      check(source->Run(0), "resume source");
      int n = sink.black.load();
      want(Wait(sink.black, n + 2), "stale publisher blanks before timeout");
      map.Red();
      want(Wait(sink.red, sink.red.load() + 1), "live publisher resumes");
      srvcam::StoreU32(map.p + srvcam::kOffActive, 0);
      int before = sink.black.load();
      want(Wait(sink.black, before + 2), "revoked consent produces black");
    }
    rc = 0;
  } catch (const std::exception &e) {
    fprintf(stderr, "FAIL %s\n", e.what());
  }
  CoUninitialize();
  return rc;
}
