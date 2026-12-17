package com.panelos.panelhome.presentation

import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.protocol.AiUsageStatus
import com.panelos.panelhome.domain.protocol.AiUsageTool

/**
 * Situations that open a page by themselves, the most urgent first. A [brief] one has no
 * end of its own (a notice, a quota that stays high for days), so its page stays for a minute.
 */
enum class PageRule(val pageKey: String, val brief: Boolean) {
    CALL("audio", false),
    NOTICE("notices", true),
    USAGE("usage", true),
    GAME("computer", false),
}

data class PageRulePrompt(val rule: PageRule, val detail: String, val secondsLeft: Int)

/** A page the screen must go to now. [rule] is null on the way back. */
data class PageJump(val id: Long, val pageKey: String, val rule: PageRule?)

data class PageRulesState(val prompt: PageRulePrompt? = null, val jump: PageJump? = null)

/**
 * Opens the page that goes with what is happening at the PC, after a notice the user can refuse,
 * and goes back when it is over. Never moves the screen within [PROMPT_MILLIS] of a touch, and
 * gives up going back as soon as the user changes page by hand.
 */
internal class PageRulesController(
    private val now: () -> Long,
    private val onChanged: (PageRulesState) -> Unit,
) {
    private class Situation(val tokens: Set<String>, val detail: String = "")

    private var state = PageRulesState()
    private var page: String? = null
    private var available = emptySet<String>()
    private var canSwitch = false
    private var screenOn = false
    private var lastTouch = Long.MIN_VALUE / 2
    private var promptSince = 0L
    private var jumpSince = 0L
    private var nextJump = 1L
    /** Page to return to, set while [opened] is not empty. */
    private var origin: String? = null
    /** Rules that opened a page and are not over, with when they did. The last one is on screen. */
    private val opened = LinkedHashMap<PageRule, Long>()
    /** What was already shown or refused, so each occurrence asks once. */
    private val handled = PageRule.entries.associateWith { emptySet<String>() }.toMutableMap()
    private var situations = emptyMap<PageRule, Situation>()

    /** [key] is null when the carousel is not on screen; [switchable] is false under something the user opened. */
    fun pageShown(key: String?, pages: Set<String>, switchable: Boolean) {
        available = pages
        canSwitch = switchable
        if (key == page) return
        val ours = key != null && key == state.jump?.pageKey
        page = key
        if (!ours) forget()
        publish(state.copy(jump = null))
    }

    fun setScreenOn(on: Boolean) { screenOn = on }

    fun accept() {
        state.prompt?.let { open(it.rule) }
    }

    fun dismiss() {
        val rule = state.prompt?.rule ?: return
        handled[rule] = situations[rule]?.tokens.orEmpty()
        publish(state.copy(prompt = null))
    }

    fun tick(ui: PanelUiState) {
        val at = now()
        val touched = ui.integrations.touchActive
        if (touched) lastTouch = at
        // The screen did not take the jump: do not surprise the user with it later.
        if (state.jump != null && at - jumpSince >= JUMP_EXPIRES_MILLIS) {
            forget()
            publish(state.copy(jump = null))
        }
        if (ui.connectionStatus != ConnectionStatus.CONNECTED) {
            publish(state.copy(prompt = null))
            return
        }
        situations = PageRule.entries.mapNotNull { rule -> situationOf(rule, ui, at)?.let { rule to it } }.toMap()
        situations.forEach { (rule, situation) -> handled[rule] = handled.getValue(rule) intersect situation.tokens }

        val current = page
        if (current == null || !canSwitch || !screenOn || ui.integrations.permission != null || state.jump != null) {
            publish(state.copy(prompt = null))
            return
        }
        if (!goBackWhenOver(at)) ask(current, at, touched)
    }

    /** True when it moved the screen. */
    private fun goBackWhenOver(at: Long): Boolean {
        val top = opened.keys.lastOrNull() ?: return false
        opened.keys.removeAll { it != top && isOver(it, at) }
        if (!isOver(top, at) || at - lastTouch < PROMPT_MILLIS) return false
        opened.remove(top)
        val target = opened.keys.lastOrNull()?.pageKey ?: origin
        if (opened.isEmpty()) origin = null
        if (target == null || target == page || target !in available) return false
        jump(target, null, at)
        return true
    }

    private fun isOver(rule: PageRule, at: Long): Boolean =
        if (rule.brief) at - opened.getValue(rule) >= BRIEF_MILLIS else situations[rule]?.tokens?.isEmpty() == true

    private fun ask(current: String, at: Long, touched: Boolean) {
        // Already there: nothing to open, and nothing to return from.
        pending().filter { it.pageKey == current }.forEach { handled[it] = situations.getValue(it).tokens }
        val waiting = pending().filterNot { it.brief && opened.keys.lastOrNull()?.brief == true }
        val shown = state.prompt?.rule?.takeIf { it in waiting }
        val rule = shown ?: waiting.firstOrNull()
        if (rule == null || (shown == null && touched)) {
            publish(state.copy(prompt = null))
            return
        }
        if (shown == null || touched) promptSince = at
        val left = PROMPT_MILLIS - (at - promptSince)
        if (left <= 0) open(rule)
        else publish(state.copy(prompt = PageRulePrompt(rule, situations.getValue(rule).detail, ((left + 999) / 1_000).toInt())))
    }

    private fun pending() = PageRule.entries.filter { (situations[it]?.tokens.orEmpty() - handled.getValue(it)).isNotEmpty() }

    private fun open(rule: PageRule) {
        val at = now()
        if (opened.isEmpty()) origin = page
        // A game and a call found together ask once: the other one becomes the page to return to.
        pending().filter { it != rule && !it.brief }.forEach { opened[it] = at; handled[it] = situations.getValue(it).tokens }
        handled[rule] = situations[rule]?.tokens.orEmpty()
        opened.remove(rule)
        opened[rule] = at
        jump(rule.pageKey, rule, at)
    }

    private fun jump(key: String, rule: PageRule?, at: Long) {
        jumpSince = at
        publish(PageRulesState(jump = PageJump(nextJump++, key, rule)))
    }

    private fun forget() {
        opened.clear()
        origin = null
    }

    /** Null while the PC has not said yet, so a short disconnection neither ends nor repeats anything. */
    private fun situationOf(rule: PageRule, ui: PanelUiState, at: Long): Situation? {
        val preferences = ui.monitoring.preferences
        val on = when (rule) {
            PageRule.CALL -> preferences.openOnCall
            PageRule.NOTICE -> preferences.openOnNotice
            PageRule.USAGE -> preferences.openOnUsage
            PageRule.GAME -> preferences.openOnGame
        }
        if (!on || rule.pageKey !in available) return NONE
        return when (rule) {
            PageRule.CALL -> ui.pcContext.named { it.call }
            PageRule.GAME -> ui.pcContext.named { it.game }
            PageRule.NOTICE -> ui.integrations.history
                .firstOrNull { it.notice.level in IMPORTANT_LEVELS && at - it.receivedAt < BRIEF_MILLIS }
                ?.let { Situation(setOf("notice"), it.notice.title) } ?: NONE
            PageRule.USAGE -> {
                if (!ui.aiUsage.negotiated) return NONE
                val over = (ui.aiUsage.usage ?: return null).tools.filter { it.status == AiUsageStatus.READY }.flatMap { tool ->
                    tool.windows.filter { !it.renewed && it.usedPercent > USAGE_LIMIT_PERCENT }.map { tool.tool to it }
                }
                val worst = over.maxByOrNull { it.second.usedPercent } ?: return NONE
                val name = if (worst.first == AiUsageTool.CODEX) "Codex" else "Claude Code"
                Situation(over.mapTo(mutableSetOf()) { "${it.first}:${it.second.minutes}" }, "$name, ${worst.second.usedPercent}% usado")
            }
        }
    }

    private fun PcContextUiState.named(name: (com.panelos.panelhome.domain.protocol.PcContextStateMessage) -> String?): Situation? {
        if (!negotiated) return NONE
        return name(state ?: return null)?.let { Situation(setOf(it), it) } ?: NONE
    }

    private fun publish(next: PageRulesState) {
        if (next == state) return
        state = next
        onChanged(next)
    }

    companion object {
        const val PROMPT_MILLIS = 5_000L
        const val BRIEF_MILLIS = 60_000L
        private const val JUMP_EXPIRES_MILLIS = 2_000L
        private const val USAGE_LIMIT_PERCENT = 90
        private val IMPORTANT_LEVELS = setOf("warning", "error")
        private val NONE = Situation(emptySet())
    }
}
