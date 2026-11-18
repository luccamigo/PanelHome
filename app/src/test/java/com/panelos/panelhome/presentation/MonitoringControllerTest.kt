package com.panelos.panelhome.presentation

import com.panelos.panelhome.domain.protocol.*
import org.junit.Assert.*
import org.junit.Test

class MonitoringControllerTest {
    private var now = 0L
    private val controller = MonitoringController(now = { now }, unixNow = { 1_800_000_000_000L + now })

    @Test fun oldHostDoesNotExposeNewPagesOrAcceptSamples() {
        controller.onConnected(emptySet())
        controller.applyTelemetry(TelemetryMessage(cpu = CpuTelemetry(usagePercent = 50.0)))
        assertFalse(controller.state.computerAvailable)
        assertFalse(controller.state.processesAvailable)
        assertTrue(controller.state.telemetry.isEmpty())
    }

    @Test fun historyRetainsNullSensorsAndGapAcrossReconnect() {
        controller.onConnected(setOf(PanelProtocol.FEATURE_COMPUTER_STATS))
        controller.applyTelemetry(TelemetryMessage(cpu = CpuTelemetry(usagePercent = 40.0)))
        now = 1_000
        controller.onDisconnected()
        now = 10_000
        controller.onConnected(setOf(PanelProtocol.FEATURE_COMPUTER_STATS))
        controller.applyTelemetry(TelemetryMessage(cpu = CpuTelemetry(usagePercent = 80.0)))
        assertEquals(listOf(40.0, null, 80.0), controller.state.telemetry.map { it.cpu })
        assertNull(controller.state.telemetry.last().gpu)
        assertEquals(10_000L, controller.state.telemetry.last().at)
    }

    @Test fun historyIsBoundedToFifteenMinutesInMemory() {
        controller.onConnected(setOf(PanelProtocol.FEATURE_COMPUTER_STATS))
        repeat(1_000) {
            now = it * 1_000L
            controller.applyTelemetry(TelemetryMessage())
        }
        assertTrue(controller.state.telemetry.size <= 902)
        assertTrue(controller.state.telemetry.first().at >= now - 900_000)
    }

    @Test fun orderStaysFrozenDuringTouchAndForTwoSecondsAfterIt() {
        controller.onConnected(setOf(PanelProtocol.FEATURE_PROCESSES))
        controller.applyProcesses(sample("a", "b"))
        controller.setInteracting(true)
        now = 2_000
        controller.applyProcesses(sample("b", "a"))
        assertEquals(listOf("a", "b"), names())
        assertEquals(2.0, controller.state.processRows.first().item.cpuPercent!!, 0.0)
        controller.setInteracting(false)
        now = 3_999
        controller.tick()
        assertTrue(controller.state.orderPaused)
        assertEquals(listOf("a", "b"), names())
        now = 4_000
        controller.tick()
        assertFalse(controller.state.orderPaused)
    }

    @Test fun changedRankNeedsTwoConsecutiveSamplesAndPidReuseGetsNewIdentity() {
        controller.onConnected(setOf(PanelProtocol.FEATURE_PROCESSES))
        controller.applyProcesses(sample("a", "b"))
        controller.applyProcesses(sample("b", "a"))
        assertEquals(listOf("a", "b"), names())
        controller.applyProcesses(sample("b", "a"))
        assertEquals(listOf("b", "a"), names())
        val first = controller.state.processRows.first().key
        controller.applyProcesses(sample("b", "a").let {
            it.copy(items = it.items.map { item -> item.copy(startTimeUtcTicks = 999) })
        })
        assertNotEquals(first, controller.state.processRows.first().key)
    }

    @Test fun optionsAreRememberedAndUnacknowledgedOldOrderingIsIgnored() {
        controller.onConnected(setOf(PanelProtocol.FEATURE_PROCESSES))
        controller.setPreferences(controller.state.preferences.copy(sort = ProcessSort.MEMORY, grouped = true))
        controller.applyProcesses(sample("a"))
        assertTrue(controller.state.processRows.isEmpty())
        controller.applyProcesses(sample("a").copy(sort = ProcessSort.MEMORY, grouped = true))
        assertEquals(listOf("a"), names())
        controller.onDisconnected()
        assertEquals(ProcessSort.MEMORY, controller.state.preferences.sort)
        assertEquals(listOf("a"), names())
    }

    @Test fun displayedOrderFollowsTheHostEvenWhenRowsJumpOrJitter() {
        controller.onConnected(setOf(PanelProtocol.FEATURE_PROCESSES))
        val letters = ('a'..'l').map { it.toString() }
        controller.applyProcesses(sample(*letters.toTypedArray()))
        assertEquals(letters, names())

        // A row far from where it was follows the host at once, no waiting for a second sample.
        val jumped = listOf("l") + letters.dropLast(1)
        controller.applyProcesses(sample(*jumped.toTypedArray()))
        assertEquals("l", names().first())
        assertEquals(letters.toSet(), names().toSet())

        // Whatever the host sends, two samples with the same order always show exactly that order.
        val random = java.util.Random(42)
        repeat(30) {
            val order = letters.shuffled(random)
            controller.applyProcesses(sample(*order.toTypedArray()))
            controller.applyProcesses(sample(*order.toTypedArray()))
            controller.applyProcesses(sample(*order.toTypedArray()))
            assertEquals(order, names())
        }
    }

    @Test fun nearTiesThatKeepSwappingNeverLeaveTheListOutOfOrderByMoreThanTwoSlots() {
        controller.onConnected(setOf(PanelProtocol.FEATURE_PROCESSES))
        val letters = ('a'..'h').map { it.toString() }
        controller.applyProcesses(sample(*letters.toTypedArray()))
        var order = letters
        repeat(20) { step ->
            // c and d trade places every sample (a CPU near-tie), a and b trade every other sample
            val swapped = order.toMutableList()
            java.util.Collections.swap(swapped, 2, 3)
            if (step % 2 == 0) java.util.Collections.swap(swapped, 0, 1)
            order = swapped
            controller.applyProcesses(sample(*order.toTypedArray()))
            val shown = names()
            assertEquals(order.toSet(), shown.toSet())
            order.forEachIndexed { host, name -> assertTrue("$name off by more than 2 slots", kotlin.math.abs(shown.indexOf(name) - host) <= 2) }
        }
    }

    private fun names() = controller.state.processRows.map { it.item.name }
    private fun sample(vararg names: String) = ProcessesMessage(
        sampledAtUnixMs = now,
        items = names.mapIndexed { index, name ->
            ProcessItem(name, pid = name.first().code, startTimeUtcTicks = 1, cpuPercent = 3.0 - index)
        },
    )
}
