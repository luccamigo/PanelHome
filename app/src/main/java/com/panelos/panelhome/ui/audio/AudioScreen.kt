package com.panelos.panelhome.ui.audio

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.isOutOfBounds
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import com.panelos.panelhome.R
import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.model.VolumeState
import com.panelos.panelhome.domain.protocol.AudioMixerApp
import com.panelos.panelhome.domain.protocol.AudioMixerDevice
import com.panelos.panelhome.domain.protocol.AudioMixerMicrophone
import com.panelos.panelhome.domain.protocol.AudioMixerStateMessage
import com.panelos.panelhome.presentation.TALK_RENEW_MILLIS
import com.panelos.panelhome.ui.components.ConnectionBanner
import com.panelos.panelhome.ui.components.PanelButton
import com.panelos.panelhome.ui.components.PanelButtonStyle
import com.panelos.panelhome.ui.components.PanelIcon
import com.panelos.panelhome.ui.components.SegmentedControl
import com.panelos.panelhome.ui.components.VolumeControl
import com.panelos.panelhome.ui.theme.PanelAccent
import com.panelos.panelhome.ui.theme.PanelAccentSoft
import com.panelos.panelhome.ui.theme.PanelGood
import com.panelos.panelhome.ui.theme.PanelOnAccent
import com.panelos.panelhome.ui.theme.PanelOutline
import com.panelos.panelhome.ui.theme.PanelRadius
import com.panelos.panelhome.ui.theme.PanelSize
import com.panelos.panelhome.ui.theme.PanelSurface
import com.panelos.panelhome.ui.theme.PanelSurfaceElevated
import com.panelos.panelhome.ui.theme.PanelText
import com.panelos.panelhome.ui.theme.PanelTextMuted
import com.panelos.panelhome.ui.theme.PanelType
import kotlinx.coroutines.delay

/** What the Áudio page can ask of the PC. */
internal class AudioActions(
    val onMasterVolume: (Int) -> Unit = {},
    val onMasterVolumeFinished: (Int) -> Unit = {},
    val onMasterMute: () -> Unit = {},
    val onAppVolume: (String, Int) -> Unit = { _, _ -> },
    val onAppVolumeFinished: (String, Int) -> Unit = { _, _ -> },
    val onAppMute: (String) -> Unit = {},
    val onMicrophoneMute: () -> Unit = {},
    val onTalkMode: (Boolean) -> Unit = {},
    val onTalk: (Boolean) -> Unit = {},
    val onDevice: (String) -> Unit = {},
)

/** Sound that comes out on the left, the microphone and the devices on the right. */
@Composable
internal fun AudioScreen(
    mixer: AudioMixerStateMessage?,
    volume: VolumeState,
    connectionStatus: ConnectionStatus,
    actions: AudioActions,
    onRetryConnection: () -> Unit,
    onOpenSettings: () -> Unit,
) {
    val ready = mixer?.takeIf { it.available }
    Column(
        Modifier.fillMaxSize().padding(horizontal = 24.dp, vertical = 8.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        ConnectionBanner(connectionStatus, onRetryConnection, onOpenSettings)
        Row(Modifier.weight(1f), horizontalArrangement = Arrangement.spacedBy(16.dp)) {
            Column(Modifier.weight(0.56f).fillMaxHeight(), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                AudioCard(stringResource(R.string.audio_master)) {
                    VolumeControl(
                        volume, volume.available, actions.onMasterVolume, actions.onMasterVolumeFinished, actions.onMasterMute,
                    )
                }
                AudioCard(stringResource(R.string.audio_apps), Modifier.weight(1f)) {
                    when {
                        ready == null -> Hint(emptyText(connectionStatus, mixer))
                        ready.apps.isEmpty() -> Hint(stringResource(R.string.audio_no_apps))
                        else -> LazyColumn(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            items(ready.apps, key = AudioMixerApp::id) { AppRow(it, actions) }
                        }
                    }
                }
            }
            Column(Modifier.weight(0.44f).fillMaxHeight(), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                AudioCard(stringResource(R.string.audio_microphone)) {
                    val microphone = ready?.microphone
                    if (microphone != null) MicrophoneControls(microphone, actions)
                    else Hint(if (ready == null) emptyText(connectionStatus, mixer) else stringResource(R.string.audio_no_microphone))
                }
                // Windows may stop accepting the switch; then only this card goes away.
                if (ready != null && ready.canSwitchDevices && ready.outputs.size + ready.inputs.size > 0) {
                    DeviceCard(ready, actions.onDevice, Modifier.weight(1f))
                }
            }
        }
    }
}

@Composable
private fun emptyText(connectionStatus: ConnectionStatus, mixer: AudioMixerStateMessage?): String = stringResource(
    when {
        connectionStatus != ConnectionStatus.CONNECTED -> R.string.audio_disconnected
        mixer == null -> R.string.audio_waiting
        else -> R.string.audio_unavailable
    },
)

@Composable
private fun AudioCard(title: String, modifier: Modifier = Modifier, content: @Composable ColumnScope.() -> Unit) {
    Surface(modifier.fillMaxWidth(), shape = RoundedCornerShape(PanelRadius.card), color = PanelSurface) {
        Column(Modifier.padding(horizontal = 16.dp, vertical = 12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(title, style = PanelType.label, color = PanelTextMuted, modifier = Modifier.semantics { heading() })
            content()
        }
    }
}

@Composable
private fun Hint(text: String) = Text(text, style = PanelType.body, color = PanelTextMuted)

@Composable
private fun AppRow(app: AudioMixerApp, actions: AudioActions) {
    Column(Modifier.fillMaxWidth()) {
        Row(Modifier.padding(start = 12.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(app.name, Modifier.weight(1f, fill = false), style = PanelType.body, color = PanelText,
                maxLines = 1, overflow = TextOverflow.Ellipsis)
            val status = when {
                app.isMuted -> R.string.audio_app_muted
                app.isPlaying -> R.string.audio_app_playing
                else -> null
            }
            if (status != null) Text(stringResource(status), style = PanelType.body,
                color = if (app.isMuted) PanelTextMuted else PanelGood, maxLines = 1)
        }
        VolumeControl(
            volume = VolumeState(available = true, volumePercent = app.volumePercent, isMuted = app.isMuted),
            enabled = true,
            onVolumeChange = { actions.onAppVolume(app.id, it) },
            onVolumeChangeFinished = { actions.onAppVolumeFinished(app.id, it) },
            onToggleMute = { actions.onAppMute(app.id) },
            subject = app.name,
        )
    }
}

@Composable
private fun MicrophoneControls(microphone: AudioMixerMicrophone, actions: AudioActions) {
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        val tint = if (microphone.isMuted) PanelTextMuted else PanelGood
        PanelIcon(if (microphone.isMuted) R.drawable.ic_mic_muted else R.drawable.ic_mic, null, size = 26.dp, tint = tint)
        Column(Modifier.weight(1f)) {
            Text(microphone.name, style = PanelType.body, color = PanelText, maxLines = 1, overflow = TextOverflow.Ellipsis)
            Text(stringResource(if (microphone.isMuted) R.string.audio_mic_muted else R.string.audio_mic_open),
                style = PanelType.body, color = tint)
        }
    }
    SegmentedControl(
        options = listOf(stringResource(R.string.audio_mic_mode_toggle), stringResource(R.string.audio_mic_mode_talk)),
        selectedIndex = if (microphone.talkMode) 1 else 0,
        onSelect = { if ((it == 1) != microphone.talkMode) actions.onTalkMode(it == 1) },
    )
    if (microphone.talkMode) {
        TalkButton(microphone.talking, actions.onTalk)
    } else {
        PanelButton(
            text = stringResource(if (microphone.isMuted) R.string.audio_mic_unmute else R.string.audio_mic_mute),
            onClick = actions.onMicrophoneMute,
            modifier = Modifier.fillMaxWidth(),
            style = if (microphone.isMuted) PanelButtonStyle.Primary else PanelButtonStyle.Secondary,
            iconRes = if (microphone.isMuted) R.drawable.ic_mic else R.drawable.ic_mic_muted,
        )
    }
}

/**
 * The microphone is open only while a finger is on the button. Letting go,
 * sliding off it (a new touch is needed to open again), leaving the page, a cancelled gesture and the app going to the background all close it,
 * and PanelHost closes it by itself when the repeats stop coming.
 */
@Composable
internal fun TalkButton(talking: Boolean, onTalk: (Boolean) -> Unit) {
    var holding by remember { mutableStateOf(false) }
    val latestOnTalk by rememberUpdatedState(onTalk)
    val release = remember { { if (holding) { holding = false; latestOnTalk(false) } } }
    LaunchedEffect(holding) {
        while (holding) {
            latestOnTalk(true)
            delay(TALK_RENEW_MILLIS)
        }
    }
    LifecycleEventEffect(Lifecycle.Event.ON_PAUSE) { release() }
    DisposableEffect(Unit) { onDispose(release) }

    val shape = RoundedCornerShape(PanelRadius.button)
    // Says "open" only after the PC confirms it.
    val open = holding && talking
    Box(
        Modifier
            .fillMaxWidth()
            .height(72.dp)
            .clip(shape)
            .background(if (open) PanelAccent else if (holding) PanelAccentSoft else PanelSurfaceElevated)
            .border(1.dp, if (holding) PanelAccent else PanelOutline, shape)
            .pointerInput(Unit) {
                awaitEachGesture {
                    val down = awaitFirstDown()
                    down.consume()
                    holding = true
                    try {
                        do {
                            // Consumed, so a finger that slides does not turn the page.
                            val change = awaitPointerEvent().changes.firstOrNull { it.id == down.id }
                            change?.consume()
                            if (change?.isOutOfBounds(size, Size.Zero) == true) release()
                        } while (change != null && change.pressed)
                    } finally {
                        release()
                    }
                }
            },
        contentAlignment = Alignment.Center,
    ) {
        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            val color = if (open) PanelOnAccent else PanelText
            PanelIcon(if (open) R.drawable.ic_mic else R.drawable.ic_mic_muted, null, tint = color)
            Text(
                stringResource(if (open) R.string.audio_talk_open else if (holding) R.string.audio_talk_opening else R.string.audio_talk_hold),
                style = PanelType.body, color = color,
            )
        }
    }
}

@Composable
private fun DeviceCard(mixer: AudioMixerStateMessage, onDevice: (String) -> Unit, modifier: Modifier) {
    var tab by remember { mutableIntStateOf(0) }
    AudioCard(stringResource(R.string.audio_devices), modifier) {
        SegmentedControl(
            options = listOf(stringResource(R.string.audio_outputs), stringResource(R.string.audio_inputs)),
            selectedIndex = tab,
            onSelect = { tab = it },
        )
        val devices = if (tab == 0) mixer.outputs else mixer.inputs
        if (devices.isEmpty()) Hint(stringResource(R.string.audio_no_devices))
        else LazyColumn(Modifier.fillMaxWidth()) {
            items(devices, key = AudioMixerDevice::id) { device ->
                Row(
                    Modifier
                        .fillMaxWidth()
                        .heightIn(min = PanelSize.minTouch)
                        .selectable(selected = device.isDefault, role = Role.RadioButton) { onDevice(device.id) },
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    // Keeps its place when absent, so the names stay aligned.
                    PanelIcon(R.drawable.ic_check, null, Modifier.alpha(if (device.isDefault) 1f else 0f), tint = PanelAccent)
                    Text(device.name, style = PanelType.body, color = if (device.isDefault) PanelAccent else PanelText,
                        maxLines = 1, overflow = TextOverflow.Ellipsis)
                }
            }
        }
    }
}
