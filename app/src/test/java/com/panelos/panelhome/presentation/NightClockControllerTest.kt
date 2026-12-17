package com.panelos.panelhome.presentation

import com.panelos.panelhome.data.mock.MockPanelData
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.model.PanelMode
import com.panelos.panelhome.domain.protocol.PcContextStateMessage
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class NightClockControllerTest {
    private var now = 1_000_000L
    private var hour = 23
    private var night = false
    private var ui = PanelUiState(PanelMode.DASHBOARD, MockPanelData.initial, ConnectionStatus.CONNECTED)
    private val controller = NightClockController({ now }, { hour }) {
        night = it
        ui = ui.copy(mode = if (it) PanelMode.AMBIENT else PanelMode.DASHBOARD)
    }

    init { controller.setScreenOn(true) }

    private fun run(seconds: Int) = repeat(seconds) { now += 1_000; controller.tick(ui) }
    private fun tap() { controller.setTouchActive(true); controller.setTouchActive(false) }
    private fun prefer(change: MonitoringPreferences.() -> MonitoringPreferences) {
        ui = ui.copy(monitoring = ui.monitoring.copy(preferences = ui.monitoring.preferences.change()))
    }
    private fun pc(game: String? = null, call: String? = null) { ui = ui.copy(pcContext = PcContextUiState(true, PcContextStateMessage(game, call))) }

    @Test
    fun startsAfterFiveMinutesWithoutTouchAndOneTapEndsIt() {
        run(200); tap(); run(299)
        assertFalse(night)
        run(1)
        assertTrue(night)
        run(3_600)
        assertTrue(night)
        tap()
        assertFalse(night)
        run(299)
        assertFalse(night)
        run(1)
        assertTrue(night)
    }

    @Test
    fun aFingerHeldDownIsNotIdleAndTheClockLeavesOnlyWhenItLifts() {
        controller.setTouchActive(true); run(900)
        assertFalse(night)
        controller.setTouchActive(false); run(300)
        assertTrue(night)
        controller.setTouchActive(true); run(1)
        assertTrue(night)
        controller.setTouchActive(false)
        assertFalse(night)
    }

    @Test
    fun onlyTheChosenHoursCountAndTheirEndBringsThePanelBack() {
        hour = 22; run(600)
        assertFalse(night)
        hour = 6; run(1)
        assertTrue(night)
        hour = 7; run(1)
        assertFalse(night)
        prefer { copy(nightClockFrom = 1, nightClockTo = 5) }
        val on = (0..23).filter { hour = it; run(1); night }
        assertEquals(listOf(1, 2, 3, 4), on)
        prefer { copy(nightClockFrom = 8, nightClockTo = 8) }; run(1)
        assertTrue(night)
        prefer { copy(nightClock = false) }; run(1)
        assertFalse(night)
    }

    @Test
    fun aGameOrACallKeepsThePanelUnlessItsRuleIsOff() {
        pc(game = "Counter-Strike 2"); run(600)
        assertFalse(night)
        pc(); run(1)
        assertTrue(night)
        pc(call = "Discord"); run(1)
        assertFalse(night)
        prefer { copy(openOnCall = false) }; run(1)
        assertTrue(night)
        pc(game = "Counter-Strike 2"); ui = ui.copy(connectionStatus = ConnectionStatus.DISCONNECTED); run(1)
        assertTrue(night)
    }

    @Test
    fun desktopAndAHiddenScreenNeverStartIt() {
        ui = ui.copy(mode = PanelMode.DESKTOP); run(600)
        assertFalse(night)
        ui = ui.copy(mode = PanelMode.SETTINGS); controller.setScreenOn(false); run(600)
        assertFalse(night)
        controller.setScreenOn(true); run(299)
        assertFalse(night)
        run(1)
        assertTrue(night)
    }

    @Test
    fun leavingByBackWaitsFiveMinutesAgain() {
        run(300)
        assertTrue(night)
        ui = ui.copy(mode = PanelMode.DASHBOARD); run(1)
        assertFalse(night)
        run(298)
        assertFalse(night)
        run(2)
        assertTrue(night)
    }
}
