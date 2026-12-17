package com.panelos.panelhome.domain.protocol

import org.json.JSONException
import org.json.JSONObject

/**
 * What is going on at the PC: the open [game] and the program in a [call], or null without one.
 * [page] is the Atalhos page linked to [program], the one in front; both come together.
 */
data class PcContextStateMessage(
    val game: String? = null,
    val call: String? = null,
    val page: String? = null,
    val program: String? = null,
) : PanelMessage {
    override val type = PanelMessageType.PC_CONTEXT_STATE
}

internal object PcContextJson {
    private const val MAX_NAME_LENGTH = 64
    private const val MAX_PAGE_LENGTH = 128

    fun encode(json: JSONObject, message: PcContextStateMessage) {
        json.putOpt("game", message.game).putOpt("call", message.call).putOpt("page", message.page).putOpt("program", message.program)
    }

    fun decodeState(json: JSONObject) = PcContextStateMessage(
        json.name("game"), json.name("call"), json.name("page", MAX_PAGE_LENGTH), json.name("program"),
    ).also { if ((it.page == null) != (it.program == null)) throw JSONException("page and program come together") }

    private fun JSONObject.name(key: String, limit: Int = MAX_NAME_LENGTH): String? {
        if (!has(key)) return null
        return (get(key) as? String)?.takeIf { it.isNotBlank() && it.length <= limit }
            ?: throw JSONException("invalid $key")
    }
}
