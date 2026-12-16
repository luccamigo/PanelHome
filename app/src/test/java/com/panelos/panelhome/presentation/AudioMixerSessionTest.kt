package com.panelos.panelhome.presentation

import com.panelos.panelhome.data.connection.PanelConnectionEvent
import com.panelos.panelhome.domain.protocol.AudioMixerApp
import com.panelos.panelhome.domain.protocol.AudioMixerCommand
import com.panelos.panelhome.domain.protocol.AudioMixerDefaultDeviceCommand
import com.panelos.panelhome.domain.protocol.AudioMixerDevice
import com.panelos.panelhome.domain.protocol.AudioMixerMicrophone
import com.panelos.panelhome.domain.protocol.AudioMixerMicrophoneMuteCommand
import com.panelos.panelhome.domain.protocol.AudioMixerMuteCommand
import com.panelos.panelhome.domain.protocol.AudioMixerStateMessage
import com.panelos.panelhome.domain.protocol.AudioMixerTalkCommand
import com.panelos.panelhome.domain.protocol.AudioMixerTalkModeCommand
import com.panelos.panelhome.domain.protocol.AudioMixerVolumeCommand
import com.panelos.panelhome.domain.protocol.PanelProtocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** The Áudio page through the real coordinator and its command queue. */
internal class AudioMixerSessionTest : PanelSessionTestFixture() {
    private val music = "0123456789abcdef"
    private val game = "fedcba9876543210"
    private val speakers = AudioMixerDevice("00112233445566aa", "Alto-falantes", true)
    private val headset = AudioMixerDevice("00112233445566bb", "Fone", false)

    private fun state(talkMode: Boolean = false, canSwitch: Boolean = true) = AudioMixerStateMessage(
        available = true,
        apps = listOf(AudioMixerApp(music, "Música", 40, false, true), AudioMixerApp(game, "Jogo", 80, true, false)),
        microphone = AudioMixerMicrophone("Mic", isMuted = true, talkMode = talkMode, talking = false),
        outputs = listOf(speakers, headset),
        canSwitchDevices = canSwitch,
    )

    private fun connect(features: Set<String> = setOf(PanelProtocol.FEATURE_AUDIO_MIXER)) =
        connection.emit(PanelConnectionEvent.Connected(1L, "DEV-PC", features))

    private fun receive(state: AudioMixerStateMessage) = connection.emit(PanelConnectionEvent.AudioMixerStateReceived(state))
    private fun sent() = connection.sentCommands.filterIsInstance<AudioMixerCommand>()

    @Test
    fun anOlderPcHasNoAudioPageAndReceivesNothing() {
        connect(setOf(PanelProtocol.FEATURE_VOLUME))
        receive(state(talkMode = true))
        coordinator.setAppVolume(music, 10)
        coordinator.setTalking(true)
        coordinator.setTalking(false)
        assertFalse(coordinator.uiState.value.audioMixer.negotiated)
        assertNull(coordinator.uiState.value.audioMixer.mixer)
        assertEquals(emptyList<AudioMixerCommand>(), sent())
    }

    @Test
    fun commandsCarryTheOppositeOfWhatThePcLastSaid() {
        connect()
        receive(state())
        coordinator.finishAppVolumeChange(music, 130)
        coordinator.toggleAppMute(music)
        coordinator.toggleAppMute(game)
        coordinator.toggleMicrophoneMute()
        coordinator.setTalkMode(true)
        assertEquals(
            listOf(
                AudioMixerVolumeCommand(music, 100), AudioMixerMuteCommand(music, true), AudioMixerMuteCommand(game, false),
                AudioMixerMicrophoneMuteCommand(false), AudioMixerTalkModeCommand(true),
            ),
            sent(),
        )
    }

    @Test
    fun onlyKnownProgramsAndSwitchableDevicesAreAddressed() {
        connect()
        receive(state())
        coordinator.finishAppVolumeChange("ffffffffffffffff", 10)
        coordinator.toggleAppMute("ffffffffffffffff")
        coordinator.selectAudioDevice(speakers.id)
        coordinator.selectAudioDevice("ffffffffffffffff")
        assertEquals(emptyList<AudioMixerCommand>(), sent())
        coordinator.selectAudioDevice(headset.id)
        receive(state(canSwitch = false))
        coordinator.selectAudioDevice(headset.id)
        assertEquals(listOf(AudioMixerDefaultDeviceCommand(headset.id)), sent())
    }

    @Test
    fun theMicrophoneOpensOnlyInTalkModeAndClosingIsAlwaysSent() {
        connect()
        receive(state(talkMode = false))
        coordinator.setTalking(true)
        assertEquals(emptyList<AudioMixerCommand>(), sent())
        receive(state(talkMode = true))
        coordinator.setTalking(true)
        receive(state(talkMode = false))
        coordinator.setTalking(false)
        assertEquals(listOf(AudioMixerTalkCommand(true), AudioMixerTalkCommand(false)), sent())
    }

    @Test
    fun disconnectingForgetsThePcButKeepsThePage() {
        connect()
        receive(state(talkMode = true))
        connection.emit(PanelConnectionEvent.Disconnected)
        assertTrue(coordinator.uiState.value.audioMixer.negotiated)
        assertNull(coordinator.uiState.value.audioMixer.mixer)
        coordinator.setTalking(true)
        coordinator.finishAppVolumeChange(music, 10)
        assertEquals(emptyList<AudioMixerCommand>(), sent())
        connect(emptySet())
        assertFalse(coordinator.uiState.value.audioMixer.negotiated)
    }

    @Test
    fun theQueueKeepsTheLastVolumeOfEachProgramAndEveryTalkCommand() {
        val queue = PanelOutgoingCommandQueue(capacity = 16)
        listOf(
            AudioMixerVolumeCommand(music, 10), AudioMixerTalkCommand(true), AudioMixerVolumeCommand(game, 20),
            AudioMixerVolumeCommand(music, 30), AudioMixerTalkCommand(false),
        ).forEach { queue.offer(it, 1L) }
        assertEquals(4, queue.size())
        assertEquals(PanelOutgoingOffer.COALESCED, queue.offer(AudioMixerVolumeCommand(game, 21), 1L))
        val order = kotlinx.coroutines.runBlocking { List(4) { queue.take()!!.command } }
        assertEquals(
            listOf(AudioMixerVolumeCommand(music, 30), AudioMixerTalkCommand(true),
                AudioMixerVolumeCommand(game, 21), AudioMixerTalkCommand(false)),
            order,
        )
    }
}
