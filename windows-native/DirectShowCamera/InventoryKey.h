#pragma once
#include <algorithm>
#include <cstdint>
#include <string>
#include <vector>

namespace listalk {
// Sort full instance identifiers; retain each occurrence. Encode lengths first
// so delimiters inside device paths do not collapse two different inventories.
inline std::vector<uint8_t> InventoryKey(std::vector<std::u16string> ids) {
  std::sort(ids.begin(), ids.end());
  std::vector<uint8_t> result;
  auto word = [&](uint32_t v) {
    for (int i = 0; i < 4; ++i)
      result.push_back(static_cast<uint8_t>(v >> (8 * i)));
  };
  word(static_cast<uint32_t>(ids.size()));
  for (const auto &id : ids) {
    word(static_cast<uint32_t>(id.size()));
    for (char16_t c : id) {
      result.push_back(static_cast<uint8_t>(c));
      result.push_back(static_cast<uint8_t>(c >> 8));
    }
  }
  return result;
}
} // namespace listalk
