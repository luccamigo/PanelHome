package com.panelos.panelhome.data.connection

import com.panelos.panelhome.domain.protocol.PanelProtocolException
import java.io.ByteArrayInputStream
import java.io.EOFException
import java.io.InputStream
import java.net.SocketTimeoutException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test

class BoundedUtf8LineReaderTest {
    @Test
    fun normalPartialAndMultipleLinesArePreserved() {
        val reader = BoundedUtf8LineReader(
            ByteArrayInputStream("one\ntwÃ³\nthree\n".toByteArray()),
            maximumBytes = 16,
            bufferSize = 3,
        )

        assertEquals("one", reader.readLine())
        assertEquals("twÃ³", reader.readLine())
        assertEquals("three", reader.readLine())
        assertNull(reader.readLine())
    }

    @Test
    fun exactByteLimitIncludingMultibyteUtf8IsAccepted() {
        val reader = BoundedUtf8LineReader(
            ByteArrayInputStream("\u00e9\u00e9\n".toByteArray()),
            maximumBytes = 4,
            bufferSize = 1,
        )

        assertEquals("\u00e9\u00e9", reader.readLine())
    }

    @Test(expected = PanelProtocolException::class)
    fun limitPlusOneIsRejected() {
        BoundedUtf8LineReader(
            ByteArrayInputStream("12345\n".toByteArray()),
            maximumBytes = 4,
            bufferSize = 2,
        ).readLine()
    }

    @Test(expected = PanelProtocolException::class)
    fun oversizedLineWithoutNewlineIsRejected() {
        BoundedUtf8LineReader(
            ByteArrayInputStream(ByteArray(33)),
            maximumBytes = 32,
            bufferSize = 7,
        ).readLine()
    }

    @Test(expected = PanelProtocolException::class)
    fun invalidUtf8IsRejected() {
        BoundedUtf8LineReader(
            ByteArrayInputStream(byteArrayOf(0xc3.toByte(), 0x28, 0x0a)),
            maximumBytes = 8,
        ).readLine()
    }

    @Test(expected = EOFException::class)
    fun disconnectDuringLineIsTruncation() {
        BoundedUtf8LineReader(
            ByteArrayInputStream("partial".toByteArray()),
            maximumBytes = 32,
        ).readLine()
    }

    @Test
    fun tenThousandSmallMessagesDoNotGrowTheReader() {
        val reader = BoundedUtf8LineReader(
            ByteArrayInputStream(buildString { repeat(10_000) { append("{}\n") } }.toByteArray()),
            maximumBytes = 16,
            bufferSize = 31,
        )

        repeat(10_000) { assertEquals("{}", reader.readLine()) }
        assertNull(reader.readLine())
    }

    /** The tail of a long message arrives alone; repeating it would look like a corrupt message. */
    @Test
    fun aReadTimeoutNeverRepeatsBytesAlreadyDelivered() {
        val chunks = ArrayDeque(listOf("{\"a\":", "1}\n", null, "{}\n"))
        val reader = BoundedUtf8LineReader(object : InputStream() {
            override fun read(): Int = throw UnsupportedOperationException()
            override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                val chunk = (chunks.removeFirst() ?: throw SocketTimeoutException()).toByteArray()
                chunk.copyInto(buffer, offset)
                return chunk.size
            }
        })

        assertEquals("{\"a\":1}", reader.readLine())
        assertThrows(SocketTimeoutException::class.java) { reader.readLine() }
        assertEquals("{}", reader.readLine())
    }
}
