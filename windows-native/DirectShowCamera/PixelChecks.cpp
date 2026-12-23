#include "BgrOutput.h"
#include <algorithm>
#include <cstdio>
#include <stdexcept>
#include <vector>
// Fixture covers the exact renderer used by the DLL, no real camera/COM
// required.
int main() {
  using namespace listalk;
  std::vector<uint8_t> ch(srvcam::kTotalBytes), raw(srvcam::kMaxFrameBytes),
      out(outputBytes);
  srvcam::WriterInit(ch.data());
  constexpr uint64_t ts = 90000000;
  auto test = [&](bool p, const char *m) {
    if (!p)
      throw std::logic_error(m);
    printf("PASS %s\n", m);
  };
  auto black = [&]() {
    return std::all_of(out.begin(), out.end(),
                       [](uint8_t v) { return v == 0; });
  };
  auto at = [&](int x, int y, int c) {
    return out[((height - y - 1) * width + x) * 3 + c];
  };
  auto draw = [&](uint64_t t) {
    return Render(ch.data(), raw.data(), raw.size(), out.data(), t);
  };
  test(!draw(ts) && black(), "no source: black");
  const uint8_t color[] = {0, 0, 255, 255, 0, 255, 0, 255};
  srvcam::WriterPublish(ch.data(), color, 2, 1, 8, 12, 0, false, ts);
  test(draw(ts) && at(0, 240, 2) == 255 && at(639, 240, 1) == 255 &&
           at(0, 0, 2) == 0,
       "RGB24 color, aspect fit and bottom-up stride");
  srvcam::WriterPublish(ch.data(), color, 2, 1, 8, 12, 90, false, ts);
  test(draw(ts) && at(320, 0, 2) == 255 && at(320, 479, 1) == 255 &&
           at(0, 240, 1) == 0,
       "90 degree portrait orientation and side bars");
  srvcam::WriterPublish(ch.data(), color, 2, 1, 8, 12, 0, true, ts);
  test(draw(ts) && at(0, 240, 1) == 255 && at(639, 240, 2) == 255,
       "front mirror after rotation");
  test(!draw(ts + 1500001) && black(),
       "stale publisher never freezes old pixels");
  srvcam::StoreU32(ch.data() + srvcam::kOffActive, 0);
  test(!draw(ts) && black(), "revoked publisher immediately black");
}
