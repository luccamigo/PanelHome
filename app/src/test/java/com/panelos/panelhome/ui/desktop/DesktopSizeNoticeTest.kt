package com.panelos.panelhome.ui.desktop

import android.app.Application
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import com.panelos.panelhome.domain.model.DesktopSize
import com.panelos.panelhome.ui.theme.PanelHomeTheme
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class DesktopSizeNoticeTest {
    @get:Rule val compose = createComposeRule()

    @Test fun `same size is said briefly`() = shows(DesktopSize(1920, 1200, false), "Resolução: 1920 × 1200", 4_000)

    @Test fun `another size is said for longer`() =
        shows(DesktopSize(1280, 800, true), "Usando 1280 × 800, diferente do tamanho desta tela.", 8_000)

    private fun shows(size: DesktopSize, text: String, millis: Long) {
        compose.mainClock.autoAdvance = false
        compose.setContent { PanelHomeTheme { DesktopSizeNotice(size) } }
        compose.mainClock.advanceTimeBy(millis - 500)
        compose.onAllNodesWithText(text).assertCountEquals(1)
        compose.mainClock.advanceTimeBy(1_000)
        compose.onAllNodesWithText(text).assertCountEquals(0)
    }
}
