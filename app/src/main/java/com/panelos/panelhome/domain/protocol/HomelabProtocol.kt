package com.panelos.panelhome.domain.protocol

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

object HomelabLimits {
    const val MAX_CONTAINERS = 60
    const val MAX_COUNT = 9999
    const val MAX_ALERTS = 20
    const val MAX_NAME = 64
    const val MAX_ALERT_TEXT = 160
    const val MAX_REPOSITORIES = 3
    const val MAX_REPOSITORY = 140
}

enum class HomelabServerStatus(val wireValue: String) {
    /** Not connected in the Control Center. */
    OFF("off"),
    WAITING("waiting"),
    READY("ready"),
    UNREACHABLE("unreachable"),
    /** Zelador no longer accepts the token. */
    REFUSED("refused"),
}

enum class HomelabContainerState(val wireValue: String) { RUNNING("running"), STOPPED("stopped"), PROBLEM("problem") }

enum class HomelabSeverity(val wireValue: String) { CRITICAL("critical"), WARNING("warning"), INFO("info") }

enum class HomelabCiStatus(val wireValue: String) {
    WAITING("waiting"), PASSED("passed"), FAILED("failed"), RUNNING("running"), NONE("none"), UNAVAILABLE("unavailable")
}

data class HomelabContainer(val name: String, val state: HomelabContainerState)

data class HomelabAlert(val message: String, val severity: HomelabSeverity)

data class HomelabServer(
    val status: HomelabServerStatus,
    /** Set only when [status] is [HomelabServerStatus.READY]. */
    val readAtUnixSeconds: Long? = null,
    val running: Int = 0,
    /** Counts also the containers that did not fit in [containers]. */
    val total: Int = 0,
    /** The ones that need attention first. */
    val containers: List<HomelabContainer> = emptyList(),
    /** Null when Zelador did not say, which is not the same as no alerts. */
    val alerts: List<HomelabAlert>? = null,
)

/** The checks of the latest push to [repository]. */
data class HomelabCi(val repository: String, val status: HomelabCiStatus, val branch: String? = null, val atUnixSeconds: Long? = null)

/** Everything the Homelab page draws. The PC sends it whole whenever something changes. */
data class HomelabStateMessage(val server: HomelabServer, val ci: List<HomelabCi> = emptyList()) : PanelMessage {
    override val type = PanelMessageType.HOMELAB_STATE
}

internal object HomelabJson {
    fun encode(json: JSONObject, message: HomelabStateMessage) {
        val server = message.server
        json.put("server", JSONObject().put("status", server.status.wireValue).putOpt("readAt", server.readAtUnixSeconds)
            .put("running", server.running).put("total", server.total)
            .put("containers", JSONArray(server.containers.map { JSONObject().put("name", it.name).put("state", it.state.wireValue) }))
            .putOpt("alerts", server.alerts?.let { alerts ->
                JSONArray(alerts.map { JSONObject().put("message", it.message).put("severity", it.severity.wireValue) })
            }))
        json.put("ci", JSONArray(message.ci.map {
            JSONObject().put("repo", it.repository).put("status", it.status.wireValue).putOpt("branch", it.branch).putOpt("at", it.atUnixSeconds)
        }))
    }

    fun decodeState(json: JSONObject) = HomelabStateMessage(
        server = decodeServer(json.getJSONObject("server")),
        ci = json.objects("ci", HomelabLimits.MAX_REPOSITORIES).map { item ->
            HomelabCi(
                item.text("repo", HomelabLimits.MAX_REPOSITORY),
                HomelabCiStatus.entries.find { it.wireValue == item.get("status") } ?: throw JSONException("unknown ci status"),
                if (item.has("branch")) item.text("branch", HomelabLimits.MAX_NAME) else null,
                if (item.has("at")) item.unixSeconds("at") else null,
            )
        },
    )

    private fun decodeServer(json: JSONObject): HomelabServer {
        val status = HomelabServerStatus.entries.find { it.wireValue == json.get("status") } ?: throw JSONException("unknown status")
        if (status != HomelabServerStatus.READY) return HomelabServer(status)
        val total = json.int("total", 0..HomelabLimits.MAX_COUNT)
        val containers = json.objects("containers", HomelabLimits.MAX_CONTAINERS).map { item ->
            HomelabContainer(
                item.text("name", HomelabLimits.MAX_NAME),
                HomelabContainerState.entries.find { it.wireValue == item.get("state") } ?: throw JSONException("unknown state"),
            )
        }
        if (containers.size > total) throw JSONException("more containers than total")
        val alerts = if (!json.has("alerts")) null else json.objects("alerts", HomelabLimits.MAX_ALERTS).map { item ->
            HomelabAlert(
                item.text("message", HomelabLimits.MAX_ALERT_TEXT),
                HomelabSeverity.entries.find { it.wireValue == item.get("severity") } ?: throw JSONException("unknown severity"),
            )
        }
        return HomelabServer(status, json.unixSeconds("readAt"), json.int("running", 0..total), total, containers, alerts)
    }

    private fun JSONObject.objects(key: String, maximum: Int): List<JSONObject> {
        val array = getJSONArray(key)
        if (array.length() > maximum) throw JSONException("$key has too many items")
        return List(array.length()) { array.getJSONObject(it) }
    }

    private fun JSONObject.text(key: String, maximum: Int): String =
        (get(key) as? String)?.takeIf { it.isNotBlank() && it.length <= maximum } ?: throw JSONException("invalid $key")

    private fun JSONObject.int(key: String, range: IntRange): Int =
        (get(key) as? Int)?.takeIf { it in range } ?: throw JSONException("invalid $key")

    private fun JSONObject.unixSeconds(key: String): Long =
        get(key).let { if (it is Int || it is Long) (it as Number).toLong() else null }
            ?.takeIf { it in AiUsageLimits.UNIX_SECONDS } ?: throw JSONException("invalid $key")
}
