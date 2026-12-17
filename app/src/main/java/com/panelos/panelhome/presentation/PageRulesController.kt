package com.panelos.panelhome.presentation

import com.panelos.panelhome.domain.model.ConnectionStatus
import com.panelos.panelhome.domain.protocol.AiUsageStatus
import com.panelos.panelhome.domain.protocol.AiUsageTool

/**
 * Situations that open a page by themselves, the most urgent first. [pageKey] is null when the
 * page depends on the situation: each program has its own Atalhos page. A [brief] one has no
 * end of its own (a notice, a quota that stays high for days), so its page stays for a minute.
 */
enum class PageRule(val pageKey: String?, val brief: Boolean) {
    CALL("audio", false),
    NOTICE("notices", true),
    USAGE("usage", true),
    GAME("computer", false),
    PROGRAM(null, false),
}

data class PageRulePrompt(val rule: PageRule, val pageKey: String, val detail: String, val secondsLeft: Int)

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
    private class Situation(val tokens: Set<String>, val detail: String = "", val pageKey: String = "")
    private class Opened(val at: Long, val pageKey: String)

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
    private val opened = LinkedHashMap<PageRule, Opened>()
    /** What was already shown or refused, so each occurrence asks once. */
    private val handled = PageRule.entries.associateWith { emptySet<String>() }.toMutableMap()
    private var situations = emptyMap<PageRule, Situation>()
    /** Programs come and go with every window change, so a refusal outlives the situation. */
    private val refusedPrograms = mutableMapOf<String, Long>()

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
        if (rule == PageRule.PROGRAM) handled.getValue(rule).forEach { refusedPrograms[it] = now() }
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
        val target = opened.entries.lastOrNull()?.let { (rule, it) -> situations[rule]?.pageKey?.ifEmpty { null } ?: it.pageKey } ?: origin
        if (opened.isEmpty()) origin = null
        if (target == null || target == page || target !in available) return false
        jump(target, null, at)
        return true
    }

    private fun isOver(rule: PageRule, at: Long): Boolean =
        if (rule.brief) at - opened.getValue(rule).at >= BRIEF_MILLIS else situations[rule]?.tokens?.isEmpty() == true

    private fun ask(current: String, at: Long, touched: Boolean) {
        // Already there: nothing to open, and nothing to return from.
        pending().filter { situations.getValue(it).pageKey == current }.forEach { handled[it] = situations.getValue(it).tokens }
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
        else situations.getValue(rule).let {
            publish(state.copy(prompt = PageRulePrompt(rule, it.pageKey, it.detail, ((left + 999) / 1_000).toInt())))
        }
    }

    private fun pending() = PageRule.entries.filter { (situations[it]?.tokens.orEmpty() - handled.getValue(it)).isNotEmpty() }

    private fun open(rule: PageRule) {
        val at = now()
        val key = situations[rule]?.pageKey?.ifEmpty { null } ?: return
        if (opened.isEmpty()) origin = page
        // A game and a call found together ask once: the other one becomes the page to return to.
        pending().filter { it != rule && !it.brief }.forEach { opened[it] = Opened(at, situations.getValue(it).pageKey); handled[it] = situations.getValue(it).tokens }
        handled[rule] = situations[rule]?.tokens.orEmpty()
        opened.remove(rule)
        opened[rule] = Opened(at, key)
        jump(key, rule, at)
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
            PageRule.PROGRAM -> preferences.openOnProgram
        }
        if (!on || (rule.pageKey != null && rule.pageKey !in available)) return NONE
        val key = rule.pageKey.orEmpty()
        return when (rule) {
            PageRule.CALL -> ui.pcContext.named(key) { it.call }
            PageRule.GAME -> ui.pcContext.named(key) { it.game }
            PageRule.PROGRAM -> program(ui.pcContext, at)
            PageRule.NOTICE -> ui.integrations.history
                .firstOrNull { it.notice.level in IMPORTANT_LEVELS && at - it.receivedAt < BRIEF_MILLIS }
                ?.let { Situation(setOf("notice"), it.notice.title, key) } ?: NONE
            PageRule.USAGE -> {
                if (!ui.aiUsage.negotiated) return NONE
                val over = (ui.aiUsage.usage ?: return null).tools.filter { it.status == AiUsageStatus.READY }.flatMap { tool ->
                    tool.windows.filter { !it.renewed && it.usedPercent > USAGE_LIMIT_PERCENT }.map { tool.tool to it }
                }
                val worst = over.maxByOrNull { it.second.usedPercent } ?: return NONE
                val name = if (worst.first == AiUsageTool.CODEX) "Codex" else "Claude Code"
                Situation(over.mapTo(mutableSetOf()) { "${it.first}:${it.second.minutes}" }, "$name, ${worst.second.usedPercent}% usado", key)
            }
        }
    }

    private fun program(context: PcContextUiState, at: Long): Situation? {
        if (!context.negotiated) return NONE
        val state = context.state ?: return null
        val page = state.page?.takeIf { it in available } ?: return NONE
        refusedPrograms.values.removeAll { at - it >= REFUSAL_MILLIS }
        if (page in refusedPrograms) handled[PageRule.PROGRAM] = handled.getValue(PageRule.PROGRAM) + page
        return Situation(setOf(page), state.program.orEmpty(), page)
    }

    private fun PcContextUiState.named(key: String, name: (com.panelos.panelhome.domain.protocol.PcContextStateMessage) -> String?): Situation? {
        if (!negotiated) return NONE
        return name(state ?: return null)?.let { Situation(setOf(it), it, key) } ?: NONE
    }

    private fun publish(next: PageRulesState) {
        if (next == state) return
        state = next
        onChanged(next)
    }

    companion object {
        const val PROMPT_MILLIS = 5_000L
        const val BRIEF_MILLIS = 60_000L
        const val REFUSAL_MILLIS = 30 * 60_000L
        private const val JUMP_EXPIRES_MILLIS = 2_000L
        private const val USAGE_LIMIT_PERCENT = 90
        private val IMPORTANT_LEVELS = setOf("warning", "error")
        private val NONE = Situation(emptySet())
    }
}
