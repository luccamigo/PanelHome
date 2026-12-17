package com.panelos.panelhome.session

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.launch

/**
 * Reads, once per Service start, whether Wi-Fi is allowed before the cable is selected, without ever blocking the main
 * thread on the Keystore and without letting a Wi-Fi problem take the cable down: if that fails or throws, the cable path
 * runs exactly as it did before Wi-Fi existed. Start requests that arrive in the meantime are kept and handled, in order,
 * after it.
 */
internal class CarrierStartCoordinator<R>(
    private val scope: CoroutineScope,
    /** Null when Wi-Fi is unavailable (no Keystore). */
    private val restoreWifi: (suspend () -> Unit)?,
    /** The cable/ADB selection. It always runs: Wi-Fi only starts when the cable then reports that it is idle. */
    private val selectCable: (R) -> Unit,
    /** Anything every start does regardless of the carrier. */
    private val afterStart: (R) -> Unit,
    private val log: (String) -> Unit = {},
) {
    private var restored = false
    private val waiting = ArrayList<R>()

    private var restoring = false

    fun start(request: R) {
        if (restoring) { waiting += request; return }
        if (restored) { handle(request); return }
        restored = true
        restoring = true
        waiting += request
        scope.launch {
            try { restoreWifi?.invoke() } catch (error: Exception) {
                log("Wi-Fi restore failed, using the cable: ${error::class.java.simpleName}")
            }
            restoring = false
            val pending = waiting.toList(); waiting.clear()
            pending.forEach(::handle)
        }
    }

    private fun handle(request: R) {
        selectCable(request)
        afterStart(request)
    }
}