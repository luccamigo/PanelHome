package com.panelos.panelhome.presentation

import com.panelos.panelhome.data.mock.MockPanelData
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.model.PanelMode
import com.panelos.panelhome.domain.protocol.AiUsageStateMessage
import com.panelos.panelhome.domain.protocol.AiUsageStatus
import com.panelos.panelhome.domain.protocol.AiUsageTool
import com.panelos.panelhome.domain.protocol.AiUsageToolState
import com.panelos.panelhome.domain.protocol.AiUsageWindow
import com.panelos.panelhome.domain.protocol.LocalNotice
import com.panelos.panelhome.domain.protocol.PcContextStateMessage
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class PageRulesControllerTest {
    private var now = 1_000_000L
    private var rules = PageRulesState()
    private val controller = PageRulesController({ now }) { rules = it }
    private val pages = setOf("home", "games", "code", "computer", "notices", "audio", "usage")
    private var page = "home"
    private var ui = PanelUiState(
        mode = PanelMode.DASHBOARD, panelData = MockPanelData.initial, connectionStatus = ConnectionStatus.CONNECTED,
        aiUsage = AiUsageUiState(negotiated = true), pcContext = PcContextUiState(true, PcContextStateMessage()),
    )

    init {
        controller.setScreenOn(true)
        show("home")
    }

    private fun show(key: String) { page = key; controller.pageShown(key, pages, true) }

    /** Runs the clock and does what the screen does: goes where the controller says. */
    private fun run(seconds: Int) = repeat(seconds * 10) {
        now += 100
        controller.tick(ui)
        rules.jump?.let { show(it.pageKey) }
    }

    private fun pc(game: String? = null, call: String? = null) { ui = ui.copy(pcContext = PcContextUiState(true, PcContextStateMessage(game, call))) }
    /** The Atalhos page "games" or "code", linked to a program in front. */
    private fun program(page: String?, game: String? = null) {
        ui = ui.copy(pcContext = PcContextUiState(true, PcContextStateMessage(game, page = page, program = page?.let { "$it.exe" })))
    }
    private fun touch(active: Boolean) { ui = ui.copy(integrations = ui.integrations.copy(touchActive = active)) }
    private fun prefer(change: MonitoringPreferences.() -> MonitoringPreferences) {
        ui = ui.copy(monitoring = ui.monitoring.copy(preferences = ui.monitoring.preferences.change()))
    }
    private fun notice(id: String, level: String) {
        val notice = LocalNotice(id, "Backup", "Falhou", level, null, null, 5, 1, 2)
        ui = ui.copy(integrations = ui.integrations.copy(history = listOf(NoticeUi(notice, now, now + 600_000)) + ui.integrations.history))
    }
    private fun usage(percent: Int, renewed: Boolean = false) {
        ui = ui.copy(aiUsage = AiUsageUiState(true, AiUsageStateMessage(listOf(
            AiUsageToolState(AiUsageTool.CLAUDE, AiUsageStatus.READY, 1, 1, listOf(AiUsageWindow(300, percent, 2, renewed)))))))
    }

    @Test
    fun aGameOpensComputadorAfterTheCountdownAndGoesBackWhenItCloses() {
        show("games")
        pc(game = "cs2")
        run(1)
        assertEquals(PageRulePrompt(PageRule.GAME, "computer", "cs2", 5), rules.prompt)
        assertEquals("games", page)
        run(5)
        assertEquals("computer", page)
        assertNull(rules.prompt)
        run(600)
        assertEquals("computer", page)
        pc()
        run(1)
        assertEquals("games", page)
    }

    @Test
    fun stayingIsRememberedUntilTheSituationEnds() {
        pc(game = "cs2")
        run(1)
        controller.dismiss()
        run(60)
        assertEquals("home", page)
        assertNull(rules.prompt)
        pc(); run(1)
        pc(game = "cs2"); run(1)
        assertEquals(PageRule.GAME, rules.prompt?.rule)
    }

    @Test
    fun goingNowDoesNotWait() {
        pc(call = "Discord")
        run(1)
        controller.accept()
        run(1)
        assertEquals("audio", page)
    }

    @Test
    fun nothingMovesWithinFiveSecondsOfATouch() {
        touch(true)
        pc(game = "cs2")
        run(30)
        assertNull(rules.prompt)
        touch(false); run(3)
        touch(true); run(1); touch(false)
        run(4)
        assertEquals("home", page)
        run(2)
        assertEquals("computer", page)
        touch(true); pc(); run(1); touch(false)
        run(4)
        assertEquals("computer", page)
        run(1)
        assertEquals("home", page)
    }

    @Test
    fun changingPageByHandCancelsTheWayBack() {
        pc(game = "cs2"); run(6)
        show("notices")
        pc(); run(60)
        assertEquals("notices", page)
    }

    @Test
    fun aCallDuringAGameReturnsToTheGameAndThenToTheStart() {
        pc(game = "cs2"); run(6)
        pc(game = "cs2", call = "Discord"); run(6)
        assertEquals("audio", page)
        pc(game = "cs2"); run(1)
        assertEquals("computer", page)
        pc(); run(1)
        assertEquals("home", page)
    }

    @Test
    fun aGameAndACallFoundTogetherAskOnce() {
        pc(game = "cs2", call = "Discord"); run(6)
        assertEquals("audio", page)
        run(30)
        assertEquals("audio", page)
        pc(game = "cs2"); run(1)
        assertEquals("computer", page)
    }

    @Test
    fun onlyAnImportantNoticeOpensAvisosForAMinute() {
        notice("1", "info"); run(6)
        assertEquals("home", page)
        notice("2", "error"); run(6)
        assertEquals("notices", page)
        run(50)
        assertEquals("notices", page)
        run(11)
        assertEquals("home", page)
        assertNull(rules.prompt)
    }

    @Test
    fun aHighQuotaShowsUsoOnceUntilItDrops() {
        usage(90); run(6)
        assertEquals("home", page)
        usage(91); run(6)
        assertEquals("usage", page)
        run(61)
        assertEquals("home", page)
        usage(97); run(60)
        assertEquals("home", page)
        usage(97, renewed = true); run(1)
        usage(95); run(6)
        assertEquals("usage", page)
    }

    @Test
    fun aRuleTurnedOffOrAHiddenPageDoesNothing() {
        prefer { copy(openOnGame = false) }
        pc(game = "cs2"); run(10)
        assertEquals("home", page)
        prefer { copy(openOnGame = true) }
        controller.pageShown("home", pages - "computer", true); run(10)
        assertEquals("home", page)
        controller.pageShown("home", pages, true); run(6)
        assertEquals("computer", page)
    }

    @Test
    fun nothingHappensUnderSettingsOrWithTheScreenOff() {
        pc(game = "cs2")
        controller.pageShown(null, pages, true); run(10)
        assertNull(rules.prompt)
        show("home"); controller.setScreenOn(false); run(10)
        assertNull(rules.prompt)
        controller.setScreenOn(true); run(6)
        assertEquals("computer", page)
    }

    @Test
    fun aShortDisconnectionNeitherEndsNorRepeatsTheGame() {
        pc(game = "cs2"); run(6)
        ui = ui.copy(connectionStatus = ConnectionStatus.DISCONNECTED, pcContext = PcContextUiState(true)); run(20)
        assertEquals("computer", page)
        ui = ui.copy(connectionStatus = ConnectionStatus.CONNECTED); run(5)
        assertEquals("computer", page)
        pc(game = "cs2"); run(10)
        assertEquals("computer", page)
        pc(); run(1)
        assertEquals("home", page)
    }

    @Test
    fun alreadyOnThePageNothingIsAskedAndNothingGoesBack() {
        show("computer")
        pc(game = "cs2"); run(10)
        assertNull(rules.prompt)
        pc(); run(10)
        assertEquals("computer", page)
    }

    @Test
    fun aProgramOpensItsOwnPageAndGoesBackWhenItLeavesTheFront() {
        program("code"); run(1)
        assertEquals(PageRulePrompt(PageRule.PROGRAM, "code", "code.exe", 5), rules.prompt)
        run(5)
        assertEquals("code", page)
        program("games"); run(6)
        assertEquals("games", page)
        program(null); run(1)
        assertEquals("home", page)
    }

    @Test
    fun aRefusedProgramDoesNotAskAtEveryWindowChange() {
        program("code"); run(1)
        controller.dismiss()
        repeat(5) { program(null); run(12); program("code"); run(12) }
        assertNull(rules.prompt)
        assertEquals("home", page)
        program("games"); run(1)
        assertEquals("games", rules.prompt?.pageKey)
        program(null); run(30 * 60)
        program("code"); run(6)
        assertEquals("code", page)
    }

    @Test
    fun aProgramUsedDuringAGameReturnsToTheGame() {
        program(null, game = "cs2"); run(6)
        program("code", game = "cs2"); run(6)
        assertEquals("code", page)
        program(null, game = "cs2"); run(1)
        assertEquals("computer", page)
        program(null); run(1)
        assertEquals("home", page)
    }

    @Test
    fun aDeletedPageOrARuleTurnedOffIsIgnored() {
        program("gone"); run(10)
        assertEquals("home", page)
        prefer { copy(openOnProgram = false) }
        program("code"); run(10)
        assertNull(rules.prompt)
        assertEquals("home", page)
    }

    @Test
    fun aJumpTheScreenDidNotTakeExpires() {
        pc(game = "cs2")
        repeat(62) { now += 100; controller.tick(ui) }
        assertEquals("computer", rules.jump?.pageKey)
        repeat(30) { now += 100; controller.tick(ui) }
        assertNull(rules.jump)
    }
}
