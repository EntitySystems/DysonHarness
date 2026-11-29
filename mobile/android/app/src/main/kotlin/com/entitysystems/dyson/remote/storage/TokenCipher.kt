package com.entitysystems.dyson.remote.storage

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.security.keystore.StrongBoxUnavailableException
import java.security.GeneralSecurityException
import java.security.KeyStore
import java.security.ProviderException
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** Source of the AES key; a software key in JVM tests, the Android Keystore in the app. Null = unavailable. */
fun interface KeySource {
    fun key(): SecretKey?
}

/** Keystore AES-256-GCM key, alias dyson_remote_tokens_v1, StrongBox first with fallback. Created on first use. */
class KeystoreKeySource(private val alias: String = "dyson_remote_tokens_v1") : KeySource {
    override fun key(): SecretKey? = try {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(alias, null) as? SecretKey) ?: generate(strongBox = true) ?: generate(strongBox = false)
    } catch (_: GeneralSecurityException) {
        null
    } catch (_: ProviderException) {
        null
    }

    private fun generate(strongBox: Boolean): SecretKey? = try {
        val spec = KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .setRandomizedEncryptionRequired(true)
            .apply { if (strongBox) setIsStrongBoxBacked(true) }
            .build()
        KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").apply { init(spec) }.generateKey()
    } catch (_: StrongBoxUnavailableException) {
        null
    }
}

/**
 * Encrypts tokens as base64(iv ‖ ciphertext+tag) with AES/GCM and the host id as AAD, so a ciphertext cannot be moved
 * between hosts. Any failure (missing or invalidated key, bad tag, bad input) yields null = "no token", never a crash.
 */
class TokenCipher(private val keys: KeySource) {
    fun encrypt(plain: String, hostId: String): String? = try {
        val key = keys.key() ?: return null
        val c = Cipher.getInstance(TRANSFORMATION).apply { init(Cipher.ENCRYPT_MODE, key); updateAAD(hostId.toByteArray()) }
        Base64.getEncoder().encodeToString(c.iv + c.doFinal(plain.toByteArray()))
    } catch (_: GeneralSecurityException) {
        null
    }

    fun decrypt(stored: String, hostId: String): String? = try {
        val key = keys.key() ?: return null
        val raw = Base64.getDecoder().decode(stored)
        val c = Cipher.getInstance(TRANSFORMATION).apply {
            init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, raw, 0, IV_BYTES))
            updateAAD(hostId.toByteArray())
        }
        String(c.doFinal(raw, IV_BYTES, raw.size - IV_BYTES))
    } catch (_: GeneralSecurityException) {
        null
    } catch (_: IllegalArgumentException) {
        null
    }

    private companion object {
        const val TRANSFORMATION = "AES/GCM/NoPadding"
        const val IV_BYTES = 12
    }
}
