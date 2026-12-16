package com.panelos.panelhome.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.size
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.unit.dp
import com.github.takahirom.roborazzi.captureRoboImage
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.protocol.AiUsageStateMessage
import com.panelos.panelhome.domain.protocol.AiUsageStatus
import com.panelos.panelhome.domain.protocol.AiUsageTool
import com.panelos.panelhome.domain.protocol.AiUsageToolState
import com.panelos.panelhome.domain.protocol.AiUsageWindow
import com.panelos.panelhome.ui.home.HomeLayout
import com.panelos.panelhome.ui.home.PageTitle
import com.panelos.panelhome.ui.home.PanelHomePager
import com.panelos.panelhome.ui.theme.PanelBackground
import com.panelos.panelhome.ui.theme.PanelHomeTheme
import com.panelos.panelhome.ui.usage.UsageScreen
import java.io.File
import java.util.TimeZone
import org.junit.After
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

/** The Uso page at the tablet size, inside the real carousel, with made-up numbers. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "pt-rBR-w960dp-h600dp-tvdpi")
class UsageScreenTest {
    @get:Rule
    val compose = createAndroidComposeRule<androidx.activity.ComponentActivity>()

    private val zone = TimeZone.getDefault()
    private val now = 1_797_433_800L

    @Before
    fun fixTheClock() {
        TimeZone.setDefault(TimeZone.getTimeZone("America/Sao_Paulo"))
    }

    @After
    fun restoreTheClock() {
        TimeZone.setDefault(zone)
    }

    private fun show(usage: AiUsageStateMessage?, status: ConnectionStatus = ConnectionStatus.CONNECTED) {
        val layout = HomeLayout(2, hasComputer = true, hasAlerts = true, hasMedia = true, hasAudio = true, hasUsage = true)
        compose.setContent {
            PanelHomeTheme {
                Box(Modifier.size(960.dp, 600.dp).background(PanelBackground)) {
                    PanelHomePager(layout, status, {}, {}, requestedPage = layout.usagePage,
                        topBarStart = { PageTitle("Uso") }) { page, visible ->
                        if (page == layout.usagePage && visible) UsageScreen(usage, status, now * 1000, {}, {})
                    }
                }
            }
        }
        compose.waitForIdle()
    }

    private fun shot(name: String) {
        val dir = File(System.getProperty("panel.screenshot.dir") ?: "src/test/screenshots").apply { mkdirs() }
        compose.onRoot().captureRoboImage(File(dir, "$name.png").path)
    }

    private fun ready(tool: AiUsageTool, sessions: Int, readAt: Long, vararg windows: AiUsageWindow) =
        AiUsageToolState(tool, AiUsageStatus.READY, sessions, readAt, windows.toList())

    @Test
    fun eachWindowSaysHowMuchIsUsedAndWhenItRenews() {
        show(AiUsageStateMessage(listOf(
            ready(AiUsageTool.CODEX, 1, now - 600, AiUsageWindow(300, 19, now + 3 * 3600, false), AiUsageWindow(10_080, 62, now + 4 * 86_400, false)),
            ready(AiUsageTool.CLAUDE, 2, now - 86_400, AiUsageWindow(300, 88, now - 3600, true), AiUsageWindow(10_080, 93, now + 86_400, false)),
        )))
        shot("uso")
        compose.onNodeWithText("19% usado").assertIsDisplayed()
        compose.onNodeWithText("Renova hoje às", substring = true).assertIsDisplayed()
        compose.onNodeWithText("Renova dom., 20/12 às 12:10").assertIsDisplayed()
        compose.onNodeWithText("Renova amanhã às", substring = true).assertIsDisplayed()
        compose.onNodeWithText("Lido ontem às", substring = true).assertIsDisplayed()
        compose.onNodeWithText("2 sessões ativas").assertIsDisplayed()
        // The old percentage of a renewed window would be a lie.
        compose.onNodeWithText("Janela renovada").assertIsDisplayed()
        compose.onAllNodesWithText("88% usado").assertCountEquals(0)
    }

    @Test
    fun withoutAReadingThePageSaysWhatToDo() {
        show(AiUsageStateMessage(listOf(
            AiUsageToolState(AiUsageTool.CODEX, AiUsageStatus.WAITING), AiUsageToolState(AiUsageTool.CLAUDE, AiUsageStatus.OFF),
        )))
        shot("uso-sem-leitura")
        compose.onNodeWithText("Ainda sem leitura.", substring = true).assertIsDisplayed()
        compose.onNodeWithText("Control Center", substring = true).assertIsDisplayed()
    }

    @Test
    fun withoutThePcNoNumberStays() {
        show(null, ConnectionStatus.DISCONNECTED)
        shot("uso-desconectado")
        compose.onAllNodesWithText("Aparece quando o PC conectar.").assertCountEquals(2)
    }
}
