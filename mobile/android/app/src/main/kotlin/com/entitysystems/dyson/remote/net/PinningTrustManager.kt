package com.entitysystems.dyson.remote.net

import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.HostnameVerifier
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocketFactory
import javax.net.ssl.X509TrustManager

/** Lowercase hex SHA-256 of a certificate's DER (the pin format, C2). */
fun sha256Hex(der: ByteArray): String =
    MessageDigest.getInstance("SHA-256").digest(der).joinToString("") { "%02x".format(it) }

/** Thrown by [PinningTrustManager]; ApiResult mapping looks for it in the cause chain to report PinMismatch. */
class PinMismatchException(message: String) : CertificateException(message)

/**
 * Trusts exactly one leaf certificate: SHA-256(chain[0].encoded) must equal [pin] (case-insensitive, constant time).
 * The chain, CA and validity dates are ignored; the pin is the trust (C2).
 */
class PinningTrustManager(pin: String) : X509TrustManager {
    private val expected = pin.lowercase().toByteArray(Charsets.US_ASCII)

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val leaf = chain?.firstOrNull() ?: throw PinMismatchException("empty certificate chain")
        val actual = sha256Hex(leaf.encoded).toByteArray(Charsets.US_ASCII)
        if (!MessageDigest.isEqual(actual, expected)) throw PinMismatchException("certificate pin mismatch")
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) =
        throw CertificateException("client certificates are not supported")

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}

/** Trusts anything but records the presented leaf hash; only for the manual /info probe before the user confirms it. */
class CaptureTrustManager : X509TrustManager {
    @Volatile
    var leafHash: String? = null
        private set

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        leafHash = chain?.firstOrNull()?.let { sha256Hex(it.encoded) }
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}

/** LAN IPs change and certificates cannot list them; the pin already identified the server. */
object PinnedHostnameVerifier : HostnameVerifier {
    override fun verify(hostname: String?, session: javax.net.ssl.SSLSession?): Boolean = true
}

internal fun socketFactory(tm: X509TrustManager): SSLSocketFactory =
    SSLContext.getInstance("TLS").apply { init(null, arrayOf(tm), SecureRandom()) }.socketFactory
