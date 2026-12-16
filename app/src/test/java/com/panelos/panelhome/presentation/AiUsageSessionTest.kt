package com.panelos.panelhome.presentation

import com.panelos.panelhome.data.connection.PanelConnectionEvent
import com.panelos.panelhome.domain.protocol.AiUsageStateMessage
import com.panelos.panelhome.domain.protocol.AiUsageStatus
import com.panelos.panelhome.domain.protocol.AiUsageTool
import com.panelos.panelhome.domain.protocol.AiUsageToolState
import com.panelos.panelhome.domain.protocol.PanelProtocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** The Uso page through the real coordinator. */
internal class AiUsageSessionTest : PanelSessionTestFixture() {
    private val usage = AiUsageStateMessage(listOf(AiUsageToolState(AiUsageTool.CODEX, AiUsageStatus.WAITING, 1)))

    private fun connect(features: Set<String> = setOf(PanelProtocol.FEATURE_AI_USAGE)) =
        connection.emit(PanelConnectionEvent.Connected(1L, "DEV-PC", features))

    private fun page() = coordinator.uiState.value.aiUsage

    @Test
    fun anOlderPcHasNoUsagePage() {
        connect(setOf(PanelProtocol.FEATURE_VOLUME))
        connection.emit(PanelConnectionEvent.AiUsageStateReceived(usage))
        assertEquals(AiUsageUiState(), page())
    }

    @Test
    fun theReadingGoesAwayWithTheConnectionAndThePageStays() {
        connect()
        connection.emit(PanelConnectionEvent.AiUsageStateReceived(usage))
        assertEquals(AiUsageUiState(negotiated = true, usage = usage), page())
        connection.emit(PanelConnectionEvent.Disconnected)
        assertEquals(AiUsageUiState(negotiated = true), page())
        // A late message of the closed session draws nothing.
        connection.emit(PanelConnectionEvent.AiUsageStateReceived(usage))
        assertNull(page().usage)
        connect()
        assertEquals(AiUsageUiState(negotiated = true), page())
    }
}
