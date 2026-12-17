package com.panelos.panelhome.domain.protocol

import com.panelos.panelhome.domain.model.DesktopSize
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class DesktopModeProtocolJsonTest {
    @Test fun `hello carries the screen size and stays as before without it`() {
        assertTrue(PanelProtocol.FEATURE_DESKTOP_MODE in HelloMessage().features)
        val hello = HelloMessage(displayWidth = 1920, displayHeight = 1200)
        assertEquals(hello, PanelProtocolJson.decode(PanelProtocolJson.encode(hello)))
        assertFalse("display" in PanelProtocolJson.encode(HelloMessage()))
    }

    @Test fun `size in use is read and a missing or absurd one is dropped`() {
        fun size(extra: String) =
            (PanelProtocolJson.decode("""{"type":"desktop_state","state":"running"$extra}""") as DesktopStateMessage).size
        assertEquals(DesktopSize(1280, 800, true), size(""","width":1280,"height":800,"sizeFallback":true"""))
        assertNull(size(""))
        assertNull(size(""","width":-1,"height":800"""))
        assertNull(size(""","width":"x","height":800"""))
        assertNull(size(""","width":99999,"height":800"""))
    }
}
