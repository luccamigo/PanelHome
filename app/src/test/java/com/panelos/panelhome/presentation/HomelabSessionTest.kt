package com.panelos.panelhome.presentation

import com.panelos.panelhome.data.connection.PanelConnectionEvent
import com.panelos.panelhome.domain.protocol.HomelabServer
import com.panelos.panelhome.domain.protocol.HomelabServerStatus
import com.panelos.panelhome.domain.protocol.HomelabStateMessage
import com.panelos.panelhome.domain.protocol.PanelProtocol
import org.junit.Assert.assertEquals
import org.junit.Test

/** The Homelab page through the real coordinator. */
internal class HomelabSessionTest : PanelSessionTestFixture() {
    private val state = HomelabStateMessage(HomelabServer(HomelabServerStatus.WAITING))

    private fun connect(feature: String) = connection.emit(PanelConnectionEvent.Connected(1L, "DEV-PC", setOf(feature)))
    private fun page() = coordinator.uiState.value.homelab

    @Test
    fun anOlderPcHasNoHomelabPage() {
        connect(PanelProtocol.FEATURE_VOLUME)
        connection.emit(PanelConnectionEvent.HomelabStateReceived(state))
        assertEquals(HomelabUiState(), page())
    }

    @Test
    fun theReadingGoesAwayWithTheConnectionAndThePageStays() {
        connect(PanelProtocol.FEATURE_HOMELAB)
        connection.emit(PanelConnectionEvent.HomelabStateReceived(state))
        assertEquals(HomelabUiState(negotiated = true, state = state), page())
        connection.emit(PanelConnectionEvent.Disconnected)
        assertEquals(HomelabUiState(negotiated = true), page())
        connection.emit(PanelConnectionEvent.HomelabStateReceived(state))
        assertEquals(HomelabUiState(negotiated = true), page())
    }
}
