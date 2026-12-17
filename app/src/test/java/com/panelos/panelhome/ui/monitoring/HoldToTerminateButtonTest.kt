package com.panelos.panelhome.ui.monitoring

import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.test.TouchInjectionScope
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.performTouchInput
import com.panelos.panelhome.ui.theme.PanelHomeTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35])
class HoldToTerminateButtonTest {
    @get:Rule val compose = createComposeRule()

    @Test fun `holding for the full time confirms exactly once`() =
        confirmations(1) { down(center); advanceEventTime(3_000); move(); up() }

    @Test fun `a tap does nothing`() =
        confirmations(0) { down(center); advanceEventTime(80); up() }

    @Test fun `releasing just before the end does nothing`() =
        confirmations(0) { down(center); advanceEventTime(HOLD_TO_TERMINATE_MILLIS - 100); up() }

    @Test fun `sliding the finger away cancels even if it stays down`() =
        confirmations(0) {
            down(center)
            advanceEventTime(300)
            moveBy(Offset(0f, 40f * density))
            advanceEventTime(3_000)
            up()
        }

    @Test fun `a request in progress does not accept another hold`() =
        confirmations(0, sending = true) { down(center); advanceEventTime(3_000); up() }

    private fun confirmations(expected: Int, sending: Boolean = false, gesture: TouchInjectionScope.() -> Unit) {
        var count = 0
        compose.mainClock.autoAdvance = false
        compose.setContent { PanelHomeTheme { HoldToTerminateButton("editor", sending) { count++ } } }
        val label = if (sending) "Encerrando editor" else "Segure para encerrar editor"
        compose.onNodeWithContentDescription(label).performTouchInput(gesture)
        compose.mainClock.advanceTimeBy(500)
        compose.runOnIdle { assertEquals(expected, count) }
    }
}
