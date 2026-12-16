package com.panelos.panelhome.domain.protocol

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class AudioMixerProtocolJsonTest {
    private val app = AudioMixerApp("0123456789abcdef", "Música", 40, isMuted = false, isPlaying = true)
    private val state = AudioMixerStateMessage(
        available = true, apps = listOf(app), microphone = AudioMixerMicrophone("Mic", true, true, false),
        outputs = listOf(AudioMixerDevice("00112233445566aa", "Fone", true)), canSwitchDevices = true,
    )

    private fun json() = JSONObject(PanelProtocolJson.encode(state))
    private fun decode(json: JSONObject) = PanelProtocolJson.decode(json.toString())

    /** Rejected means dropped: the session survives a bad mixer message. */
    private fun assertRejected(change: (JSONObject) -> Unit) {
        assertThrows(PanelMessageRejectedException::class.java) { decode(json().also(change)) }
    }

    @Test
    fun theStateSurvivesARoundTrip() {
        assertTrue(PanelProtocol.FEATURE_AUDIO_MIXER in PanelProtocol.CLIENT_FEATURES)
        assertEquals(state, decode(json()))
        val noMicrophone = decode(json().apply { remove("microphone") }) as AudioMixerStateMessage
        assertNull(noMicrophone.microphone)
    }

    @Test
    fun badContentIsRejected() {
        fun firstApp(json: JSONObject) = json.getJSONArray("apps").getJSONObject(0)
        assertRejected { firstApp(it).put("id", "C:\\x.exe") }
        assertRejected { firstApp(it).put("volumePercent", 101) }
        assertRejected { firstApp(it).put("volumePercent", "40") }
        assertRejected { firstApp(it).put("isMuted", "true") }
        assertRejected { firstApp(it).put("name", "x".repeat(65)) }
        assertRejected { it.getJSONArray("apps").put(firstApp(it)) }
        assertRejected { json -> repeat(24) { json.getJSONArray("apps").put(JSONObject(firstApp(json).toString()).put("id", "%016x".format(it))) } }
        assertRejected { it.getJSONObject("microphone").remove("talking") }
        assertRejected { it.remove("outputs") }
        assertRejected { it.remove("canSwitchDevices") }
    }

    @Test
    fun controlCharactersLeaveTheName() {
        val json = json().also { it.getJSONArray("apps").getJSONObject(0).put("name", "a\u202Eb\nc") }
        assertEquals("abc", (decode(json) as AudioMixerStateMessage).apps.single().name)
    }
}
