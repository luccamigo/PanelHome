package com.panelos.panelhome.ui.usage

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.panelos.panelhome.R
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.protocol.AiUsageStateMessage
import com.panelos.panelhome.domain.protocol.AiUsageStatus
import com.panelos.panelhome.domain.protocol.AiUsageTool
import com.panelos.panelhome.domain.protocol.AiUsageToolState
import com.panelos.panelhome.domain.protocol.AiUsageWindow
import com.panelos.panelhome.ui.components.ConnectionBanner
import com.panelos.panelhome.ui.theme.PanelAccent
import com.panelos.panelhome.ui.theme.PanelRadius
import com.panelos.panelhome.ui.theme.PanelSurface
import com.panelos.panelhome.ui.theme.PanelSurfaceElevated
import com.panelos.panelhome.ui.theme.PanelText
import com.panelos.panelhome.ui.theme.PanelTextMuted
import com.panelos.panelhome.ui.theme.PanelType
import com.panelos.panelhome.ui.theme.PanelWarning
import java.text.SimpleDateFormat
import java.util.Calendar
import java.util.Date

internal const val ALMOST_FULL_PERCENT = 90

/** One card per tool: how much of each window is used, when it renews and how old the reading is. */
@Composable
internal fun UsageScreen(
    usage: AiUsageStateMessage?,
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
            AiUsageTool.entries.forEach { tool ->
                ToolCard(tool, usage?.tools?.find { it.tool == tool }, usage != null, connectionStatus, nowMillis,
                    Modifier.weight(1f).fillMaxHeight())
            }
        }
    }
}

@Composable
private fun ToolCard(
    tool: AiUsageTool,
    state: AiUsageToolState?,
    received: Boolean,
    connectionStatus: ConnectionStatus,
    nowMillis: Long,
    modifier: Modifier,
) {
    val claude = tool == AiUsageTool.CLAUDE
    Surface(modifier, shape = RoundedCornerShape(PanelRadius.card), color = PanelSurface) {
        Column(
            Modifier.verticalScroll(rememberScrollState()).padding(horizontal = 24.dp, vertical = 16.dp),
            verticalArrangement = Arrangement.spacedBy(20.dp),
        ) {
            Text(stringResource(if (claude) R.string.usage_claude else R.string.usage_codex), style = PanelType.label,
                color = PanelTextMuted, modifier = Modifier.semantics { heading() })
            when {
                connectionStatus != ConnectionStatus.CONNECTED -> Hint(stringResource(R.string.usage_disconnected))
                !received -> Hint(stringResource(R.string.usage_loading))
                state == null || state.status == AiUsageStatus.OFF ->
                    Hint(stringResource(if (claude) R.string.usage_claude_off else R.string.usage_codex_off))
                state.status == AiUsageStatus.WAITING -> {
                    Hint(stringResource(if (claude) R.string.usage_claude_waiting else R.string.usage_codex_waiting))
                    Hint(sessions(state.activeSessions))
                }
                else -> {
                    state.windows.forEach { WindowUsage(it, nowMillis) }
                    Column {
                        state.readAtUnixSeconds?.let { Hint(stringResource(R.string.usage_read_at, moment(it, nowMillis))) }
                        Hint(sessions(state.activeSessions))
                    }
                }
            }
        }
    }
}

@Composable
private fun WindowUsage(window: AiUsageWindow, nowMillis: Long) {
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Text(windowName(window.minutes), style = PanelType.value, color = PanelText)
        Text(
            if (window.renewed) stringResource(R.string.usage_renewed) else stringResource(R.string.usage_percent, window.usedPercent),
            style = PanelType.numeralS, color = PanelText,
        )
        val shape = RoundedCornerShape(PanelRadius.pill)
        Box(Modifier.fillMaxWidth().height(10.dp).clip(shape).background(PanelSurfaceElevated)) {
            if (!window.renewed) Box(
                Modifier.fillMaxWidth(window.usedPercent / 100f).fillMaxHeight().clip(shape)
                    .background(if (window.usedPercent >= ALMOST_FULL_PERCENT) PanelWarning else PanelAccent),
            )
        }
        Hint(
            if (window.renewed) stringResource(R.string.usage_renewed_hint)
            else stringResource(R.string.usage_resets, moment(window.resetsAtUnixSeconds, nowMillis)),
        )
    }
}

@Composable
private fun Hint(text: String) = Text(text, style = PanelType.body, color = PanelTextMuted)

@Composable
private fun sessions(count: Int): String =
    if (count == 0) stringResource(R.string.usage_no_sessions) else pluralStringResource(R.plurals.usage_sessions, count, count)

@Composable
internal fun windowName(minutes: Int): String = when {
    minutes % 1440 == 0 -> pluralStringResource(R.plurals.usage_window_days, minutes / 1440, minutes / 1440)
    minutes % 60 == 0 -> pluralStringResource(R.plurals.usage_window_hours, minutes / 60, minutes / 60)
    else -> stringResource(R.string.usage_window_minutes, minutes)
}

/** "hoje às 14:30", "dom., 20/12 às 09:00". */
@Composable
internal fun moment(unixSeconds: Long, nowMillis: Long): String {
    val at = Date(unixSeconds * 1000)
    val locale = LocalConfiguration.current.locales[0]
    val time = SimpleDateFormat("HH:mm", locale).format(at)
    return when (day(at.time)) {
        day(nowMillis) -> stringResource(R.string.usage_today, time)
        day(nowMillis, 1) -> stringResource(R.string.usage_tomorrow, time)
        day(nowMillis, -1) -> stringResource(R.string.usage_yesterday, time)
        else -> stringResource(R.string.usage_on_day, SimpleDateFormat("EEE, dd/MM", locale).format(at), time)
    }
}

/** Year and day of the year in the tablet's time zone. */
private fun day(millis: Long, plusDays: Int = 0): Pair<Int, Int> = Calendar.getInstance().run {
    timeInMillis = millis
    add(Calendar.DAY_OF_YEAR, plusDays)
    get(Calendar.YEAR) to get(Calendar.DAY_OF_YEAR)
}
