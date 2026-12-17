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
import com.panelos.panelhome.domain.protocol.HomelabAlert
import com.panelos.panelhome.domain.protocol.HomelabCi
import com.panelos.panelhome.domain.protocol.HomelabCiStatus
import com.panelos.panelhome.domain.protocol.HomelabContainer
import com.panelos.panelhome.domain.protocol.HomelabContainerState
import com.panelos.panelhome.domain.protocol.HomelabServer
import com.panelos.panelhome.domain.protocol.HomelabServerStatus
import com.panelos.panelhome.domain.protocol.HomelabSeverity
import com.panelos.panelhome.domain.protocol.HomelabStateMessage
import com.panelos.panelhome.ui.home.HomeLayout
import com.panelos.panelhome.ui.home.PageTitle
import com.panelos.panelhome.ui.home.PanelHomePager
import com.panelos.panelhome.ui.homelab.HomelabScreen
import com.panelos.panelhome.ui.theme.PanelBackground
import com.panelos.panelhome.ui.theme.PanelHomeTheme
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

/** The Homelab page at the tablet size, inside the real carousel, with made-up numbers. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "pt-rBR-w960dp-h600dp-tvdpi")
class HomelabScreenTest {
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

    private fun show(state: HomelabStateMessage?, status: ConnectionStatus = ConnectionStatus.CONNECTED) {
        val layout = HomeLayout(2, hasComputer = true, hasAlerts = true, hasMedia = true, hasAudio = true, hasUsage = true, hasHomelab = true)
        compose.setContent {
            PanelHomeTheme {
                Box(Modifier.size(960.dp, 600.dp).background(PanelBackground)) {
                    PanelHomePager(layout, status, {}, {}, requestedPage = layout.homelabPage,
                        topBarStart = { PageTitle("Homelab") }) { page, visible ->
                        if (page == layout.homelabPage && visible) HomelabScreen(state, status, now * 1000, {}, {})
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

    @Test
    fun problemsComeWithTheirNameAndTheRestIsCounted() {
        show(HomelabStateMessage(
            HomelabServer(HomelabServerStatus.READY, now - 60, 3, 6, listOf(
                HomelabContainer("backup", HomelabContainerState.PROBLEM), HomelabContainer("site-antigo", HomelabContainerState.STOPPED),
                HomelabContainer("caddy", HomelabContainerState.RUNNING), HomelabContainer("zelador", HomelabContainerState.RUNNING),
            ), listOf(HomelabAlert("backup is unhealthy", HomelabSeverity.CRITICAL), HomelabAlert("Disk /srv at 88%", HomelabSeverity.WARNING))),
            listOf(HomelabCi("dono/app", HomelabCiStatus.PASSED, "main", now - 3600),
                HomelabCi("dono/site", HomelabCiStatus.FAILED, "main", now - 86_400), HomelabCi("dono/outro", HomelabCiStatus.UNAVAILABLE)),
        ))
        shot("homelab")
        compose.onNodeWithText("3 de 6 rodando").assertIsDisplayed()
        compose.onNodeWithText("backup is unhealthy").assertIsDisplayed()
        compose.onNodeWithText("com problema").assertIsDisplayed()
        compose.onNodeWithText("Mais 2 containers que não couberam aqui").assertExists()
        compose.onNodeWithText("Testes passaram").assertIsDisplayed()
        compose.onNodeWithText("Testes falharam").assertIsDisplayed()
        compose.onNodeWithText("main · ontem às", substring = true).assertIsDisplayed()
    }

    @Test
    fun beforeTheSetupEachCardSaysWhereToDoIt() {
        show(HomelabStateMessage(HomelabServer(HomelabServerStatus.OFF)))
        shot("homelab-sem-configurar")
        compose.onAllNodesWithText("Control Center", substring = true).assertCountEquals(2)
    }

    @Test
    fun alertsThatWereNotReadAreNotShownAsNone() {
        show(HomelabStateMessage(HomelabServer(HomelabServerStatus.READY, now, 1, 1,
            listOf(HomelabContainer("caddy", HomelabContainerState.RUNNING)))))
        compose.onNodeWithText("O Zelador não informou os alertas").assertIsDisplayed()
        compose.onAllNodesWithText("Sem alertas no Zelador").assertCountEquals(0)
    }

    @Test
    fun withoutThePcNoReadingStays() {
        show(null, ConnectionStatus.DISCONNECTED)
        shot("homelab-desconectado")
        compose.onAllNodesWithText("Aparece quando o PC conectar.").assertCountEquals(2)
    }
}
