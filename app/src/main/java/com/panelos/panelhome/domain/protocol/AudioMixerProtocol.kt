package com.panelos.panelhome.domain.protocol

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

object AudioMixerLimits {
    const val MAX_APPS = 24
    const val MAX_DEVICES = 16
    const val MAX_NAME_LENGTH = 64
    private val ID = Regex("^[0-9a-f]{16}$")

    /** Opaque on purpose: the PC never says which path or endpoint is behind it. */
    fun isValidId(id: String): Boolean = ID.matches(id)
}

data class AudioMixerApp(
    val id: String,
    val name: String,
    val volumePercent: Int,
    val isMuted: Boolean,
    val isPlaying: Boolean,
)

data class AudioMixerMicrophone(
    val name: String,
    val isMuted: Boolean,
    /** The microphone stays muted except while the tablet holds the talk button. */
    val talkMode: Boolean,
    val talking: Boolean,
)

data class AudioMixerDevice(val id: String, val name: String, val isDefault: Boolean)

/** Everything the Áudio page draws. The PC sends it whole whenever something changes. */
data class AudioMixerStateMessage(
    val available: Boolean,
    val apps: List<AudioMixerApp> = emptyList(),
    val microphone: AudioMixerMicrophone? = null,
    val outputs: List<AudioMixerDevice> = emptyList(),
    val inputs: List<AudioMixerDevice> = emptyList(),
    val canSwitchDevices: Boolean = false,
) : PanelMessage {
    override val type = PanelMessageType.AUDIO_MIXER_STATE
}

sealed interface AudioMixerCommand : PanelCommand

data class AudioMixerVolumeCommand(val targetId: String, val value: Int) : AudioMixerCommand {
    override val wireValue: String = WIRE_VALUE

    companion object { const val WIRE_VALUE = "audio_mixer.session_volume" }
}

data class AudioMixerMuteCommand(val targetId: String, val muted: Boolean) : AudioMixerCommand {
    override val wireValue: String = WIRE_VALUE

    companion object { const val WIRE_VALUE = "audio_mixer.session_mute" }
}

data class AudioMixerDefaultDeviceCommand(val targetId: String) : AudioMixerCommand {
    override val wireValue: String = WIRE_VALUE

    companion object { const val WIRE_VALUE = "audio_mixer.set_default" }
}

data class AudioMixerMicrophoneMuteCommand(val muted: Boolean) : AudioMixerCommand {
    override val wireValue: String = WIRE_VALUE

    companion object { const val WIRE_VALUE = "audio_mixer.mic_mute" }
}

data class AudioMixerTalkModeCommand(val enabled: Boolean) : AudioMixerCommand {
    override val wireValue: String = WIRE_VALUE

    companion object { const val WIRE_VALUE = "audio_mixer.talk_mode" }
}

/** True is repeated while the button is held; the PC closes the microphone when it stops coming. */
data class AudioMixerTalkCommand(val talking: Boolean) : AudioMixerCommand {
    override val wireValue: String = WIRE_VALUE

    companion object { const val WIRE_VALUE = "audio_mixer.talk" }
}

internal object AudioMixerJson {
    fun encode(json: JSONObject, message: AudioMixerStateMessage) {
        json.put("available", message.available)
            .put("apps", JSONArray(message.apps.map {
                JSONObject().put("id", it.id).put("name", it.name).put("volumePercent", it.volumePercent)
                    .put("isMuted", it.isMuted).put("isPlaying", it.isPlaying)
            }))
            .put("outputs", devices(message.outputs))
            .put("inputs", devices(message.inputs))
            .put("canSwitchDevices", message.canSwitchDevices)
        message.microphone?.let {
            json.put("microphone", JSONObject().put("name", it.name).put("isMuted", it.isMuted)
                .put("talkMode", it.talkMode).put("talking", it.talking))
        }
    }

    fun encode(json: JSONObject, command: AudioMixerCommand) {
        when (command) {
            is AudioMixerVolumeCommand -> json.put("value", command.value).put("targetId", command.targetId)
            is AudioMixerMuteCommand -> json.put("targetId", command.targetId).put("enabled", command.muted)
            is AudioMixerDefaultDeviceCommand -> json.put("targetId", command.targetId)
            is AudioMixerMicrophoneMuteCommand -> json.put("enabled", command.muted)
            is AudioMixerTalkModeCommand -> json.put("enabled", command.enabled)
            is AudioMixerTalkCommand -> json.put("enabled", command.talking)
        }
    }

    /** Null when [wireValue] is not a mixer command. */
    fun decodeCommand(wireValue: String, json: JSONObject): AudioMixerCommand? = when (wireValue) {
        AudioMixerVolumeCommand.WIRE_VALUE -> AudioMixerVolumeCommand(json.id("targetId"), json.percent("value"))
        AudioMixerMuteCommand.WIRE_VALUE -> AudioMixerMuteCommand(json.id("targetId"), json.boolean("enabled"))
        AudioMixerDefaultDeviceCommand.WIRE_VALUE -> AudioMixerDefaultDeviceCommand(json.id("targetId"))
        AudioMixerMicrophoneMuteCommand.WIRE_VALUE -> AudioMixerMicrophoneMuteCommand(json.boolean("enabled"))
        AudioMixerTalkModeCommand.WIRE_VALUE -> AudioMixerTalkModeCommand(json.boolean("enabled"))
        AudioMixerTalkCommand.WIRE_VALUE -> AudioMixerTalkCommand(json.boolean("enabled"))
        else -> null
    }

    fun decodeState(json: JSONObject) = AudioMixerStateMessage(
        available = json.boolean("available"),
        apps = json.objects("apps", AudioMixerLimits.MAX_APPS).map {
            AudioMixerApp(it.id("id"), it.name(), it.percent("volumePercent"), it.boolean("isMuted"), it.boolean("isPlaying"))
        }.also { apps -> requireUnique(apps.map(AudioMixerApp::id)) },
        microphone = if (!json.has("microphone") || json.isNull("microphone")) null else json.getJSONObject("microphone").let {
            AudioMixerMicrophone(it.name(), it.boolean("isMuted"), it.boolean("talkMode"), it.boolean("talking"))
        },
        outputs = json.devices("outputs"),
        inputs = json.devices("inputs"),
        canSwitchDevices = json.boolean("canSwitchDevices"),
    )

    private fun devices(devices: List<AudioMixerDevice>) = JSONArray(devices.map {
        JSONObject().put("id", it.id).put("name", it.name).put("isDefault", it.isDefault)
    })

    private fun JSONObject.devices(key: String) = objects(key, AudioMixerLimits.MAX_DEVICES).map {
        AudioMixerDevice(it.id("id"), it.name(), it.boolean("isDefault"))
    }.also { devices -> requireUnique(devices.map(AudioMixerDevice::id)) }

    /** The lists are keyed by id on screen, where a repeated key is a crash. */
    private fun requireUnique(ids: List<String>) {
        if (ids.toSet().size != ids.size) throw JSONException("repeated id")
    }

    private fun JSONObject.objects(key: String, maximum: Int): List<JSONObject> {
        val array = getJSONArray(key)
        if (array.length() > maximum) throw JSONException("$key has too many items")
        return List(array.length()) { array.getJSONObject(it) }
    }

    private fun JSONObject.boolean(key: String): Boolean =
        get(key) as? Boolean ?: throw JSONException("$key must be boolean")

    private fun JSONObject.percent(key: String): Int =
        (get(key) as? Int)?.takeIf { it in 0..100 } ?: throw JSONException("invalid $key")

    private fun JSONObject.id(key: String): String =
        (get(key) as? String)?.takeIf(AudioMixerLimits::isValidId) ?: throw JSONException("invalid $key")

    private fun JSONObject.name(): String {
        val raw = get("name") as? String ?: throw JSONException("name must be text")
        if (raw.length > AudioMixerLimits.MAX_NAME_LENGTH) throw JSONException("name is too long")
        return LocalIntegrationJson.plain(raw)
    }
}
