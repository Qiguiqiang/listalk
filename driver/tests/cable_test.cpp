#include "../src/SimpleAudioSample/Source/Inc/MicCableFifo.h"
#include <cassert>
#include <cstdint>
#include <vector>
#include <cstdio>
static void put(MicCableFifo& f, uint16_t a, uint16_t b) {
    unsigned char in[]={ (uint8_t)a,(uint8_t)(a>>8),(uint8_t)b,(uint8_t)(b>>8) };
    f.Write(in,1);
}
static void expect(MicCableFifo& f, uint16_t a, uint16_t b) {
    unsigned char out[8]; f.Read(out,1);
    assert(out[0]==0 && out[1]==0 && out[4]==0 && out[5]==0);
    assert(out[2]==(uint8_t)a && out[3]==(uint8_t)(a>>8));
    assert(out[6]==(uint8_t)b && out[7]==(uint8_t)(b>>8));
}
int main(){
    MicCableFifo f;
    put(f,1,2);expect(f,0,0);
    f.State(true,true);put(f,1,2);f.State(false,true);expect(f,0,0);
    put(f,0x8000,0x7fff);put(f,0xffff,1);expect(f,0x8000,0x7fff);expect(f,0xffff,1);expect(f,0,0);
    for(unsigned i=0;i<10000;i++)put(f,i,65535-i);
    for(unsigned i=10000-2048;i<10000;i++)expect(f,i,65535-i);
    expect(f,0,0);
    put(f,12,34);f.State(false,false);f.State(false,true);expect(f,0,0);
    put(f,12,34);f.State(true,false);f.State(true,true);expect(f,0,0);
    put(f,15,16);f.Protect(true);put(f,17,18);expect(f,0,0);
    f.Protect(false);expect(f,0,0);put(f,19,20);expect(f,19,20);
    puts("PASS: stereo PCM16->32, ordering, underrun, bounded wrap/drop, stop/start, privacy gate");
}
