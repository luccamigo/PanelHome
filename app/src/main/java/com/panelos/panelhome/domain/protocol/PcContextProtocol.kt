package com.panelos.panelhome.domain.protocol

import org.json.JSONException
import org.json.JSONObject

/** What is going on at the PC: the open [game] and the program in a [call], or null without one. */
data class PcContextStateMessage(val game: String? = null, val call: String? = null) : PanelMessage {
    override val type = PanelMessageType.PC_CONTEXT_STATE
}

internal object PcContextJson {
    private const val MAX_NAME_LENGTH = 64

    fun encode(json: JSONObject, message: PcContextStateMessage) {
        json.putOpt("game", message.game).putOpt("call", message.call)
    }

    fun decodeState(json: JSONObject) = PcContextStateMessage(json.name("game"), json.name("call"))

    private fun JSONObject.name(key: String): String? {
        if (!has(key)) return null
        return (get(key) as? String)?.takeIf { it.isNotBlank() && it.length <= MAX_NAME_LENGTH }
            ?: throw JSONException("invalid $key")
    }
}
