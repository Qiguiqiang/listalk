#pragma once
// Turns the newest shared phone frame into one output picture: upright, never
// stretched, bars where the shapes differ. Pure code over a mapped buffer, so
// PixelChecks.cpp can test exactly what ships.
#include "../VirtualCamera/FrameChannelCore.h"
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace listalk {

// A picture older than this means the phone stopped: never freeze on it.
constexpr uint64_t kStaleUs = 1500000;

enum class Pixel { Yuy2, Nv12, I420, Bgr24 };

constexpr size_t FrameBytes(Pixel p, int w, int h) {
  switch (p) {
  case Pixel::Yuy2: return size_t(w) * h * 2;
  case Pixel::Bgr24: return size_t((w * 3 + 3) & ~3) * h;
  default: return size_t(w) * h * 3 / 2;
  }
}

// Top-down BGRA picture of the negotiated size.
struct Canvas {
  int w = 0, h = 0;
  std::vector<uint8_t> px;
  void Reset(int width, int height) {
    w = width;
    h = height;
    px.assign(size_t(w) * h * 4, 0);
  }
};

// Draws `src` (tight BGRA, sw x sh) turned clockwise by `rot` into the canvas.
inline void Fit(const uint8_t *src, int sw, int sh, int rot, bool mirrored, Canvas &out) {
  std::fill(out.px.begin(), out.px.end(), uint8_t(0));
  const ptrdiff_t stride = ptrdiff_t(sw) * 4;
  // One step right / down in the upright picture, as a step in the source.
  ptrdiff_t dx, dy;
  const uint8_t *origin;
  switch (rot) {
  case 90: dx = -stride; dy = 4; origin = src + (sh - 1) * stride; break;
  case 180: dx = -4; dy = -stride; origin = src + (sh - 1) * stride + (sw - 1) * 4; break;
  case 270: dx = stride; dy = -4; origin = src + (sw - 1) * 4; break;
  default: dx = 4; dy = stride; origin = src; break;
  }
  const int uw = rot % 180 ? sh : sw, uh = rot % 180 ? sw : sh;
  if (mirrored) {
    origin += (uw - 1) * dx;
    dx = -dx;
  }
  int dw = out.w, dh = int((int64_t(out.w) * uh + uw / 2) / uw);
  if (dh > out.h) {
    dh = out.h;
    dw = int((int64_t(out.h) * uw + uh / 2) / uh);
  }
  dw = std::max(1, dw);
  dh = std::max(1, dh);
  const int left = (out.w - dw) / 2, top = (out.h - dh) / 2;

  // Sample at pixel centres, 8-bit weights; same-size pictures copy exactly.
  struct Tap { ptrdiff_t at, next; int f; };
  auto taps = [](int n, int from, ptrdiff_t step) {
    std::vector<Tap> t(n);
    for (int i = 0; i < n; ++i) {
      int64_t pos = std::max<int64_t>(0, (int64_t(2 * i + 1) * from * 128) / n - 128);
      int p = std::min(int(pos >> 8), from - 1);
      t[i] = {p * step, p + 1 < from ? step : 0, int(pos & 255)};
    }
    return t;
  };
  const auto cols = taps(dw, uw, dx), rows = taps(dh, uh, dy);
  for (int y = 0; y < dh; ++y) {
    const uint8_t *line = origin + rows[y].at;
    const ptrdiff_t down = rows[y].next;
    const int fy = rows[y].f;
    uint8_t *d = out.px.data() + (size_t(top + y) * out.w + left) * 4;
    for (const Tap &c : cols) {
      const uint8_t *p = line + c.at;
      if ((c.f | fy) == 0) {
        d[0] = p[0]; d[1] = p[1]; d[2] = p[2];
      } else {
        for (int k = 0; k < 3; ++k) {
          const int a = p[k] * (256 - c.f) + p[c.next + k] * c.f;
          const int b = p[down + k] * (256 - c.f) + p[down + c.next + k] * c.f;
          d[k] = uint8_t((a * (256 - fy) + b * fy + 32768) >> 16);
        }
      }
      d += 4;
    }
  }
}

// BT.601 limited range, what webcams deliver.
inline uint8_t Y(const uint8_t *p) { return uint8_t(((66 * p[2] + 129 * p[1] + 25 * p[0] + 128) >> 8) + 16); }
inline uint8_t U(int b, int g, int r) { return uint8_t(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128); }
inline uint8_t V(int b, int g, int r) { return uint8_t(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128); }

inline void Convert(const Canvas &c, Pixel kind, uint8_t *out) {
  const int w = c.w, h = c.h;
  const uint8_t *src = c.px.data();
  if (kind == Pixel::Bgr24) { // RGB24 pictures are stored bottom row first
    const size_t stride = size_t((w * 3 + 3) & ~3);
    for (int y = 0; y < h; ++y) {
      const uint8_t *s = src + size_t(y) * w * 4;
      uint8_t *d = out + size_t(h - 1 - y) * stride;
      for (int x = 0; x < w; ++x, s += 4, d += 3) { d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; }
    }
    return;
  }
  if (kind == Pixel::Yuy2) {
    for (int y = 0; y < h; ++y) {
      const uint8_t *s = src + size_t(y) * w * 4;
      uint8_t *d = out + size_t(y) * w * 2;
      for (int x = 0; x < w; x += 2, s += 8, d += 4) {
        const int b = (s[0] + s[4]) / 2, g = (s[1] + s[5]) / 2, r = (s[2] + s[6]) / 2;
        d[0] = Y(s); d[1] = U(b, g, r); d[2] = Y(s + 4); d[3] = V(b, g, r);
      }
    }
    return;
  }
  for (int i = 0, n = w * h; i < n; ++i) out[i] = Y(src + size_t(i) * 4);
  uint8_t *u = out + size_t(w) * h, *v = u + (kind == Pixel::I420 ? size_t(w / 2) * (h / 2) : 1);
  const int step = kind == Pixel::I420 ? 1 : 2;
  for (int y = 0; y < h; y += 2) {
    const uint8_t *s = src + size_t(y) * w * 4, *t = s + size_t(w) * 4;
    for (int x = 0; x < w; x += 2, s += 8, t += 8, u += step, v += step) {
      const int b = (s[0] + s[4] + t[0] + t[4]) / 4, g = (s[1] + s[5] + t[1] + t[5]) / 4,
                r = (s[2] + s[6] + t[2] + t[6]) / 4;
      *u = U(b, g, r);
      *v = V(b, g, r);
    }
  }
}

// Number of the live phone frame, or 0 when nobody is sharing right now.
inline uint64_t LiveFrame(const uint8_t *view, uint64_t nowUs) {
  if (!view || !srvcam::ChannelValid(view)) return 0;
  const auto f = srvcam::ReadFormat(view);
  if (!f.active || !f.latestSeq) return 0;
  const uint64_t at = srvcam::LoadU64(view + srvcam::kOffLatestTimestampUs);
  // `at` may be a moment ahead: the frame can arrive after `nowUs` was taken.
  return (nowUs > at ? nowUs - at : at - nowUs) > kStaleUs ? 0 : f.latestSeq;
}

// Draws the newest frame. False leaves the canvas for the caller's own picture.
inline bool Render(const uint8_t *view, std::vector<uint8_t> &scratch, Canvas &out) {
  const auto f = srvcam::ReadFormat(view);
  const bool turn = f.rotation == 0 || f.rotation == 90 || f.rotation == 180 || f.rotation == 270;
  srvcam::FrameView frame{};
  if (!turn || !srvcam::ReadLatest(view, scratch.data(), scratch.size(), frame)) return false;
  Fit(scratch.data(), int(frame.width), int(frame.height), f.rotation, f.mirrored, out);
  return true;
}

} // namespace listalk
