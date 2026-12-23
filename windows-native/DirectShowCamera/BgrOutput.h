#pragma once
#include "../VirtualCamera/FrameChannelCore.h"
#include <algorithm>

namespace listalk {
constexpr int width = 640, height = 480, outputBytes = width * height * 3;
// Fixed negotiated DirectShow RGB24 = BGR bytes, positive BITMAPINFO height
// = bottom-up. Letterbox, never stretch; black on no source, revocation or a
// stalled publisher. No reuse of a last good picture after consent stops.
inline bool Render(const uint8_t *view, uint8_t *scratch, size_t capacity,
                   uint8_t *dst, uint64_t nowUs) {
  std::fill_n(dst, outputBytes, 0);
  if (!view || !srvcam::ChannelValid(view))
    return false;
  auto fmt = srvcam::ReadFormat(view);
  srvcam::FrameView frame{};
  if (!fmt.active || !srvcam::ReadLatest(view, scratch, capacity, frame) ||
      !srvcam::ReadFormat(view).active)
    return false;
  if (nowUs < frame.timestampUs || nowUs - frame.timestampUs > 1500000)
    return false;
  int w = static_cast<int>(frame.width), h = static_cast<int>(frame.height),
      rot = fmt.rotation;
  if (!w || !h || (rot != 0 && rot != 90 && rot != 180 && rot != 270))
    return false;
  int rw = rot == 90 || rot == 270 ? h : w,
      rh = rot == 90 || rot == 270 ? w : h;
  int dw = width, dh = std::max(1, width * rh / rw);
  if (dh > height) {
    dh = height;
    dw = std::max(1, height * rw / rh);
  }
  for (int y = 0; y < dh; ++y) {
    auto line =
        dst +
        ((height - 1 - ((height - dh) / 2 + y)) * width + (width - dw) / 2) * 3;
    for (int x = 0; x < dw; ++x) {
      int rx = x * rw / dw, ry = y * rh / dh;
      if (fmt.mirrored)
        rx = rw - 1 - rx;
      int sx = rx, sy = ry;
      switch (rot) {
      case 90:
        sx = ry;
        sy = h - 1 - rx;
        break;
      case 180:
        sx = w - 1 - rx;
        sy = h - 1 - ry;
        break;
      case 270:
        sx = w - 1 - ry;
        sy = rx;
        break;
      }
      auto px = scratch + (size_t(sy) * w + sx) * 4;
      *line++ = px[0];
      *line++ = px[1];
      *line++ = px[2];
    }
  }
  return true;
}
} // namespace listalk
