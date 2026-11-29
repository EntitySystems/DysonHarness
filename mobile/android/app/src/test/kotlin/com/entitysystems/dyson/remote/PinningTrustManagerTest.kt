package com.entitysystems.dyson.remote

import com.entitysystems.dyson.remote.net.CaptureTrustManager
import com.entitysystems.dyson.remote.net.PinMismatchException
import com.entitysystems.dyson.remote.net.PinnedHostnameVerifier
import com.entitysystems.dyson.remote.net.PinningTrustManager
import com.entitysystems.dyson.remote.net.sha256Hex
import java.security.cert.CertificateException
import okhttp3.tls.HeldCertificate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test

class PinningTrustManagerTest {
    private val cert = HeldCertificate.Builder().commonName("a").ecdsa256().build().certificate
    private val other = HeldCertificate.Builder().commonName("b").ecdsa256().build().certificate
    private val pin = sha256Hex(cert.encoded)

    @Test
    fun acceptsLowerAndUpperCasePin() {
        PinningTrustManager(pin).checkServerTrusted(arrayOf(cert), "ECDSA")
        PinningTrustManager(pin.uppercase()).checkServerTrusted(arrayOf(cert), "ECDSA")
    }

    @Test
    fun rejectsAnotherCertificate() {
        try {
            PinningTrustManager(pin).checkServerTrusted(arrayOf(other), "ECDSA")
            fail("expected a pin mismatch")
        } catch (e: CertificateException) {
            assertTrue(e is PinMismatchException)
        }
    }

    @Test
    fun onlyTheLeafCountsAndAnEmptyChainIsRejected() {
        PinningTrustManager(pin).checkServerTrusted(arrayOf(cert, other), "ECDSA")
        try {
            PinningTrustManager(pin).checkServerTrusted(arrayOf(other, cert), "ECDSA")
            fail("a pinned certificate further down the chain must not count")
        } catch (_: CertificateException) {
        }
        try {
            PinningTrustManager(pin).checkServerTrusted(emptyArray(), "ECDSA")
            fail("empty chain")
        } catch (_: CertificateException) {
        }
    }

    @Test
    fun captureRecordsTheLeafHashAndHostnameVerifierAcceptsAnyName() {
        val capture = CaptureTrustManager()
        assertNull(capture.leafHash)
        capture.checkServerTrusted(arrayOf(cert), "ECDSA")
        assertEquals(pin, capture.leafHash)
        assertTrue(PinnedHostnameVerifier.verify("192.168.1.10", null))
    }
}
