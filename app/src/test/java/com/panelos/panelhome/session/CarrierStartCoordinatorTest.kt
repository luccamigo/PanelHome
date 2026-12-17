package com.panelos.panelhome.session

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** The Service start decision, without a device: the cable path with no pairing, and Wi-Fi problems that must not touch it. */
class CarrierStartCoordinatorTest {
    private val events = mutableListOf<String>()

    private fun coordinator(restore: (suspend () -> Unit)?) = CarrierStartCoordinator<String>(
        scope = CoroutineScope(Dispatchers.Unconfined),
        restoreWifi = restore,
        selectCable = { events += "cable:$it" },
        afterStart = { events += "after:$it" },
    )

    @Test fun withoutAPairingTheCablePathRunsExactlyOncePerStart() {
        val c = coordinator { events += "restored" }
        c.start("start-1")
        assertEquals(listOf("restored", "cable:start-1", "after:start-1"), events)
        c.start("start-2")
        assertEquals("later starts reuse the decision", listOf("restored", "cable:start-1", "after:start-1", "cable:start-2", "after:start-2"), events)
    }

    @Test fun whenWifiIsUnavailableAtAllTheCableStillRuns() {
        coordinator(null).start("s")
        assertEquals(listOf("cable:s", "after:s"), events)
    }

    @Test fun aWifiRestoreThatThrowsFallsBackToTheCable() {
        coordinator { throw IllegalStateException("Keystore unavailable") }.start("s")
        assertEquals(listOf("cable:s", "after:s"), events)
    }

    @Test fun startsThatArriveWhileRestoringAreHandledInOrderAfterIt() {
        val gate = CompletableDeferred<Unit>()
        val c = coordinator { gate.await() }
        c.start("first"); c.start("second")
        assertTrue(events.isEmpty())
        gate.complete(Unit)
        assertEquals(listOf("cable:first", "after:first", "cable:second", "after:second"), events)
    }
}