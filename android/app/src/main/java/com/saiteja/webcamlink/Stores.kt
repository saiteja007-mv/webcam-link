package com.saiteja.webcamlink

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import com.saiteja.webcamlink.proto.Identity
import com.saiteja.webcamlink.proto.PhoneState
import java.security.KeyStore
import java.util.concurrent.CopyOnWriteArrayList
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** The phone's State (§9), shared by the engine, the server and the UI. Observers run on the updating thread. */
class StateStore {
    @Volatile var snapshot = PhoneState()
        private set
    private val observers = CopyOnWriteArrayList<(PhoneState) -> Unit>()

    fun observe(f: (PhoneState) -> Unit) { observers += f }

    fun update(f: (PhoneState) -> PhoneState) {
        val next: PhoneState
        synchronized(this) {
            next = f(snapshot)
            if (next == snapshot) return
            snapshot = next
        }
        observers.forEach { it(next) }
    }
}

data class PairedPc(val id: String, val name: String, val key: ByteArray)

/**
 * The identity key and pair keys, sealed with an AES-256-GCM key that never leaves the Android Keystore.
 * (P-256 ECDH keys can't live in the Keystore below API 31, so the private scalar is wrapped instead.)
 */
class KeyStoreFile(context: Context) {
    private val prefs = context.getSharedPreferences("keys", Context.MODE_PRIVATE)

    val identity: Identity by lazy {
        prefs.getString("identity", null)?.let { s -> runCatching { Identity.fromD(open(s)) }.getOrNull() }
            ?: Identity.create().also { prefs.edit().putString("identity", seal(it.d)).apply() }
    }

    @Synchronized
    fun pairedPcs(): List<PairedPc> = prefs.all.keys.filter { it.startsWith("pc.") }.mapNotNull { pairedPc(it.removePrefix("pc.")) }.sortedBy { it.name }

    @Synchronized
    fun pairedPc(id: String): PairedPc? {
        val v = prefs.getString("pc.$id", null) ?: return null
        val name = v.substringBefore('\n')
        val key = runCatching { open(v.substringAfter('\n')) }.getOrNull() ?: return null
        return PairedPc(id, name, key)
    }

    @Synchronized
    fun save(pc: PairedPc): Boolean = prefs.edit().putString("pc.${pc.id}", pc.name.replace('\n', ' ') + "\n" + seal(pc.key)).commit()

    @Synchronized
    fun forget(id: String) { prefs.edit().remove("pc.$id").apply() }

    private fun wrapKey(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").apply {
            init(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build())
        }.generateKey()
    }

    private fun seal(plain: ByteArray): String {
        val c = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, wrapKey()) }
        return Base64.encodeToString(c.iv + c.doFinal(plain), Base64.NO_WRAP)
    }

    private fun open(s: String): ByteArray {
        val b = Base64.decode(s, Base64.NO_WRAP)
        val c = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.DECRYPT_MODE, wrapKey(), GCMParameterSpec(128, b, 0, 12)) }
        return c.doFinal(b, 12, b.size - 12)
    }

    private companion object {
        const val ALIAS = "webcamlink-wrap"
    }
}
