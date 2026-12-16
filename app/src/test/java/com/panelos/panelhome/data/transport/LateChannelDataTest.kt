package com.panelos.panelhome.data.transport

import java.io.OutputStream
import java.io.PipedInputStream
import java.io.PipedOutputStream
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** A reply already on the wire when this side closes a channel must not take the cable session with it. */
class LateChannelDataTest {
    private val host = PipedOutputStream()
    private val sessionId = PlmxSessionId.create()
    private val closed = CountDownLatch(1)
    private var sequence = 0
    private val session = MultiplexedTransportSession(
        physicalInput = PipedInputStream(host, 64 * 1024),
        physicalOutput = OutputStream.nullOutputStream(),
        closePhysical = { host.close() },
        metrics = TransportMetrics(),
        onClosed = { closed.countDown() },
        threadId = { 0 },
    ).also {
        hostSends(LogicalChannel.TRANSPORT, PlmxFrameType.HELLO, PlmxFrame.encodeHello(0b11111, sessionId))
        it.start()
    }

    @After fun tearDown() = session.close()

    @Test
    fun lateDataForAClosedChannelIsDroppedAndTheChannelReopens() {
        session.open(LogicalChannel.CONTROL).close()
        hostSends(LogicalChannel.CONTROL, PlmxFrameType.DATA, "late".toByteArray())
        // Opened by the host: proves the reader went past the late frame.
        hostSends(LogicalChannel.ASSETS, PlmxFrameType.OPEN, ByteArray(0))
        assertFalse(closed.await(300, TimeUnit.MILLISECONDS))
        assertTrue(session.isHealthy)

        val reopened = session.open(LogicalChannel.CONTROL)
        reopened.setReadTimeout(5_000)
        hostSends(LogicalChannel.CONTROL, PlmxFrameType.DATA, "ok".toByteArray())
        val buffer = ByteArray(8)
        assertEquals("ok", String(buffer, 0, reopened.input.read(buffer)))
    }

    @Test
    fun dataForAChannelThatNeverOpenedStillFailsTheSession() {
        hostSends(LogicalChannel.CONTROL, PlmxFrameType.DATA, "x".toByteArray())
        assertTrue(closed.await(5, TimeUnit.SECONDS))
    }

    private fun hostSends(channel: LogicalChannel, type: PlmxFrameType, payload: ByteArray) {
        host.write(PlmxFrame.encodeHeader(channel, type, payload.size, if (channel == LogicalChannel.CONTROL) ++sequence else 1, sessionId.tag) + payload)
        host.flush()
    }
}
