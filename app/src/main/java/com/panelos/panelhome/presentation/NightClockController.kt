package com.panelos.panelhome.presentation

import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.model.PanelMode

/**
 * Turns the panel into a dim clock at night: inside the hours the user chose, after [IDLE_MILLIS]
 * without touch. Any touch, the end of the hours, or something that needs the panel ends it.
 */
internal class NightClockController(
    private val now: () -> Long,
    private val localHour: () -> Int,
    private val onChanged: (Boolean) -> Unit,
) {
    private var active = false
    private var screenOn = false
    private var touching = false
    private var lastTouch = now()

    fun setScreenOn(on: Boolean) {
        screenOn = on
        // Waking the screen or coming back to the app counts as use.
        if (on) lastTouch = now() else touching = false
    }

    fun setTouchActive(touchActive: Boolean) {
        touching = touchActive
        lastTouch = now()
        // On release, so a tap on a notice or a permission request still reaches its button.
        if (!touchActive) set(false)
    }

    fun tick(ui: PanelUiState) {
        if (touching) return
        // Someone pressed Back or opened another screen: that is use as well.
        if (active && ui.mode != PanelMode.AMBIENT) lastTouch = now()
        set(
            screenOn && now() - lastTouch >= IDLE_MILLIS && inHours(ui.monitoring.preferences) && !pcInUse(ui) &&
                ui.mode != PanelMode.DESKTOP && (active || ui.integrations.permission == null),
        )
    }

    private fun inHours(preferences: MonitoringPreferences): Boolean {
        if (!preferences.nightClock) return false
        val from = preferences.nightClockFrom
        val to = preferences.nightClockTo
        val hour = localHour()
        return if (from < to) hour in from until to else hour >= from || hour < to
    }

    /** A game or a call keeps its page on screen, as the automatic page change promises. */
    private fun pcInUse(ui: PanelUiState): Boolean {
        val pc = ui.pcContext.state?.takeIf { ui.connectionStatus == ConnectionStatus.CONNECTED } ?: return false
        val preferences = ui.monitoring.preferences
        return (preferences.openOnGame && pc.game != null) || (preferences.openOnCall && pc.call != null)
    }

    private fun set(value: Boolean) {
        if (active == value) return
        active = value
        onChanged(value)
    }

    companion object {
        const val IDLE_MILLIS = 5 * 60_000L
    }
}
