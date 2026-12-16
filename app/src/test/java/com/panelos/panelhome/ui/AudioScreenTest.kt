package com.panelos.panelhome.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import com.github.takahirom.roborazzi.captureRoboImage
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.model.VolumeState
import com.panelos.panelhome.domain.protocol.AudioMixerApp
import com.panelos.panelhome.domain.protocol.AudioMixerDevice
import com.panelos.panelhome.domain.protocol.AudioMixerMicrophone
import com.panelos.panelhome.domain.protocol.AudioMixerStateMessage
import com.panelos.panelhome.presentation.TALK_RENEW_MILLIS
import com.panelos.panelhome.ui.audio.AudioActions
import com.panelos.panelhome.ui.audio.AudioScreen
import com.panelos.panelhome.ui.home.HomeLayout
import com.panelos.panelhome.ui.home.PageTitle
import com.panelos.panelhome.ui.home.PanelHomePager
import com.panelos.panelhome.ui.theme.PanelBackground
import com.panelos.panelhome.ui.theme.PanelHomeTheme
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

/** The Áudio page at the tablet size, inside the real carousel, with made-up data. */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [35], qualifiers = "w960dp-h600dp-tvdpi")
class AudioScreenTest {
    @get:Rule
    val compose = createAndroidComposeRule<androidx.activity.ComponentActivity>()

    private val talk = mutableListOf<Boolean>()
    private val devices = mutableListOf<String>()
    private val mutes = mutableListOf<String>()
    private val modes = mutableListOf<Boolean>()
    private val actions = AudioActions(onTalk = { talk += it }, onDevice = { devices += it }, onAppMute = { mutes += it }, onTalkMode = { modes += it })
    private var mixer by mutableStateOf<AudioMixerStateMessage?>(null)
    private var status by mutableStateOf(ConnectionStatus.CONNECTED)

    private fun sample(talkMode: Boolean = false, talking: Boolean = false, canSwitch: Boolean = true) = AudioMixerStateMessage(
        available = true,
        apps = listOf(
            AudioMixerApp("0000000000000001", "Spotify", 45, false, true),
            AudioMixerApp("0000000000000002", "Discord", 80, false, false),
            AudioMixerApp("0000000000000003", "Um navegador com um nome bem comprido para caber na linha", 60, true, false),
            AudioMixerApp("0000000000000004", "Sons do sistema", 30, false, false),
        ),
        microphone = AudioMixerMicrophone("Microfone (USB)", isMuted = !talking, talkMode = talkMode, talking = talking),
        outputs = listOf(AudioMixerDevice("00000000000000a1", "Alto-falantes", true), AudioMixerDevice("00000000000000a2", "Fone de ouvido", false)),
        inputs = listOf(AudioMixerDevice("00000000000000b1", "Microfone (USB)", true)),
        canSwitchDevices = canSwitch,
    )

    private fun show(state: AudioMixerStateMessage?) {
        mixer = state
        val layout = HomeLayout(2, hasComputer = true, hasAlerts = true, hasMedia = true, hasAudio = true)
        compose.setContent {
            PanelHomeTheme {
                Box(Modifier.size(960.dp, 600.dp).background(PanelBackground)) {
                    PanelHomePager(layout, status, {}, {}, requestedPage = layout.audioPage,
                        topBarStart = { PageTitle("Áudio") }) { page, visible ->
                        if (page == layout.audioPage && visible) AudioScreen(mixer, VolumeState(status == ConnectionStatus.CONNECTED, 55, false), status, actions, {}, {})
                    }
                }
            }
        }
        compose.waitForIdle()
    }

    /** With the clock stopped, the main looper still has to deliver the state written by the touch. */
    private fun advance(millis: Long) {
        compose.waitForIdle()
        compose.mainClock.advanceTimeBy(millis)
        compose.waitForIdle()
    }

    private fun shot(name: String) {
        val dir = File(System.getProperty("panel.screenshot.dir") ?: "src/test/screenshots").apply { mkdirs() }
        compose.onRoot().captureRoboImage(File(dir, "$name.png").path)
    }

    @Test
    fun programsDevicesAndModeReachThePc() {
        show(sample())
        shot("audio")
        compose.onNodeWithContentDescription("Silenciar volume: Spotify").performClick()
        compose.onNodeWithText("Fone de ouvido").performClick()
        compose.onAllNodesWithText("Segurar para falar")[0].performClick()
        assertEquals(listOf("0000000000000001"), mutes)
        assertEquals(listOf("00000000000000a2"), devices)
        assertEquals(listOf(true), modes)
        compose.onNodeWithText("Entrada").performClick()
        compose.onAllNodesWithText("Microfone (USB)").assertCountEquals(2)
    }

    @Test
    fun holdingRepeatsAndLettingGoCloses() {
        show(sample(talkMode = true))
        compose.mainClock.autoAdvance = false
        compose.onNodeWithText("Segure para falar").performTouchInput { down(center) }
        advance(TALK_RENEW_MILLIS * 2 + 100)
        assertTrue("$talk", talk.size >= 3 && talk.all { it })
        mixer = sample(talkMode = true, talking = true)
        advance(100)
        shot("audio-falando")
        // Sliding while talking neither closes the microphone nor turns the page.
        compose.onNodeWithText("Falando. Solte para fechar").performTouchInput { moveBy(androidx.compose.ui.geometry.Offset(-300f, 0f)) }
        assertTrue(talk.all { it })
        compose.onRoot().performTouchInput { up() }
        advance(TALK_RENEW_MILLIS * 3)
        assertEquals(false, talk.last())
        assertEquals(1, talk.count { !it })
        compose.onNodeWithText("Programas").assertExists()
    }

    @Test
    fun leavingTheAppClosesTheMicrophone() {
        show(sample(talkMode = true))
        compose.mainClock.autoAdvance = false
        compose.onNodeWithText("Segure para falar").performTouchInput { down(center) }
        advance(100)
        assertEquals(true, talk.last())
        compose.activityRule.scenario.moveToState(Lifecycle.State.STARTED)
        advance(TALK_RENEW_MILLIS * 3)
        assertEquals(false, talk.last())
        assertEquals(1, talk.count { !it })
    }

    @Test
    fun losingThePcWhileHoldingLetsGo() {
        show(sample(talkMode = true))
        compose.mainClock.autoAdvance = false
        compose.onNodeWithText("Segure para falar").performTouchInput { down(center) }
        advance(100)
        mixer = null
        status = ConnectionStatus.DISCONNECTED
        advance(TALK_RENEW_MILLIS * 3)
        assertEquals(false, talk.last())
        compose.mainClock.autoAdvance = true
        compose.waitForIdle()
        shot("audio-desconectado")
        compose.onAllNodesWithText("Dispositivos").assertCountEquals(0)
    }

    @Test
    fun whenWindowsStopsAcceptingTheSwitchOnlyTheDevicesGoAway() {
        show(sample(canSwitch = false))
        compose.onAllNodesWithText("Dispositivos").assertCountEquals(0)
        compose.onNodeWithText("Spotify").assertExists()
        compose.onNodeWithText("Microfone").assertExists()
    }
}
