package com.panelos.panelhome.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.unit.dp
import com.github.takahirom.roborazzi.captureRoboImage
import com.panelos.panelhome.data.mock.MockPanelData
import com.panelos.panelhome.domain.model.*
import com.panelos.panelhome.domain.protocol.*
import com.panelos.panelhome.presentation.*
import com.panelos.panelhome.ui.components.PanelDateTime
import com.panelos.panelhome.ui.dashboard.*
import com.panelos.panelhome.ui.home.*
import com.panelos.panelhome.ui.theme.PanelBackground
import com.panelos.panelhome.ui.theme.PanelHomeTheme
import java.io.File
import java.util.TimeZone
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

/** The rotating card of the Painel inside the real carousel, with made-up numbers. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "w960dp-h600dp-tvdpi")
class HomeCardsTest {
    @get:Rule val compose = createComposeRule()

    private val zone = TimeZone.getDefault()
    @Before fun fixTheZone() = TimeZone.setDefault(TimeZone.getTimeZone("America/Sao_Paulo"))
    @After fun restoreTheZone() = TimeZone.setDefault(zone)

    private val now = 1_797_433_800L
    private val usage = AiUsageStateMessage(listOf(
        AiUsageToolState(AiUsageTool.CODEX, AiUsageStatus.READY, 1, now, listOf(
            AiUsageWindow(300, 19, now + 3600, false), AiUsageWindow(10_080, 62, now + 86_400, false))),
        AiUsageToolState(AiUsageTool.CLAUDE, AiUsageStatus.READY, 1, now, listOf(
            AiUsageWindow(300, 88, now - 60, true), AiUsageWindow(10_080, 93, now + 86_400, false))),
    ))
    private val notices = LocalIntegrationsState(connected = true, enabled = true, now = 200_000, history = List(4) {
        NoticeUi(LocalNotice("n$it", "Aviso $it", "O projeto está pronto para revisar e publicar no servidor.",
            listOf("success", "warning", "error", "info")[it], null, null, 5, 0, 999_999), 119_000, 125_000)
    })
    private val homelab = HomelabStateMessage(
        HomelabServer(HomelabServerStatus.READY, now - 60, 3, 4, listOf(HomelabContainer("backup", HomelabContainerState.PROBLEM)),
            listOf(HomelabAlert("backup is unhealthy", HomelabSeverity.CRITICAL), HomelabAlert("Disk /srv at 88%", HomelabSeverity.WARNING))),
        listOf(HomelabCi("dono/app", HomelabCiStatus.PASSED, "main", now), HomelabCi("dono/site", HomelabCiStatus.FAILED, "main", now),
            HomelabCi("dono/api", HomelabCiStatus.RUNNING, "main", now)),
    )
    private val everything = HomeCardData(usage, notices, homelab, now * 1000)
    private val quiet = MockPanelData.initial.copy(volume = VolumeState(true, 20, false))

    private fun music(playing: Boolean) = quiet.copy(media = quiet.media.copy(available = true, isPlaying = playing,
        track = MediaTrack("demo", "Spotify", "Midnight City", "M83", null), progress = MediaProgress(85_000, 244_000),
        capabilities = MediaCapabilities(true, true, true)))

    private var data by mutableStateOf(quiet)
    private var opened: String? = null

    private fun show(panel: PanelData, home: HomeCardData = everything) {
        data = panel
        compose.setContent {
            PanelHomeTheme {
                Box(Modifier.size(960.dp, 600.dp).background(PanelBackground)) {
                    PanelHomePager(HomeLayout(1, hasAlerts = true, hasUsage = true, hasHomelab = true), ConnectionStatus.CONNECTED, {}, {},
                        topBarStart = { ClockBlock(PanelDateTime("22:41", "17 de dezembro", "quinta-feira", "17 de dezembro")) },
                    ) { page, visible ->
                        if (page == 0) DashboardScreen(data, MonitoringState(connected = true), FpsState.NoApp, ConnectionStatus.CONNECTED,
                            {}, {}, {}, {}, {}, {}, {}, {}, {}, home = home, visible = visible, onOpenPage = { opened = it })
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

    private fun waitOneTurn() {
        compose.mainClock.advanceTimeBy(HOME_CARD_MILLIS + 2_000)
        compose.waitForIdle()
    }

    private fun assertCard(name: String, position: Int, count: Int) {
        compose.onNodeWithContentDescription("$name, cartão $position de $count").assertIsDisplayed()
    }

    private fun dragUp(text: String) {
        compose.onNodeWithText(text).performTouchInput {
            down(center)
            repeat(8) { moveBy(Offset(0f, -50f)) }
            up()
        }
        compose.mainClock.advanceTimeBy(1_500)
        compose.waitForIdle()
    }

    @Test fun onlyCardsWithSomethingToShowCount() {
        assertEquals(HomeCard.entries.toList(), homeCards(true, everything))
        assertEquals(emptyList<HomeCard>(), homeCards(false, HomeCardData()))
        assertEquals(emptyList<HomeCard>(), homeCards(false, HomeCardData(
            AiUsageStateMessage(listOf(AiUsageToolState(AiUsageTool.CODEX, AiUsageStatus.WAITING))),
            LocalIntegrationsState(connected = true),
            HomelabStateMessage(HomelabServer(HomelabServerStatus.OFF), listOf(HomelabCi("a/b", HomelabCiStatus.UNAVAILABLE))),
        )))
        assertEquals(listOf(HomeCard.HOMELAB), homeCards(false, HomeCardData(homelab = HomelabStateMessage(
            HomelabServer(HomelabServerStatus.UNREACHABLE), listOf(HomelabCi("a/b", HomelabCiStatus.FAILED))))))
    }

    @Test fun theNextCardIsTheMusicWhileItPlays() {
        val cards = HomeCard.entries.toList()
        assertEquals(listOf(1, 2, 3, 0), cards.indices.map { nextHomeCard(it, cards, false) })
        assertEquals(listOf(0, 0, 0, 0), cards.indices.map { nextHomeCard(it, cards, true) })
        assertEquals(1, nextHomeCard(0, cards.drop(1), true))
    }

    @Test fun withoutTouchTheCardsTakeTurnsAndATapOpensThePage() {
        show(quiet)
        assertCard("Uso", 1, 3)
        shot("painel-cartao-uso")
        waitOneTurn()
        assertCard("Avisos", 2, 3)
        shot("painel-cartao-avisos")
        waitOneTurn()
        assertCard("Homelab", 3, 3)
        shot("painel-cartao-homelab")
        compose.onNodeWithText("3 de 4 rodando").performClick()
        assertEquals("homelab", opened)
        waitOneTurn()
        assertCard("Uso", 1, 3)
    }

    @Test fun aDragChangesTheCardAndThenTheMusicComesBack() {
        show(music(playing = true))
        shot("painel-cartao-midia")
        waitOneTurn()
        assertCard("Mídia", 1, 4)
        dragUp("Midnight City")
        assertCard("Uso", 2, 4)
        waitOneTurn()
        assertCard("Mídia", 1, 4)
    }

    @Test fun musicThatStartsTakesTheCard() {
        show(quiet)
        waitOneTurn()
        assertCard("Avisos", 2, 3)
        data = music(playing = true)
        compose.waitForIdle()
        compose.mainClock.advanceTimeBy(1_500)
        compose.waitForIdle()
        assertCard("Mídia", 1, 4)
        data = music(playing = false)
        compose.waitForIdle()
        waitOneTurn()
        assertCard("Uso", 2, 4)
    }

    @Test fun withNothingToShowThePainelStaysAsItWas() {
        show(quiet, HomeCardData())
        compose.onNodeWithText("Nenhuma mídia tocando").assertIsDisplayed()
    }
}
