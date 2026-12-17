package com.panelos.panelhome.ui.homelab

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.panelos.panelhome.R
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.protocol.HomelabAlert
import com.panelos.panelhome.domain.protocol.HomelabCi
import com.panelos.panelhome.domain.protocol.HomelabCiStatus
import com.panelos.panelhome.domain.protocol.HomelabContainer
import com.panelos.panelhome.domain.protocol.HomelabContainerState
import com.panelos.panelhome.domain.protocol.HomelabServer
import com.panelos.panelhome.domain.protocol.HomelabServerStatus
import com.panelos.panelhome.domain.protocol.HomelabSeverity
import com.panelos.panelhome.domain.protocol.HomelabStateMessage
import com.panelos.panelhome.ui.components.ConnectionBanner
import com.panelos.panelhome.ui.theme.PanelAccent
import com.panelos.panelhome.ui.theme.PanelError
import com.panelos.panelhome.ui.theme.PanelGood
import com.panelos.panelhome.ui.theme.PanelOutline
import com.panelos.panelhome.ui.theme.PanelRadius
import com.panelos.panelhome.ui.theme.PanelSurface
import com.panelos.panelhome.ui.theme.PanelText
import com.panelos.panelhome.ui.theme.PanelTextMuted
import com.panelos.panelhome.ui.theme.PanelType
import com.panelos.panelhome.ui.theme.PanelWarning
import com.panelos.panelhome.ui.usage.moment

/** The home server and the checks of the GitHub repositories. Read only: there is nothing to press. */
@Composable
internal fun HomelabScreen(
    state: HomelabStateMessage?,
    connectionStatus: ConnectionStatus,
    nowMillis: Long,
    onRetryConnection: () -> Unit,
    onOpenSettings: () -> Unit,
) {
    Column(
        Modifier.fillMaxSize().padding(horizontal = 24.dp, vertical = 8.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        ConnectionBanner(connectionStatus, onRetryConnection, onOpenSettings)
        Row(Modifier.weight(1f), horizontalArrangement = Arrangement.spacedBy(16.dp)) {
            HomelabCard(stringResource(R.string.homelab_server), state, connectionStatus, Modifier.weight(3f)) { Server(it.server, nowMillis) }
            HomelabCard(stringResource(R.string.homelab_github), state, connectionStatus, Modifier.weight(2f)) { message ->
                if (message.ci.isEmpty()) Hint(stringResource(R.string.homelab_ci_off))
                message.ci.forEach { Repository(it, nowMillis) }
            }
        }
    }
}

@Composable
private fun HomelabCard(
    title: String,
    state: HomelabStateMessage?,
    connectionStatus: ConnectionStatus,
    modifier: Modifier,
    content: @Composable ColumnScope.(HomelabStateMessage) -> Unit,
) {
    Surface(modifier.fillMaxHeight(), shape = RoundedCornerShape(PanelRadius.card), color = PanelSurface) {
        Column(
            Modifier.verticalScroll(rememberScrollState()).padding(horizontal = 24.dp, vertical = 16.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            Text(title, style = PanelType.label, color = PanelTextMuted, modifier = Modifier.semantics { heading() })
            when {
                connectionStatus != ConnectionStatus.CONNECTED -> Hint(stringResource(R.string.usage_disconnected))
                state == null -> Hint(stringResource(R.string.homelab_loading))
                else -> content(state)
            }
        }
    }
}

@Composable
private fun Server(server: HomelabServer, nowMillis: Long) {
    when (server.status) {
        HomelabServerStatus.OFF -> return Hint(stringResource(R.string.homelab_off))
        HomelabServerStatus.WAITING -> return Hint(stringResource(R.string.homelab_waiting))
        HomelabServerStatus.UNREACHABLE -> return Hint(stringResource(R.string.homelab_unreachable))
        HomelabServerStatus.REFUSED -> return Hint(stringResource(R.string.homelab_refused))
        HomelabServerStatus.READY -> Unit
    }
    Column {
        Text(
            if (server.total == 0) stringResource(R.string.homelab_no_containers)
            else stringResource(R.string.homelab_running, server.running, server.total),
            style = PanelType.numeralS, color = PanelText,
        )
        server.readAtUnixSeconds?.let { Hint(stringResource(R.string.usage_read_at, moment(it, nowMillis))) }
    }
    val alerts = server.alerts
    when {
        alerts == null -> Hint(stringResource(R.string.homelab_alerts_unknown))
        alerts.isEmpty() -> Hint(stringResource(R.string.homelab_no_alerts))
        else -> Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
            alerts.forEach { Alert(it) }
        }
    }
    if (server.containers.isNotEmpty()) Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        server.containers.forEach { Container(it) }
        val hidden = server.total - server.containers.size
        if (hidden > 0) Hint(pluralStringResource(R.plurals.homelab_more, hidden, hidden))
    }
}

@Composable
internal fun Alert(alert: HomelabAlert, maxLines: Int = Int.MAX_VALUE) {
    val color = when (alert.severity) {
        HomelabSeverity.CRITICAL -> PanelError
        HomelabSeverity.WARNING -> PanelWarning
        HomelabSeverity.INFO -> PanelAccent
    }
    DotRow(color) { Text(alert.message, style = PanelType.value, color = color, maxLines = maxLines, overflow = TextOverflow.Ellipsis) }
}

@Composable
internal fun Container(container: HomelabContainer) {
    val (color, label) = when (container.state) {
        HomelabContainerState.PROBLEM -> PanelError to R.string.homelab_problem
        HomelabContainerState.STOPPED -> PanelOutline to R.string.homelab_stopped
        HomelabContainerState.RUNNING -> PanelGood to R.string.homelab_container_running
    }
    DotRow(color) {
        Text(container.name, Modifier.weight(1f), style = PanelType.value, color = PanelText, maxLines = 1, overflow = TextOverflow.Ellipsis)
        Text(stringResource(label), style = PanelType.body,
            color = if (container.state == HomelabContainerState.PROBLEM) PanelError else PanelTextMuted)
    }
}

@Composable
private fun Repository(ci: HomelabCi, nowMillis: Long) {
    val (color, label) = ciLook(ci.status)
    DotRow(color) {
        Column(Modifier.weight(1f)) {
            Text(ci.repository, style = PanelType.value, color = PanelText, maxLines = 2, overflow = TextOverflow.Ellipsis)
            Text(stringResource(label), style = PanelType.body, color = if (ci.status == HomelabCiStatus.FAILED) PanelError else PanelTextMuted)
            val at = ci.atUnixSeconds?.let { moment(it, nowMillis) }
            val where = if (ci.branch != null && at != null) stringResource(R.string.homelab_ci_where, ci.branch, at) else ci.branch ?: at
            where?.let { Hint(it) }
        }
    }
}

internal fun ciLook(status: HomelabCiStatus): Pair<Color, Int> = when (status) {
    HomelabCiStatus.WAITING -> PanelOutline to R.string.homelab_ci_waiting
    HomelabCiStatus.PASSED -> PanelGood to R.string.homelab_ci_passed
    HomelabCiStatus.FAILED -> PanelError to R.string.homelab_ci_failed
    HomelabCiStatus.RUNNING -> PanelAccent to R.string.homelab_ci_running
    HomelabCiStatus.NONE -> PanelOutline to R.string.homelab_ci_none
    HomelabCiStatus.UNAVAILABLE -> PanelOutline to R.string.homelab_ci_unavailable
}

/** The color only repeats what the text beside it says. */
@Composable
internal fun DotRow(color: Color, content: @Composable RowScope.() -> Unit) = Row(
    Modifier.fillMaxWidth().semantics(mergeDescendants = true) {},
    horizontalArrangement = Arrangement.spacedBy(12.dp),
) {
    Box(Modifier.padding(top = 7.dp).size(10.dp).background(color, CircleShape).align(Alignment.Top))
    content()
}

@Composable
private fun Hint(text: String) = Text(text, style = PanelType.body, color = PanelTextMuted)
