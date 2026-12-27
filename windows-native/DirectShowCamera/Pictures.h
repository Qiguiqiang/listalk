#pragma once
// What both cameras show: the newest phone picture in the format an app asked
// for, or a card that says the phone camera is off.
#include "BgrOutput.h"
#include <algorithm>
#include <string>
#include <vector>
#include <windows.h>

namespace listalk {

// Shown while no phone is sharing. A black picture would look like a fault.
inline void DrawCard(Canvas &c, bool zh) {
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
    text(zh ? L"在手机上打开听说看，开启「摄像头 → 电脑」" : L"Open LisTalkCam on your phone and switch on “Camera → PC”",
         c.h / 2 + c.h / 9, c.h / 27, RGB(154, 167, 184));
    GdiFlush();
    std::copy_n(static_cast<const uint8_t *>(bits), c.px.size(), c.px.data());
    SelectObject(dc, oldBmp);
  }
  if (bmp) DeleteObject(bmp);
  if (dc) DeleteDC(dc);
}

inline uint64_t NowUs() {
  LARGE_INTEGER t{}, f{};
  QueryPerformanceCounter(&t);
  QueryPerformanceFrequency(&f);
  return uint64_t(t.QuadPart / f.QuadPart * 1000000 + t.QuadPart % f.QuadPart * 1000000 / f.QuadPart);
}

// The current picture in the negotiated format, converted only when it changes.
class Pictures {
  const Pixel pixel;
  const bool zh;
  Canvas canvas;
  std::vector<uint8_t> scratch = std::vector<uint8_t>(srvcam::kMaxFrameBytes), out;
  uint64_t shown = ~0ull;

public:
  Pictures(Pixel p, int w, int h, bool chinese) : pixel(p), zh(chinese), out(FrameBytes(p, w, h)) { canvas.Reset(w, h); }
  // `view` is the shared memory, or null while there is none.
  const std::vector<uint8_t> &Next(const uint8_t *view) {
    const uint64_t live = LiveFrame(view, NowUs());
    if (live != shown && (!live || Render(view, scratch, canvas))) {
      if (!live) DrawCard(canvas, zh);
      Convert(canvas, pixel, out.data());
      shown = live;
    }
    return out;
  }
};

} // namespace listalk
