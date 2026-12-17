package com.panelos.panelhome.domain.protocol

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class HomelabProtocolJsonTest {
    private val state = HomelabStateMessage(
        HomelabServer(HomelabServerStatus.READY, 1_797_433_200L, 1, 3,
            listOf(HomelabContainer("backup", HomelabContainerState.PROBLEM), HomelabContainer("caddy", HomelabContainerState.RUNNING)),
            listOf(HomelabAlert("backup is unhealthy", HomelabSeverity.CRITICAL))),
        listOf(HomelabCi("owner/app", HomelabCiStatus.PASSED, "main", 1_797_433_000L), HomelabCi("owner/x", HomelabCiStatus.UNAVAILABLE)),
    )

    private fun json(message: HomelabStateMessage = state) = JSONObject(PanelProtocolJson.encode(message))
    private fun decode(json: JSONObject) = PanelProtocolJson.decode(json.toString())
    private fun server(json: JSONObject) = json.getJSONObject("server")
    private fun first(json: JSONObject, key: String) = json.getJSONArray(key).getJSONObject(0)

    /** Rejected means dropped: the session survives a bad message. */
    private fun assertRejected(change: (JSONObject) -> Unit) {
        assertThrows(PanelMessageRejectedException::class.java) { decode(json().also(change)) }
    }

    @Test
    fun theStateSurvivesARoundTrip() {
        assertTrue(PanelProtocol.FEATURE_HOMELAB in PanelProtocol.CLIENT_FEATURES)
        assertEquals(state, decode(json()))
        HomelabServerStatus.entries.filter { it != HomelabServerStatus.READY }.forEach {
            val other = HomelabStateMessage(HomelabServer(it))
            assertEquals(other, decode(json(other)))
        }
    }

    @Test
    fun alertsNotReadAreNotTheSameAsNoAlerts() {
        val unknown = state.copy(server = state.server.copy(alerts = null))
        assertEquals(unknown, decode(json(unknown)))
        val none = state.copy(server = state.server.copy(alerts = emptyList()))
        assertEquals(none, decode(json(none)))
    }

    @Test
    fun badContentIsRejected() {
        assertRejected { it.remove("server") }
        assertRejected { it.remove("ci") }
        assertRejected { server(it).put("status", "?") }
        assertRejected { server(it).remove("readAt") }
        assertRejected { server(it).put("running", 4) }
        assertRejected { server(it).put("total", 1) }
        assertRejected { server(it).put("total", 10_000) }
        assertRejected { first(server(it), "containers").put("state", "?") }
        assertRejected { first(server(it), "containers").put("name", "x".repeat(65)) }
        assertRejected { first(server(it), "alerts").put("message", " ") }
        assertRejected { first(server(it), "alerts").put("severity", "?") }
        assertRejected { server(it).put("alerts", JSONObject.NULL) }
        assertRejected { json -> server(json).put("total", 99).put("containers", JSONArray(List(61) { first(server(json), "containers") })) }
        assertRejected { first(it, "ci").put("status", "?") }
        assertRejected { first(it, "ci").put("repo", 1) }
        assertRejected { first(it, "ci").put("at", 0) }
        assertRejected { json -> json.put("ci", JSONArray(List(4) { first(json, "ci") })) }
    }
}
