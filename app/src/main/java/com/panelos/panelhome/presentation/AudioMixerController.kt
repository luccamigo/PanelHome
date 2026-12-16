package com.panelos.panelhome.presentation

import com.panelos.panelhome.domain.protocol.AudioMixerDefaultDeviceCommand
import com.panelos.panelhome.domain.protocol.AudioMixerMicrophoneMuteCommand
import com.panelos.panelhome.domain.protocol.AudioMixerMuteCommand
import com.panelos.panelhome.domain.protocol.AudioMixerStateMessage
import com.panelos.panelhome.domain.protocol.AudioMixerTalkCommand
import com.panelos.panelhome.domain.protocol.AudioMixerTalkModeCommand
import com.panelos.panelhome.domain.protocol.AudioMixerVolumeCommand
import com.panelos.panelhome.domain.protocol.PanelCommand
import com.panelos.panelhome.domain.protocol.PanelProtocol
import kotlinx.coroutines.CoroutineScope

/**
 * How often the held talk button repeats itself. PanelHost closes the
 * microphone after 2.5 s without it, so three in a row may get lost.
 */
internal const val TALK_RENEW_MILLIS = 700L

data class AudioMixerUiState(
    /** The last host that connected has the mixer. Kept while disconnected, like the other pages. */
    val negotiated: Boolean = false,
    /** What the PC last said. Null until it speaks, and again as soon as the connection drops. */
    val mixer: AudioMixerStateMessage? = null,
)

/** Programs, microphone and devices of the Áudio page. The PC is the only source of truth. */
internal class AudioMixerController(
    private val scope: CoroutineScope,
    private val enqueueCommand: (PanelCommand) -> Boolean,
    private val onStateChanged: (AudioMixerUiState) -> Unit,
) {
    private var state = AudioMixerUiState()
    private var connected = false
    private val lock = Any()
    private val volumes = mutableMapOf<String, VolumeCommandThrottler>()

    fun onConnected(features: Set<String>) {
        cancelVolumes()
        connected = true
        publish(AudioMixerUiState(negotiated = PanelProtocol.FEATURE_AUDIO_MIXER in features))
    }

    fun onDisconnected() {
        connected = false
        cancelVolumes()
        publish(state.copy(mixer = null))
    }

    fun applyState(message: AudioMixerStateMessage) {
        if (!connected || !state.negotiated) return
        val present = message.apps.mapTo(mutableSetOf()) { it.id }
        synchronized(lock) {
            volumes.keys.filter { it !in present }.forEach { volumes.remove(it)?.cancel() }
        }
        publish(state.copy(mixer = message))
    }

    fun setVolume(id: String, percent: Int) = throttler(id)?.submit(percent) ?: Unit
    fun finishVolume(id: String, percent: Int) = throttler(id)?.finish(percent) ?: Unit

    fun toggleMute(id: String) {
        val app = mixer()?.apps?.find { it.id == id } ?: return
        enqueueCommand(AudioMixerMuteCommand(id, !app.isMuted))
    }

    fun selectDevice(id: String) {
        val mixer = mixer()?.takeIf { it.canSwitchDevices } ?: return
        if ((mixer.outputs + mixer.inputs).any { it.id == id && !it.isDefault }) {
            enqueueCommand(AudioMixerDefaultDeviceCommand(id))
        }
    }

    fun toggleMicrophoneMute() {
        val microphone = mixer()?.microphone ?: return
        enqueueCommand(AudioMixerMicrophoneMuteCommand(!microphone.isMuted))
    }

    fun setTalkMode(enabled: Boolean) {
        if (mixer()?.microphone != null) enqueueCommand(AudioMixerTalkModeCommand(enabled))
    }

    /** Opening needs talk mode; closing is always passed on. */
    fun setTalking(talking: Boolean) {
        if (!connected || !state.negotiated) return
        if (!talking || mixer()?.microphone?.talkMode == true) enqueueCommand(AudioMixerTalkCommand(talking))
    }

    fun close() = cancelVolumes()

    private fun mixer() = state.mixer?.takeIf { connected && it.available }

    private fun throttler(id: String): VolumeCommandThrottler? {
        if (mixer()?.apps?.any { it.id == id } != true) return null
        return synchronized(lock) {
            volumes.getOrPut(id) {
                VolumeCommandThrottler(scope) { enqueueCommand(AudioMixerVolumeCommand(id, it)) }
            }
        }
    }

    private fun cancelVolumes() = synchronized(lock) {
        volumes.values.forEach(VolumeCommandThrottler::cancel)
        volumes.clear()
    }

    private fun publish(value: AudioMixerUiState) {
        state = value
        onStateChanged(value)
    }
}
