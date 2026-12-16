package com.panelos.panelhome.domain.protocol

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class AiUsageProtocolJsonTest {
    private val state = AiUsageStateMessage(
        listOf(
            AiUsageToolState(AiUsageTool.CODEX, AiUsageStatus.READY, 1, 1_797_433_200L,
                listOf(AiUsageWindow(300, 19, 1_797_444_000L, false), AiUsageWindow(10_080, 62, 4_000_000_000L, true))),
            AiUsageToolState(AiUsageTool.CLAUDE, AiUsageStatus.OFF),
        ),
    )

    private fun json() = JSONObject(PanelProtocolJson.encode(state))
    private fun decode(json: JSONObject) = PanelProtocolJson.decode(json.toString())
    private fun tool(json: JSONObject, index: Int = 0) = json.getJSONArray("tools").getJSONObject(index)
    private fun window(json: JSONObject) = tool(json).getJSONArray("windows").getJSONObject(0)

    /** Rejected means dropped: the session survives a bad usage message. */
    private fun assertRejected(change: (JSONObject) -> Unit) {
        assertThrows(PanelMessageRejectedException::class.java) { decode(json().also(change)) }
    }

    @Test
    fun theStateSurvivesARoundTrip() {
        assertTrue(PanelProtocol.FEATURE_AI_USAGE in PanelProtocol.CLIENT_FEATURES)
        assertEquals(state, decode(json()))
    }

    @Test
    fun aToolFromANewerPcIsLeftOut() {
        val json = json().also { tool(it, 1).put("id", "other").put("status", "?") }
        assertEquals(AiUsageStateMessage(state.tools.take(1)), decode(json))
    }

    @Test
    fun badContentIsRejected() {
        assertRejected { tool(it).put("id", 1) }
        assertRejected { tool(it, 1).put("id", "codex") }
        assertRejected { tool(it).put("status", "?") }
        assertRejected { tool(it).put("activeSessions", 100) }
        assertRejected { tool(it).remove("readAt") }
        assertRejected { tool(it).put("windows", org.json.JSONArray()) }
        assertRejected { json -> repeat(3) { tool(json).getJSONArray("windows").put(window(json)) } }
        assertRejected { window(it).put("usedPercent", 101) }
        assertRejected { window(it).put("usedPercent", 10.5) }
        assertRejected { window(it).put("minutes", 0) }
        assertRejected { window(it).put("resetsAt", 0) }
        assertRejected { window(it).put("resetsAt", 253_402_300_800L) }
        assertRejected { window(it).put("renewed", "true") }
        assertRejected { json -> repeat(7) { json.getJSONArray("tools").put(tool(json)) } }
        assertRejected { it.remove("tools") }
    }
}
