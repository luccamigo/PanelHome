package com.panelos.panelhome.domain.protocol

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

object AiUsageLimits {
    const val MAX_TOOLS = 8
    const val MAX_WINDOWS = 4
    const val MAX_SESSIONS = 99
    const val MAX_MINUTES = 527_040
    internal val UNIX_SECONDS = 1L until 253_402_300_800L
}

enum class AiUsageTool(val wireValue: String) { CODEX("codex"), CLAUDE("claude") }

enum class AiUsageStatus(val wireValue: String) {
    /** Not on this PC, or its reading was not turned on. */
    OFF("off"),
    /** On, but the tool has not reported anything yet. */
    WAITING("waiting"),
    READY("ready"),
}

data class AiUsageWindow(
    /** Length of the window: 300 is 5 hours, 10080 is 7 days. */
    val minutes: Int,
    val usedPercent: Int,
    val resetsAtUnixSeconds: Long,
    /** It renewed after the reading, so [usedPercent] no longer holds. The PC decides, by its own clock. */
    val renewed: Boolean,
)

data class AiUsageToolState(
    val tool: AiUsageTool,
    val status: AiUsageStatus,
    val activeSessions: Int = 0,
    /** Set only when [status] is [AiUsageStatus.READY]. */
    val readAtUnixSeconds: Long? = null,
    val windows: List<AiUsageWindow> = emptyList(),
)

/** Everything the Uso page draws. The PC sends it whole whenever something changes. */
data class AiUsageStateMessage(val tools: List<AiUsageToolState>) : PanelMessage {
    override val type = PanelMessageType.AI_USAGE_STATE
}

internal object AiUsageJson {
    fun encode(json: JSONObject, message: AiUsageStateMessage) {
        json.put("tools", JSONArray(message.tools.map { tool ->
            JSONObject().put("id", tool.tool.wireValue).put("status", tool.status.wireValue)
                .put("activeSessions", tool.activeSessions).putOpt("readAt", tool.readAtUnixSeconds)
                .put("windows", JSONArray(tool.windows.map {
                    JSONObject().put("minutes", it.minutes).put("usedPercent", it.usedPercent)
                        .put("resetsAt", it.resetsAtUnixSeconds).put("renewed", it.renewed)
                }))
        }))
    }

    /** A tool this version does not know is left out, so a newer PC can add one. */
    fun decodeState(json: JSONObject): AiUsageStateMessage {
        val tools = json.objects("tools", AiUsageLimits.MAX_TOOLS).mapNotNull { item ->
            val id = item.get("id") as? String ?: throw JSONException("id must be text")
            AiUsageTool.entries.find { it.wireValue == id }?.let { decodeTool(it, item) }
        }
        if (tools.distinctBy { it.tool }.size != tools.size) throw JSONException("repeated tool")
        return AiUsageStateMessage(tools)
    }

    private fun decodeTool(tool: AiUsageTool, json: JSONObject): AiUsageToolState {
        val status = AiUsageStatus.entries.find { it.wireValue == json.get("status") } ?: throw JSONException("unknown status")
        val sessions = json.int("activeSessions", 0..AiUsageLimits.MAX_SESSIONS)
        if (status != AiUsageStatus.READY) return AiUsageToolState(tool, status, sessions)
        val windows = json.objects("windows", AiUsageLimits.MAX_WINDOWS).map {
            AiUsageWindow(
                it.int("minutes", 1..AiUsageLimits.MAX_MINUTES), it.int("usedPercent", 0..100), it.unixSeconds("resetsAt"),
                it.get("renewed") as? Boolean ?: throw JSONException("renewed must be boolean"),
            )
        }
        if (windows.isEmpty()) throw JSONException("ready without windows")
        return AiUsageToolState(tool, status, sessions, json.unixSeconds("readAt"), windows)
    }

    private fun JSONObject.objects(key: String, maximum: Int): List<JSONObject> {
        val array = getJSONArray(key)
        if (array.length() > maximum) throw JSONException("$key has too many items")
        return List(array.length()) { array.getJSONObject(it) }
    }

    private fun JSONObject.int(key: String, range: IntRange): Int =
        (get(key) as? Int)?.takeIf { it in range } ?: throw JSONException("invalid $key")

    private fun JSONObject.unixSeconds(key: String): Long =
        get(key).let { if (it is Int || it is Long) (it as Number).toLong() else null }
            ?.takeIf { it in AiUsageLimits.UNIX_SECONDS } ?: throw JSONException("invalid $key")
}
