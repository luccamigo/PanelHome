package com.panelos.panelhome.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performClick
import androidx.compose.ui.unit.dp
import com.github.takahirom.roborazzi.captureRoboImage
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.presentation.PageRule
import com.panelos.panelhome.presentation.PageRulePrompt
import com.panelos.panelhome.ui.home.HomeLayout
import com.panelos.panelhome.ui.home.PanelHomePager
import com.panelos.panelhome.ui.integrations.PageRulePromptCard
import com.panelos.panelhome.ui.theme.PanelBackground
import com.panelos.panelhome.ui.theme.PanelHomeTheme
import com.panelos.panelhome.ui.theme.PanelSize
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
class PageRulePromptScreenTest {
    @get:Rule
    val compose = createAndroidComposeRule<androidx.activity.ComponentActivity>()

    @Test
    fun theNoticeSaysWhyAndLeavesTheBottomBarFree() {
        val pressed = mutableListOf<String>()
        compose.setContent {
            PanelHomeTheme {
                Box(Modifier.size(960.dp, 600.dp).background(PanelBackground)) {
                    PanelHomePager(HomeLayout(2, hasComputer = true, hasAlerts = true, hasAudio = true, hasUsage = true),
                        ConnectionStatus.CONNECTED, {}, {}) { _, _ -> }
                    PageRulePromptCard(PageRulePrompt(PageRule.GAME, "computer", "Counter-Strike 2", 4), "Computador",
                        { pressed += "ficar" }, { pressed += "ir" },
                        Modifier.align(Alignment.BottomCenter).padding(bottom = PanelSize.navBar + 12.dp))
                }
            }
        }
        val dir = File(System.getProperty("panel.screenshot.dir") ?: "src/test/screenshots").apply { mkdirs() }
        compose.onRoot().captureRoboImage(File(dir, "troca-de-pagina.png").path)
        compose.onNodeWithText("Jogo aberto: Counter-Strike 2").assertIsDisplayed()
        compose.onNodeWithText("Abrindo Computador em 4 s").assertIsDisplayed()
        compose.onNodeWithText("Ficar").performClick()
        compose.onNodeWithText("Ir agora").performClick()
        assertEquals(listOf("ficar", "ir"), pressed)
    }
}
