package com.panelos.panelhome.ui.dashboard

import androidx.annotation.StringRes
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.pager.PagerState
import androidx.compose.foundation.pager.VerticalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.panelos.panelhome.R
import com.panelos.panelhome.domain.protocol.AiUsageStateMessage
import com.panelos.panelhome.domain.protocol.AiUsageTool
import com.panelos.panelhome.domain.protocol.AiUsageWindow
import com.panelos.panelhome.domain.protocol.HomelabCiStatus
import com.panelos.panelhome.domain.protocol.HomelabContainerState
import com.panelos.panelhome.domain.protocol.HomelabServerStatus
import com.panelos.panelhome.domain.protocol.HomelabStateMessage
import com.panelos.panelhome.presentation.LocalIntegrationsState
import com.panelos.panelhome.ui.components.PanelIcon
import com.panelos.panelhome.ui.homelab.Alert
import com.panelos.panelhome.ui.homelab.Container
import com.panelos.panelhome.ui.homelab.DotRow
import com.panelos.panelhome.ui.homelab.ciLook
import com.panelos.panelhome.ui.integrations.levelColor
import com.panelos.panelhome.ui.integrations.levelIconRes
import com.panelos.panelhome.ui.integrations.relativeAge
import com.panelos.panelhome.ui.theme.LocalPanelReducedMotion
import com.panelos.panelhome.ui.theme.PanelAccent
import com.panelos.panelhome.ui.theme.PanelOutline
import com.panelos.panelhome.ui.theme.PanelRadius
import com.panelos.panelhome.ui.theme.PanelSurfaceElevated
import com.panelos.panelhome.ui.theme.PanelText
import com.panelos.panelhome.ui.theme.PanelTextMuted
import com.panelos.panelhome.ui.theme.PanelType
import com.panelos.panelhome.ui.theme.PanelWarning
import com.panelos.panelhome.ui.usage.ALMOST_FULL_PERCENT
import com.panelos.panelhome.ui.usage.moment
import com.panelos.panelhome.ui.usage.windowName
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

internal const val HOME_CARD_MILLIS = 15_000L
private const val MAX_NOTICES = 3
private const val MAX_ATTENTION = 2

/** What can take the big card of the Painel, in this order. A tap opens the page at [pageKey]. */
internal enum class HomeCard(val pageKey: String?, @StringRes val label: Int) {
    MEDIA(null, R.string.home_card_media),
    USAGE("usage", R.string.nav_usage),
    NOTICES("notices", R.string.nav_alerts),
    HOMELAB("homelab", R.string.nav_homelab),
}

/** Null means that the page is hidden, or that the PC has not spoken. */
internal data class HomeCardData(
    val usage: AiUsageStateMessage? = null,
    val notices: LocalIntegrationsState? = null,
    val homelab: HomelabStateMessage? = null,
    val nowMillis: Long = 0,
)

/** The cards with something to show. Asking to set something up is the job of the pages, not of the Painel. */
internal fun homeCards(media: Boolean, data: HomeCardData): List<HomeCard> = HomeCard.entries.filter { card ->
    when (card) {
        HomeCard.MEDIA -> media
        HomeCard.USAGE -> data.usage?.tools.orEmpty().any { it.windows.isNotEmpty() }
        HomeCard.NOTICES -> !data.notices?.history.isNullOrEmpty()
        HomeCard.HOMELAB -> data.homelab?.let { state ->
            state.server.status == HomelabServerStatus.READY || state.ci.any { it.status in KNOWN_CHECKS }
        } == true
    }
}

private val KNOWN_CHECKS = setOf(HomelabCiStatus.PASSED, HomelabCiStatus.FAILED, HomelabCiStatus.RUNNING)

/** Where the card goes after [HOME_CARD_MILLIS] without touch: back to the music while it plays, else the next one. */
internal fun nextHomeCard(current: Int, cards: List<HomeCard>, playing: Boolean): Int =
    if (playing && HomeCard.MEDIA in cards) cards.indexOf(HomeCard.MEDIA) else (current + 1) % cards.size

@Composable
internal fun HomeCardPager(
    cards: List<HomeCard>,
    data: HomeCardData,
    playing: Boolean,
    visible: Boolean,
    onOpenPage: (String) -> Unit,
    modifier: Modifier = Modifier,
    media: @Composable () -> Unit,
) {
    val pager = rememberPagerState { cards.size }
    val scope = rememberCoroutineScope()
    val reducedMotion = LocalPanelReducedMotion.current
    val currentCards by rememberUpdatedState(cards)
    var held by remember { mutableStateOf(false) }
    suspend fun goTo(page: Int) = if (reducedMotion || !visible) pager.scrollToPage(page) else pager.animateScrollToPage(page)

    // Each move runs in [scope]: an effect that restarts halfway must not leave the pager between two cards.
    LaunchedEffect(playing) {
        if (playing && !held) scope.launch { goTo(currentCards.indexOf(HomeCard.MEDIA).coerceAtLeast(0)) }
    }
    // A finger or a change in the music restarts the wait, and nothing turns while nobody can see it.
    LaunchedEffect(visible, held, playing) {
        if (!visible) pager.scrollToPage(pager.currentPage)
        while (visible && !held) {
            delay(HOME_CARD_MILLIS)
            val next = nextHomeCard(pager.currentPage, currentCards, playing)
            if (next != pager.currentPage) scope.launch { goTo(next) }.join()
        }
    }
    Box(
        modifier.pointerInput(Unit) {
            awaitPointerEventScope {
                while (true) held = awaitPointerEvent(PointerEventPass.Initial).changes.any { it.pressed }
            }
        },
    ) {
        // The key keeps the same card in place when another one appears or leaves.
        VerticalPager(pager, Modifier.fillMaxSize(), key = { cards.getOrNull(it)?.name ?: it }) { page ->
            val card = cards.getOrNull(page) ?: return@VerticalPager
            if (card == HomeCard.MEDIA) media() else CardPage(card, data) { card.pageKey?.let(onOpenPage) }
        }
        if (cards.size > 1) Dots(cards, pager, Modifier.align(Alignment.CenterEnd).padding(end = 9.dp))
    }
}

@Composable
private fun Dots(cards: List<HomeCard>, pager: PagerState, modifier: Modifier) {
    val current = pager.currentPage.coerceIn(cards.indices)
    val position = stringResource(R.string.home_card_position, stringResource(cards[current].label), current + 1, cards.size)
    Column(modifier.semantics { contentDescription = position }, verticalArrangement = Arrangement.spacedBy(6.dp)) {
        cards.indices.forEach { Box(Modifier.size(6.dp).background(if (it == current) PanelAccent else PanelOutline, CircleShape)) }
    }
}

@Composable
private fun CardPage(card: HomeCard, data: HomeCardData, onClick: () -> Unit) = Column(
    Modifier.fillMaxSize().clickable(onClick = onClick).padding(start = 24.dp, top = 20.dp, end = 24.dp, bottom = 14.dp),
    verticalArrangement = Arrangement.spacedBy(14.dp),
) {
    Text(stringResource(card.label), style = PanelType.label, color = PanelTextMuted)
    when (card) {
        HomeCard.MEDIA -> Unit
        HomeCard.USAGE -> data.usage?.let { Usage(it) }
        HomeCard.NOTICES -> data.notices?.let { Notices(it) }
        HomeCard.HOMELAB -> data.homelab?.let { Homelab(it, data.nowMillis) }
    }
}

@Composable
private fun Usage(usage: AiUsageStateMessage) = usage.tools.filter { it.windows.isNotEmpty() }.forEach { tool ->
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Text(stringResource(if (tool.tool == AiUsageTool.CLAUDE) R.string.usage_claude else R.string.usage_codex),
            style = PanelType.cardTitle, color = PanelText)
        tool.windows.forEach { Window(it) }
    }
}

@Composable
private fun Window(window: AiUsageWindow) = Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
    Row {
        Text(windowName(window.minutes), Modifier.weight(1f), style = PanelType.body, color = PanelTextMuted)
        Text(
            if (window.renewed) stringResource(R.string.home_usage_renewed) else stringResource(R.string.home_usage_used, window.usedPercent),
            style = PanelType.value, color = PanelText,
        )
    }
    val shape = RoundedCornerShape(PanelRadius.pill)
    Box(Modifier.fillMaxWidth().height(6.dp).clip(shape).background(PanelSurfaceElevated)) {
        if (!window.renewed) Box(
            Modifier.fillMaxWidth(window.usedPercent / 100f).fillMaxHeight().clip(shape)
                .background(if (window.usedPercent >= ALMOST_FULL_PERCENT) PanelWarning else PanelAccent),
        )
    }
}

@Composable
private fun Notices(state: LocalIntegrationsState) = state.history.take(MAX_NOTICES).forEach { item ->
    Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        PanelIcon(levelIconRes(item.notice.level), null, tint = levelColor(item.notice.level))
        Column(Modifier.weight(1f)) {
            Text(item.notice.title, style = PanelType.value, color = PanelText, maxLines = 1, overflow = TextOverflow.Ellipsis)
            Text(item.notice.text, style = PanelType.body, color = PanelTextMuted, maxLines = 2, overflow = TextOverflow.Ellipsis)
            Text(relativeAge(state.now - item.receivedAt), style = PanelType.caption, color = PanelTextMuted)
        }
    }
}

@Composable
private fun Homelab(state: HomelabStateMessage, nowMillis: Long) {
    val server = state.server
    if (server.status == HomelabServerStatus.READY) {
        Column {
            Text(
                if (server.total == 0) stringResource(R.string.homelab_no_containers)
                else stringResource(R.string.homelab_running, server.running, server.total),
                style = PanelType.numeralS, color = PanelText,
            )
            server.readAtUnixSeconds?.let {
                Text(stringResource(R.string.usage_read_at, moment(it, nowMillis)), style = PanelType.caption, color = PanelTextMuted)
            }
        }
        val alerts = server.alerts.orEmpty().take(MAX_ATTENTION)
        val problems = server.containers.filter { it.state == HomelabContainerState.PROBLEM }.take(MAX_ATTENTION)
        when {
            // Zelador usually raises the alert because of the container: one of the two is enough here.
            alerts.isNotEmpty() -> alerts.forEach { Alert(it, maxLines = 1) }
            problems.isNotEmpty() -> problems.forEach { Container(it) }
            server.alerts != null -> Text(stringResource(R.string.homelab_no_alerts), style = PanelType.body, color = PanelTextMuted)
        }
    }
    state.ci.filter { it.status in KNOWN_CHECKS }.forEach { ci ->
        val (color, label) = ciLook(ci.status)
        DotRow(color) {
            Column(Modifier.weight(1f)) {
                Text(ci.repository.substringAfter('/'), style = PanelType.value, color = PanelText, maxLines = 1, overflow = TextOverflow.Ellipsis)
                Text(stringResource(label), style = PanelType.caption, color = PanelTextMuted)
            }
        }
    }
}
