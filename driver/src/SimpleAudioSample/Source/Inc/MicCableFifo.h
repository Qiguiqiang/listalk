// LisTalk: one bounded 48 kHz stereo injection feed. No allocator, floating
// point, OS handles or user pointers. The owner serializes each call.
#pragma once
class MicCableFifo final {
    enum : unsigned { Capacity = 2048, Mask = Capacity - 1 };
    unsigned char pcm[Capacity][4];
    unsigned head = 0, count = 0;
    bool writer = false, reader = false, blocked = false;
public:
    void Clear() { head = count = 0; }
    void State(bool writeSide, bool running) {
        bool& side = writeSide ? writer : reader;
        if (side != running) { side = running; Clear(); }
    }
    void Protect(bool value) { if (blocked != value) { blocked = value; Clear(); } }
    void Write(const unsigned char* src, unsigned frames) {
        if (!writer || !reader || blocked) return;
        while (frames--) {
            if (count == Capacity) { head = (head + 1) & Mask; --count; }
            auto* out = pcm[(head + count++) & Mask];
            for (unsigned j=0; j<4; ++j) out[j] = *src++;
        }
    }
    // Capture hardware format: 32-bit signed PCM, stereo. Preserve amplitude
    // exactly: a PCM16 sample occupies the high two bytes; no normalization.
    void Read(unsigned char* dst, unsigned frames) {
        while (frames--) {
            for (unsigned ch=0; ch<2; ++ch) {
                *dst++ = 0; *dst++ = 0;
                *dst++ = count ? pcm[head][2*ch] : 0;
                *dst++ = count ? pcm[head][2*ch+1] : 0;
            }
            if (count) { head = (head + 1) & Mask; --count; }
        }
    }
};
