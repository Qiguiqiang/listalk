package com.qi.phoneaudiobridge
import java.io.File
import java.io.DataOutputStream

/** Generate the same JPEG fragments used by AudioEngine; insert request envelope when sent. */
fun main(args: Array<String>) {
    val jpeg=File(args[0]).readBytes()
    DataOutputStream(File(args[1]).outputStream()).use { dst ->
        repeat(3){id ->
            val chunks=VideoPackets.splitPayloads(id,jpeg,true,VideoPackets.CODEC_JPEG,32)
            check(chunks.size>2 && chunks.all { it.size+32+Protocol.HEADER_SIZE<=1200 })
            dst.writeInt(chunks.size); chunks.forEach {dst.writeInt(it.size);dst.write(it)}
        }
    }
}
