#include "InventoryKey.h"
#include <cstdio>
#include <stdexcept>
int main() {
  using listalk::InventoryKey;
  auto check = [](bool good, const char *message) {
    if (!good)
      throw std::runtime_error(message);
    printf("PASS %s\n", message);
  };
  check(InventoryKey({u"camera-A", u"camera-B"}) ==
            InventoryKey({u"camera-B", u"camera-A"}),
        "enumeration order is irrelevant");
  check(InventoryKey({u"VID-1/instance1", u"VID-1/instance2"}) !=
            InventoryKey({u"VID-1/instance1", u"VID-1/instance3"}),
        "equal device count with changed instance is rejected");
  check(InventoryKey({u"a", u"a"}) != InventoryKey({u"a"}),
        "duplicate multiplicity and removal are not masked");
  check(InventoryKey({u"a", u"bc"}) != InventoryKey({u"ab", u"c"}),
        "identity boundaries preserved");
  check(InventoryKey({}) != InventoryKey({u"unexpected"}),
        "empty baseline rejects extra other devices");
}
