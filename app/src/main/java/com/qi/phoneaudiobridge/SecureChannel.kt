package com.qi.phoneaudiobridge

import java.math.BigInteger
import java.nio.ByteBuffer
import java.security.AlgorithmParameters
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.interfaces.ECPublicKey
import java.security.spec.ECFieldFp
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECParameterSpec
import java.security.spec.ECPoint
import java.security.spec.ECPublicKeySpec
import java.util.BitSet
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * The phone's end of an encrypted session, see PROTOCOL.md "Secure channel".
 * The phone commits to its key before it sees the PC's: whoever sits in between
 * has one blind guess at the verify code instead of as many as it can compute.
 */
class SecureChannel {
    private val random = SecureRandom()
    /** Names the session in every packet header. */
    val sid: Int = random.nextInt()
    val createdMs: Long = System.nanoTime() / 1_000_000L
    /** Greetings sent since the PC was last heard on this channel. */
    @Volatile var unanswered = 0
    @Volatile var ready = false
        private set

    private val keys = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1"), random) }.generateKeyPair()
    private val nonce = ByteArray(32).also { random.nextBytes(it) }
    private val point = encode((keys.public as ECPublicKey).w)
    private val commit = sha256(COMMIT, nonce, point)
    private var transcript = ByteArray(0)
    private var sendKey: SecretKeySpec? = null
    private var receiveKey: SecretKeySpec? = null
    private var sent = 0L
    private var newest = 0L
    private val seen = BitSet(WINDOW)
    private val sealer = Cipher.getInstance("AES/GCM/NoPadding")
    private val opener = Cipher.getInstance("AES/GCM/NoPadding")

    /** Six digits both screens show; worked out on each side, never sent. */
    var verifyCode = ""; private set
    /** What the two devices remember of each other; never sent either. */
    var pairKey = ""; private set

    /** As long as the answer to it, so that a forged sender address gains nothing. */
    fun first(): ByteArray = Protocol.pack(Protocol.TYPE_KX1, 0, sid, 0L, commit.copyOf(KX2_SIZE))

    @Synchronized fun onSecond(payload: ByteArray): Boolean {
        if (ready || payload.size != KX2_SIZE) return false
        return try {
            val theirNonce = payload.copyOfRange(0, 32)
            val theirPoint = payload.copyOfRange(32, KX2_SIZE)
            val agreement = KeyAgreement.getInstance("ECDH")
            agreement.init(keys.private)
            agreement.doPhase(decode(theirPoint), true)
            transcript = sha256(CONTEXT, ByteBuffer.allocate(4).putInt(sid).array(), commit, theirNonce, theirPoint, nonce, point)
            val root = hmac(transcript, agreement.generateSecret())
            fun derive(label: String) = hmac(root, label.toByteArray(Charsets.US_ASCII) + 1.toByte())
            sendKey = SecretKeySpec(derive("phone to pc"), "AES")
            receiveKey = SecretKeySpec(derive("pc to phone"), "AES")
            pairKey = hex(derive("pair key"))
            val code = BigInteger(1, derive("verify code").copyOf(8)).mod(BigInteger.valueOf(900000)).toInt()
            verifyCode = (code + 100000).toString()
            ready = true
            true
        } catch (_: Exception) { false }
    }

    /** Opens the commitment and carries the first sealed packet along. */
    fun third(packet: ByteArray): ByteArray =
        Protocol.pack(Protocol.TYPE_KX3, 0, sid, 0L, nonce + point + seal(packet))

    @Synchronized fun seal(packet: ByteArray): ByteArray {
        val header = Protocol.pack(Protocol.TYPE_SEALED, 0, sid, ++sent, ByteArray(0))
        sealer.init(Cipher.ENCRYPT_MODE, sendKey, GCMParameterSpec(128, iv(sent)))
        sealer.updateAAD(header)
        return header + sealer.doFinal(packet)
    }

    /** The packet inside, or null when it is forged, damaged or was here before. */
    @Synchronized fun open(datagram: ByteArray, length: Int): ByteArray? {
        val key = receiveKey ?: return null
        if (length < Protocol.HEADER_SIZE + 16) return null
        val count = ByteBuffer.wrap(datagram, 8, 8).long
        if (count <= 0 || count <= newest - WINDOW) return null
        val slot = (count % WINDOW).toInt()
        if (count <= newest && seen[slot]) return null
        val inside = try {
            opener.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, iv(count)))
            opener.updateAAD(datagram, 0, Protocol.HEADER_SIZE)
            opener.doFinal(datagram, Protocol.HEADER_SIZE, length - Protocol.HEADER_SIZE)
        } catch (_: Exception) { return null }
        if (count > newest) {
            if (count - newest >= WINDOW) seen.clear()
            else for (c in newest + 1 until count) seen.clear((c % WINDOW).toInt())
            newest = count
        }
        seen.set(slot)
        unanswered = 0
        return inside
    }

    /** Shows knowledge of [key] in this very session; worthless in any other. */
    fun prove(key: String, side: String): String =
        hex(hmac(key.toByteArray(Charsets.UTF_8), "LisTalkCam $side ".toByteArray(Charsets.US_ASCII) + transcript))

    fun proven(key: String, side: String, given: String): Boolean = ready && key.isNotEmpty() &&
        MessageDigest.isEqual(prove(key, side).toByteArray(Charsets.US_ASCII), given.toByteArray(Charsets.UTF_8))

    companion object {
        const val KX2_SIZE = 97
        const val WINDOW = 4096
        private val COMMIT = "LisTalkCam commit".toByteArray(Charsets.US_ASCII)
        private val CONTEXT = "LisTalkCam channel 1".toByteArray(Charsets.US_ASCII)
        private val curve: ECParameterSpec = AlgorithmParameters.getInstance("EC")
            .apply { init(ECGenParameterSpec("secp256r1")) }.getParameterSpec(ECParameterSpec::class.java)

        private fun iv(count: Long): ByteArray = ByteBuffer.allocate(12).putInt(0).putLong(count).array()
        private fun sha256(vararg parts: ByteArray): ByteArray =
            MessageDigest.getInstance("SHA-256").apply { parts.forEach { update(it) } }.digest()
        private fun hmac(key: ByteArray, data: ByteArray): ByteArray =
            Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(key, "HmacSHA256")) }.doFinal(data)
        private fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }

        private fun fixed(n: BigInteger): ByteArray {
            val raw = n.toByteArray(); val out = ByteArray(32)
            val take = minOf(raw.size, 32)
            System.arraycopy(raw, raw.size - take, out, 32 - take, take)
            return out
        }
        private fun encode(p: ECPoint): ByteArray = byteArrayOf(4) + fixed(p.affineX) + fixed(p.affineY)
        private fun decode(b: ByteArray): java.security.PublicKey {
            require(b.size == 65 && b[0] == 4.toByte())
            val x = BigInteger(1, b.copyOfRange(1, 33)); val y = BigInteger(1, b.copyOfRange(33, 65))
            // A point off the curve would leak the private key; not every provider checks.
            val p = (curve.curve.field as ECFieldFp).p
            require(x < p && y < p && y.multiply(y).mod(p) ==
                x.multiply(x).add(curve.curve.a).multiply(x).add(curve.curve.b).mod(p))
            return KeyFactory.getInstance("EC").generatePublic(ECPublicKeySpec(ECPoint(x, y), curve))
        }
    }
}
