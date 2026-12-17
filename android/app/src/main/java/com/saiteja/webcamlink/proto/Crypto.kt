package com.saiteja.webcamlink.proto

import java.math.BigInteger
import java.nio.ByteBuffer
import java.security.AlgorithmParameters
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.interfaces.ECPrivateKey
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECParameterSpec
import java.security.spec.ECPoint
import java.security.spec.ECPrivateKeySpec
import java.security.spec.ECPublicKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** A device's P-256 key-agreement key (§4). [d] is the 32-byte private scalar. */
class Identity private constructor(val d: ByteArray, private val priv: ECPrivateKey, val publicX963: ByteArray) {
    val id: String = deviceId(publicX963)

    /** Raw ECDH shared secret Z (32-byte x-coordinate). */
    fun agree(peerX963: ByteArray): ByteArray {
        val ka = KeyAgreement.getInstance("ECDH")
        ka.init(priv)
        ka.doPhase(publicKey(peerX963), true)
        return ka.generateSecret()
    }

    companion object {
        private val params: ECParameterSpec by lazy {
            AlgorithmParameters.getInstance("EC").apply { init(ECGenParameterSpec("secp256r1")) }
                .getParameterSpec(ECParameterSpec::class.java)
        }

        fun create(): Identity {
            val kp = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
            return fromD(fixed32((kp.private as ECPrivateKey).s))
        }

        fun fromD(d: ByteArray): Identity {
            require(d.size == 32) { "private key must be 32 bytes" }
            val kf = KeyFactory.getInstance("EC")
            val s = BigInteger(1, d)
            val priv = kf.generatePrivate(ECPrivateKeySpec(s, params)) as ECPrivateKey
            return Identity(d.copyOf(), priv, x963(multiplyG(s)))
        }

        /** Lowercase hex of the first 8 bytes of SHA-256(public key). */
        fun deviceId(publicX963: ByteArray): String = sha256(publicX963).copyOf(8).hex()

        fun publicKey(x963: ByteArray): ECPublicKey {
            if (x963.size != 65 || x963[0].toInt() != 4) throw ProtocolException("bad public key")
            val x = BigInteger(1, x963.copyOfRange(1, 33))
            val y = BigInteger(1, x963.copyOfRange(33, 65))
            return KeyFactory.getInstance("EC").generatePublic(ECPublicKeySpec(ECPoint(x, y), params)) as ECPublicKey
        }

        private fun x963(p: ECPoint): ByteArray = byteArrayOf(4) + fixed32(p.affineX) + fixed32(p.affineY)

        private fun fixed32(v: BigInteger): ByteArray {
            val b = v.toByteArray()
            return when {
                b.size == 32 -> b
                b.size > 32 -> b.copyOfRange(b.size - 32, b.size)
                else -> ByteArray(32 - b.size) + b
            }
        }

        // The JCA has no "public key from private scalar", so compute d·G (affine, double-and-add). Runs once per start.
        private fun multiplyG(k: BigInteger): ECPoint {
            val p = (params.curve.field as java.security.spec.ECFieldFp).p
            val a = params.curve.a
            fun add(q: ECPoint, r: ECPoint): ECPoint {
                if (q == ECPoint.POINT_INFINITY) return r
                if (r == ECPoint.POINT_INFINITY) return q
                val l = if (q.affineX == r.affineX) {
                    if ((q.affineY + r.affineY).mod(p) == BigInteger.ZERO) return ECPoint.POINT_INFINITY
                    (q.affineX.pow(2).multiply(BigInteger.valueOf(3)) + a) * (q.affineY.shiftLeft(1)).modInverse(p)
                } else {
                    (r.affineY - q.affineY) * (r.affineX - q.affineX).modInverse(p)
                }.mod(p)
                val x = (l.pow(2) - q.affineX - r.affineX).mod(p)
                return ECPoint(x, (l * (q.affineX - x) - q.affineY).mod(p))
            }
            var result = ECPoint.POINT_INFINITY
            var addend = params.generator
            for (i in 0 until k.bitLength()) {
                if (k.testBit(i)) result = add(result, addend)
                addend = add(addend, addend)
            }
            return result
        }
    }
}

object Pairing {
    /** (u32 BE of SHA-256(phonePub ‖ pcPub)[0..4]) mod 1 000 000, zero-padded to 6 digits. */
    fun code(phonePub: ByteArray, pcPub: ByteArray): String {
        val v = ByteBuffer.wrap(sha256(phonePub + pcPub), 0, 4).int.toLong() and 0xFFFFFFFFL
        return "%06d".format(v % 1_000_000)
    }

    /** HKDF-SHA256(ikm = Z, salt = "iphonecam-pair-v1", info = phonePub ‖ pcPub, 32 bytes). */
    fun pairKey(z: ByteArray, phonePub: ByteArray, pcPub: ByteArray): ByteArray =
        hkdf(z, "iphonecam-pair-v1".toByteArray(), phonePub + pcPub)
}

/** RFC 5869 HKDF-SHA256, 32-byte output (one block). */
fun hkdf(ikm: ByteArray, salt: ByteArray, info: ByteArray): ByteArray {
    val prk = hmac(salt, ikm)
    return hmac(prk, info + byteArrayOf(1))
}

private fun hmac(key: ByteArray, data: ByteArray): ByteArray =
    Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(key, "HmacSHA256")) }.doFinal(data)

fun sha256(b: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(b)

/** Per-session AES-256-GCM framing (§2, §4). Seal and send in the same serial order. */
class SessionCrypto(pairKey: ByteArray, nonceC: ByteArray, nonceP: ByteArray, isPc: Boolean) {
    private val sendKey: SecretKeySpec
    private val recvKey: SecretKeySpec
    private var sendCounter = 0L
    private var recvCounter = 0L

    init {
        val (c2p, p2c) = deriveKeys(pairKey, nonceC, nonceP)
        sendKey = SecretKeySpec(if (isPc) c2p else p2c, "AES")
        recvKey = SecretKeySpec(if (isPc) p2c else c2p, "AES")
    }

    /** Whole frame including its length header. */
    @Synchronized
    fun seal(type: Int, payload: ByteArray, offset: Int = 0, len: Int = payload.size): ByteArray {
        val n = 1 + len + 16
        if (n > Wire.MAX_FRAME) throw ProtocolException("payload too large")
        val out = ByteArray(4 + n)
        ByteBuffer.wrap(out).putInt(n).put(type.toByte()).put(payload, offset, len)
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, sendKey, GCMParameterSpec(128, nonce(sendCounter)))
        c.updateAAD(out, 0, 4)
        // In place: plaintext at out[4..4+1+len] becomes ciphertext ‖ tag.
        c.doFinal(out, 4, 1 + len, out, 4)
        sendCounter++
        return out
    }

    /** Opens a frame body (the bytes after the length header). Only the exact next counter opens. */
    @Synchronized
    fun open(body: ByteArray): Pair<Int, ByteArray> {
        if (body.size < 17) throw ProtocolException("encrypted frame too short")
        val plain = try {
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.DECRYPT_MODE, recvKey, GCMParameterSpec(128, nonce(recvCounter)))
            c.updateAAD(ByteBuffer.allocate(4).putInt(body.size).array())
            c.doFinal(body)
        } catch (e: java.security.GeneralSecurityException) {
            throw ProtocolException("frame did not open")
        }
        recvCounter++
        return (plain[0].toInt() and 0xFF) to plain.copyOfRange(1, plain.size)
    }

    companion object {
        fun deriveKeys(pairKey: ByteArray, nonceC: ByteArray, nonceP: ByteArray): Pair<ByteArray, ByteArray> {
            val salt = nonceC + nonceP
            return hkdf(pairKey, salt, "c2p".toByteArray()) to hkdf(pairKey, salt, "p2c".toByteArray())
        }

        /** 4 zero bytes ‖ u64 BE counter. */
        private fun nonce(counter: Long): ByteArray = ByteBuffer.allocate(12).putInt(0).putLong(counter).array()
    }
}
