package com.panelos.panelhome.ui.integrations

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.panelos.panelhome.presentation.PageRule
import com.panelos.panelhome.presentation.PageRulePrompt

/** Says why the page is about to change and lets the user refuse. */
@Composable
internal fun PageRulePromptCard(prompt: PageRulePrompt, pageName: String, onStay: () -> Unit, onGo: () -> Unit, modifier: Modifier = Modifier) {
    Surface(modifier.widthIn(max = 640.dp), shape = RoundedCornerShape(22.dp), color = MaterialTheme.colorScheme.surfaceContainerHigh,
        border = BorderStroke(1.dp, MaterialTheme.colorScheme.primary)) {
        Row(Modifier.padding(start = 20.dp, end = 12.dp, top = 10.dp, bottom = 10.dp), verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Column(Modifier.weight(1f, fill = false).padding(end = 8.dp)) {
                Text(promptTitle(prompt), maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.titleMedium,
                    modifier = Modifier.semantics { liveRegion = LiveRegionMode.Polite })
                Text("Abrindo $pageName em ${prompt.secondsLeft} s", style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            TextButton(onClick = onStay, modifier = Modifier.heightIn(min = 48.dp)) { Text("Ficar") }
            Button(onClick = onGo, modifier = Modifier.heightIn(min = 48.dp)) { Text("Ir agora") }
        }
    }
}

private fun promptTitle(prompt: PageRulePrompt): String = when (prompt.rule) {
    PageRule.GAME -> "Jogo aberto: ${prompt.detail}"
    PageRule.CALL -> "Chamada em andamento: ${prompt.detail}"
    PageRule.NOTICE -> "Aviso importante: ${prompt.detail}"
    PageRule.PROGRAM -> "Programa em uso: ${prompt.detail}"
    PageRule.USAGE -> "Limite de IA quase no fim: ${prompt.detail}"
}
