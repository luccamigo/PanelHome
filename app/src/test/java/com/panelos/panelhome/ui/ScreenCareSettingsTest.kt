package com.panelos.panelhome.ui

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.material3.Surface
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import com.github.takahirom.roborazzi.captureRoboImage
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.data.mock.MockPanelData
import com.panelos.panelhome.power.PowerSettings
import com.panelos.panelhome.presentation.MonitoringPreferences
import com.panelos.panelhome.presentation.MonitoringState
import com.panelos.panelhome.ui.ambient.AmbientScreen
import com.panelos.panelhome.ui.ambient.NIGHT_WINDOW_BRIGHTNESS
import com.panelos.panelhome.ui.components.PanelDateTime
import com.panelos.panelhome.ui.settings.KioskSettingsModel
import com.panelos.panelhome.ui.settings.SettingsScreen
import com.panelos.panelhome.ui.theme.PanelBackground
import com.panelos.panelhome.ui.theme.PanelHomeTheme
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "pt-rBR-w960dp-h600dp-tvdpi")
class ScreenCareSettingsTest {
    @get:Rule
    val compose = createAndroidComposeRule<androidx.activity.ComponentActivity>()

    @Test
    fun theHoursFollowTheSwitchAndPinningShowsWhatAndroidSays() {
        var preferences by mutableStateOf(MonitoringPreferences())
        val asked = mutableListOf<Boolean>()
        compose.setContent {
            PanelHomeTheme {
                Surface(color = PanelBackground) {
                    SettingsScreen(ConnectionStatus.CONNECTED, "PC", PowerSettings(), true, {}, {}, {}, {}, {},
                        kiosk = KioskSettingsModel(false) { asked += it },
                        monitoring = MonitoringState(preferences = preferences), onMonitoringPreferences = { preferences = it })
                }
            }
        }
        compose.onNodeWithText("Prender o tablet no PanelOS").performScrollTo()
        val dir = File(System.getProperty("panel.screenshot.dir") ?: "src/test/screenshots").apply { mkdirs() }
        compose.onRoot().captureRoboImage(File(dir, "configuracoes-tela.png").path)
        compose.onNodeWithText("Prender o tablet no PanelOS").performClick()
        assertEquals(listOf(true), asked)
        compose.onNodeWithText("23:00").performClick()
        compose.onNodeWithText("22:00").performScrollTo().performClick()
        assertEquals(22, preferences.nightClockFrom)
        compose.onNodeWithText("Relógio escuro à noite").performScrollTo().performClick()
        compose.onNodeWithText("Começa às").assertDoesNotExist()
    }

    @Test
    fun theBrightnessFollowsTheNightAndComesBack() {
        var night by mutableStateOf<Float?>(NIGHT_WINDOW_BRIGHTNESS)
        fun brightness() = compose.runOnIdle { compose.activity.window.attributes.screenBrightness }
        val before = compose.activity.window.attributes.screenBrightness
        compose.setContent {
            PanelHomeTheme {
                night?.let { AmbientScreen(MockPanelData.initial, PanelDateTime("23:40", "quarta-feira, 16 de dezembro"), ConnectionStatus.CONNECTED, {}, brightness = it) }
            }
        }
        assertEquals(NIGHT_WINDOW_BRIGHTNESS, brightness(), 0f)
        compose.runOnIdle { night = 0.35f }
        assertEquals(0.35f, brightness(), 0f)
        compose.runOnIdle { night = null }
        assertEquals(before, brightness(), 0f)
    }
}
