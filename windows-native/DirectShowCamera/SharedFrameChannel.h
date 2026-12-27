#pragma once
// Shared-memory frame channel between the app (writer) and a camera DLL
// (reader). The DirectShow camera runs inside whichever other app has it open
// and reads what the app has created. The system camera runs in Windows' camera
// service, which creates the memory itself, and the app opens it.
//
// The byte layout below is a protocol: VirtualCameraChannel.cs mirrors these
// exact offsets, and FrameChannelCore.h implements both sides over a raw
// buffer. Change one side, change the other, give the mappings new names (put
// together in Camera.cpp, SystemCamera/Source.cpp and VirtualCameraChannel.cs)
// and raise SystemCamera.Revision.

#include <cstdint>

namespace srvcam {

inline constexpr uint32_t kMagic = 0x43565253u;  // "SRVC" (little-endian)
inline constexpr uint32_t kVersion = 1;
inline constexpr uint32_t kHeaderBytes = 64;
inline constexpr uint32_t kSlotCount = 2;
inline constexpr uint32_t kMaxFrameWidth = 1920;
inline constexpr uint32_t kMaxFrameHeight = 1080;
inline constexpr uint32_t kBytesPerPixel = 4;  // BGRA
inline constexpr uint32_t kMaxFrameBytes =
    kMaxFrameWidth * kMaxFrameHeight * kBytesPerPixel;  // 8,294,400
inline constexpr uint32_t kSlotHeaderBytes = 32;

constexpr uint32_t SlotOffset(uint32_t i) {
    return kHeaderBytes + i * (kSlotHeaderBytes + kMaxFrameBytes);
}
inline constexpr uint32_t kTotalBytes =
    kHeaderBytes + kSlotCount * (kSlotHeaderBytes + kMaxFrameBytes);

// Header field offsets (all little-endian, natural widths).
enum HeaderField : uint32_t {
    kOffMagic = 0,              // u32 kMagic
    kOffVersion = 4,            // u32 kVersion
    kOffHeaderBytes = 8,        // u32 kHeaderBytes
    kOffSlotCount = 12,         // u32 kSlotCount
    kOffFrameWidth = 16,        // u32 source (sensor-raw) width of newest frame
    kOffFrameHeight = 20,       // u32 source height
    kOffStride = 24,            // u32 source stride in bytes
    kOffFps = 28,               // u32 nominal fps from VIDEO_CONFIG
    kOffRotation = 32,          // i32 clockwise degrees to apply: 0/90/180/270
    kOffMirrored = 36,          // u32 0/1: horizontal flip after rotation
    kOffLatestSeq = 40,         // u64 sequence of newest complete frame (0 = none)
    kOffLatestTimestampUs = 48, // u64 writer monotonic µs at publish (diagnostic)
    kOffActive = 56,            // u32 1 while the feeder is publishing
    kOffLookedMs = 60,          // u32 system camera only: GetTickCount() when it last took a picture
};

// Slot field offsets, relative to SlotOffset(i). Pixels follow the slot
// header. A slot is complete iff its seq equals the header's latestSeq
// AND still does after the reader copied it (see FrameChannelCore.h).
enum SlotField : uint32_t {
    kSlotOffSeq = 0,          // u64 frame sequence (written last by the writer)
    kSlotOffTimestampUs = 8,  // u64 writer monotonic µs
    kSlotOffWidth = 16,       // u32
    kSlotOffHeight = 20,      // u32
    kSlotOffStride = 24,      // u32 source stride; pixels may be padded
    kSlotOffReserved = 28,    // u32 zero
    kSlotOffPixels = 32,      // BGRA pixels, stride * height bytes
};

}  // namespace srvcam
