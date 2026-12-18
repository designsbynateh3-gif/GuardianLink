package com.guardianlink.parent

import android.util.Base64
import java.security.MessageDigest
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * End-to-end encryption for remote (relay) traffic — the Android mirror of the computer's
 * RelayCrypto. Both sides derive the same AES-GCM key from the relay secret shared at pairing, so
 * the relay server can only ever see ciphertext plus a blind computerId routing label and can
 * never read the messages it forwards. A fresh random 12-byte nonce is used per message.
 */
object Crypto {
    private const val GCM_TAG_BITS = 128
    private const val NONCE_SIZE = 12

    private fun deriveKey(secret: String): SecretKeySpec {
        val sha = MessageDigest.getInstance("SHA-256")
        return SecretKeySpec(sha.digest(secret.toByteArray(Charsets.UTF_8)), "AES")
    }

    /** Encrypts a UTF-8 string to base64 of (nonce || ciphertext || tag). */
    fun encrypt(secret: String, plaintext: String): String =
        encryptBytes(secret, plaintext.toByteArray(Charsets.UTF_8))

    /** Decrypts base64 of (nonce || ciphertext || tag) back to a UTF-8 string. */
    fun decrypt(secret: String, encoded: String): String =
        String(decryptBytes(secret, encoded), Charsets.UTF_8)

    /** Encrypts raw bytes (e.g. an audio/video stream chunk) to base64 of (nonce || ciphertext || tag). */
    fun encryptBytes(secret: String, data: ByteArray): String {
        val key = deriveKey(secret)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        val nonce = ByteArray(NONCE_SIZE).also { java.security.SecureRandom().nextBytes(it) }
        cipher.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(GCM_TAG_BITS, nonce))
        val ct = cipher.doFinal(data)
        val out = ByteArray(nonce.size + ct.size)
        System.arraycopy(nonce, 0, out, 0, nonce.size)
        System.arraycopy(ct, 0, out, nonce.size, ct.size)
        return Base64.encodeToString(out, Base64.NO_WRAP)
    }

    /** Decrypts base64 of (nonce || ciphertext || tag) back to raw bytes. */
    fun decryptBytes(secret: String, encoded: String): ByteArray {
        val key = deriveKey(secret)
        val all = Base64.decode(encoded, Base64.NO_WRAP)
        val nonce = all.copyOfRange(0, NONCE_SIZE)
        val ct = all.copyOfRange(NONCE_SIZE, all.size)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(GCM_TAG_BITS, nonce))
        return cipher.doFinal(ct)
    }
}
