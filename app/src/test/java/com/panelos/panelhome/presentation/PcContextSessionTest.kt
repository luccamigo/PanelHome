package com.panelos.panelhome.presentation

import com.panelos.panelhome.data.connection.PanelConnectionEvent
import com.panelos.panelhome.domain.protocol.PanelProtocol
import com.panelos.panelhome.domain.protocol.PcContextStateMessage
import org.junit.Assert.assertEquals
import org.junit.Test

/** What the PC says is going on, through the real coordinator. */
internal class PcContextSessionTest : PanelSessionTestFixture() {
    private val game = PcContextStateMessage(game = "cs2")

    private fun connect(features: Set<String>) = connection.emit(PanelConnectionEvent.Connected(1L, "DEV-PC", features))

    private fun context() = coordinator.uiState.value.pcContext

    @Test
    fun anOlderPcSaysNothing() {
        connect(setOf(PanelProtocol.FEATURE_VOLUME))
        connection.emit(PanelConnectionEvent.PcContextReceived(game))
        assertEquals(PcContextUiState(), context())
    }

    @Test
    fun theSituationIsUnknownWhileDisconnected() {
        connect(setOf(PanelProtocol.FEATURE_PC_CONTEXT))
        connection.emit(PanelConnectionEvent.PcContextReceived(game))
        assertEquals(PcContextUiState(true, game), context())
        connection.emit(PanelConnectionEvent.Disconnected)
        assertEquals(PcContextUiState(true), context())
    }
}
