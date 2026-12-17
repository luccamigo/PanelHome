package com.panelos.panelhome.presentation

import android.content.Context
import com.panelos.panelhome.domain.protocol.ProcessSort

internal class MonitoringPreferencesStore(context: Context) {
    private val preferences = context.applicationContext.getSharedPreferences("monitoring", Context.MODE_PRIVATE)

    fun read() = MonitoringPreferences(
        computerPage = preferences.getBoolean("computer_page", true),
        processesPage = preferences.getBoolean("processes_page", true),
        windowMinutes = preferences.getInt("window_minutes", 5).takeIf { it in listOf(1, 5, 15) } ?: 5,
        sort = if (preferences.getString("sort", "cpu") == "memory") ProcessSort.MEMORY else ProcessSort.CPU,
        grouped = preferences.getBoolean("grouped", false),
        noticesPage = preferences.getBoolean("notices_page", true),
        noticesOnDesktop = preferences.getBoolean("notices_on_desktop", true),
        permissionSound = preferences.getBoolean("permission_sound", false),
        audioPage = preferences.getBoolean("audio_page", true),
        usagePage = preferences.getBoolean("usage_page", true),
        homelabPage = preferences.getBoolean("homelab_page", true),
        openOnGame = preferences.getBoolean("open_on_game", true),
        openOnCall = preferences.getBoolean("open_on_call", true),
        openOnNotice = preferences.getBoolean("open_on_notice", true),
        openOnUsage = preferences.getBoolean("open_on_usage", true),
        openOnProgram = preferences.getBoolean("open_on_program", true),
        nightClock = preferences.getBoolean("night_clock", true),
        nightClockFrom = preferences.getInt("night_clock_from", 23).takeIf { it in 0..23 } ?: 23,
        nightClockTo = preferences.getInt("night_clock_to", 7).takeIf { it in 0..23 } ?: 7,
    )

    fun write(value: MonitoringPreferences) {
        preferences.edit().putBoolean("computer_page", value.computerPage)
            .putBoolean("processes_page", value.processesPage).putInt("window_minutes", value.windowMinutes)
            .putString("sort", value.sort.wireValue).putBoolean("grouped", value.grouped).apply()
        preferences.edit().putBoolean("notices_page", value.noticesPage)
            .putBoolean("notices_on_desktop", value.noticesOnDesktop).putBoolean("permission_sound", value.permissionSound)
            .putBoolean("audio_page", value.audioPage).putBoolean("usage_page", value.usagePage)
            .putBoolean("homelab_page", value.homelabPage)
            .putBoolean("open_on_game", value.openOnGame).putBoolean("open_on_call", value.openOnCall)
            .putBoolean("open_on_notice", value.openOnNotice).putBoolean("open_on_usage", value.openOnUsage)
            .putBoolean("open_on_program", value.openOnProgram)
            .putBoolean("night_clock", value.nightClock).putInt("night_clock_from", value.nightClockFrom)
            .putInt("night_clock_to", value.nightClockTo).apply()
    }
}
