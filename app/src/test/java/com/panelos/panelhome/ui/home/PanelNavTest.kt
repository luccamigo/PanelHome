package com.panelos.panelhome.ui.home

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** The bottom bar's map between carousel pages and its five destinations. */
class PanelNavTest {
    private val full = HomeLayout(streamDeckPageCount = 3, hasComputer = true, hasAlerts = true, hasMedia = true)

    @Test
    fun orderIsPanelShortcutsComputerAlertsMedia() {
        assertEquals(
            listOf(
                NavDestination.PANEL, NavDestination.SHORTCUTS, NavDestination.COMPUTER,
                NavDestination.ALERTS, NavDestination.MEDIA,
            ),
            full.destinations,
        )
        // Painel 0, Atalhos 1..3, Computador 4, Avisos 5, Mídia 6.
        assertEquals(7, full.pageCount)
        assertEquals(4, full.computerPage)
        assertEquals(5, full.alertsPage)
        assertEquals(6, full.mediaPage)
    }

    @Test
    fun theCarouselMatchesTheLegacyPageArithmetic() {
        assertEquals(homePageCount(3, extraPageCount = 2, hasLoopMediaPage = true), full.pageCount)
        assertEquals(loopMediaPageIndex(3, true, 2), full.mediaPage)
    }

    @Test
    fun everyShortcutsPageKeepsAtalhosActive() {
        for (page in 1..3) assertEquals(NavDestination.SHORTCUTS, full.destinationOf(page))
        assertEquals(NavDestination.PANEL, full.destinationOf(0))
        assertEquals(NavDestination.COMPUTER, full.destinationOf(4))
        assertEquals(NavDestination.ALERTS, full.destinationOf(5))
        assertEquals(NavDestination.MEDIA, full.destinationOf(6))
    }

    @Test
    fun unavailableDestinationsAreLeftOutAndTheRestKeepsItsOrder() {
        val noDeck = HomeLayout(streamDeckPageCount = 0, hasComputer = true, hasAlerts = false, hasMedia = true)
        assertEquals(listOf(NavDestination.PANEL, NavDestination.COMPUTER, NavDestination.MEDIA), noDeck.destinations)
        assertEquals(1, noDeck.computerPage)
        assertEquals(2, noDeck.mediaPage)
        assertNull(noDeck.alertsPage)
        assertNull(noDeck.firstPageOf(NavDestination.SHORTCUTS))
        assertNull(noDeck.firstPageOf(NavDestination.ALERTS))
    }

    @Test
    fun aLonePanelHasASingleDestination() {
        val alone = HomeLayout(streamDeckPageCount = 0)
        assertEquals(listOf(NavDestination.PANEL), alone.destinations)
        assertEquals(1, alone.pageCount)
    }

    @Test
    fun processesIsATabSoItAddsNoPage() {
        // Computador is one page whether Gráficos, Processos or both are on.
        assertEquals(2, HomeLayout(streamDeckPageCount = 0, hasComputer = true).pageCount)
    }

    @Test
    fun atalhosJumpsBackToTheLastShortcutsPageVisited() {
        assertEquals(2, full.targetPage(NavDestination.SHORTCUTS, lastShortcutsPage = 2))
        // The Control Center deleted pages: the remembered one is clamped into range.
        assertEquals(3, full.targetPage(NavDestination.SHORTCUTS, lastShortcutsPage = 9))
        assertEquals(1, full.targetPage(NavDestination.SHORTCUTS, lastShortcutsPage = 0))
        assertEquals(4, full.targetPage(NavDestination.COMPUTER, lastShortcutsPage = 2))
        assertEquals(0, full.targetPage(NavDestination.PANEL, lastShortcutsPage = 2))
    }

    @Test
    fun onlyTheMediaPageHidesItsChromeUntilTouched() {
        assertTrue(chromeVisible(onMediaPage = false, mediaRevealed = false))
        assertTrue(chromeVisible(onMediaPage = false, mediaRevealed = true))
        assertFalse(chromeVisible(onMediaPage = true, mediaRevealed = false))
        assertTrue(chromeVisible(onMediaPage = true, mediaRevealed = true))
    }

    @Test
    fun anOutOfRangePageNeverMapsOutsideTheBar() {
        assertEquals(NavDestination.PANEL, full.destinationOf(-3))
        assertEquals(NavDestination.PANEL, full.destinationOf(99))
        assertTrue(full.isShortcutsPage(1) && full.isShortcutsPage(3))
        assertFalse(full.isShortcutsPage(0) || full.isShortcutsPage(4))
    }

    @Test
    fun audioSitsBetweenAlertsAndMediaAndWorksWithoutThem() {
        val all = full.copy(hasAudio = true)
        assertEquals(6, all.audioPage)
        assertEquals(7, all.mediaPage)
        assertEquals(8, all.pageCount)
        assertEquals(NavDestination.AUDIO, all.destinationOf(6))
        assertEquals(NavDestination.MEDIA, all.destinationOf(7))
        assertEquals(listOf(NavDestination.ALERTS, NavDestination.AUDIO, NavDestination.MEDIA), all.destinations.takeLast(3))

        val onlyAudio = HomeLayout(streamDeckPageCount = 0, hasAudio = true)
        assertEquals(1, onlyAudio.audioPage)
        assertEquals(2, onlyAudio.pageCount)
        assertNull(full.audioPage)
    }

    @Test
    fun usageSitsBetweenAudioAndMediaAndWorksWithoutThem() {
        val all = full.copy(hasAudio = true, hasUsage = true)
        assertEquals(6, all.audioPage)
        assertEquals(7, all.usagePage)
        assertEquals(8, all.mediaPage)
        assertEquals(9, all.pageCount)
        assertEquals(NavDestination.AUDIO, all.destinationOf(6))
        assertEquals(NavDestination.USAGE, all.destinationOf(7))
        assertEquals(listOf(NavDestination.AUDIO, NavDestination.USAGE, NavDestination.MEDIA), all.destinations.takeLast(3))

        val onlyUsage = HomeLayout(streamDeckPageCount = 0, hasUsage = true)
        assertEquals(1, onlyUsage.usagePage)
        assertEquals(1, onlyUsage.firstPageOf(NavDestination.USAGE))
        assertNull(full.usagePage)
    }

    @Test
    fun homelabSitsBetweenUsageAndMediaAndWorksWithoutThem() {
        val all = full.copy(hasAudio = true, hasUsage = true, hasHomelab = true)
        assertEquals(listOf(6, 7, 8, 9), listOf(all.audioPage, all.usagePage, all.homelabPage, all.mediaPage))
        assertEquals(10, all.pageCount)
        all.destinations.filter { it != NavDestination.SHORTCUTS }.forEach { assertEquals(it, all.destinationOf(all.firstPageOf(it)!!)) }
        assertEquals(listOf(NavDestination.USAGE, NavDestination.HOMELAB, NavDestination.MEDIA), all.destinations.takeLast(3))
        assertEquals(1, HomeLayout(streamDeckPageCount = 0, hasHomelab = true).homelabPage)
        assertNull(full.homelabPage)
    }
}
