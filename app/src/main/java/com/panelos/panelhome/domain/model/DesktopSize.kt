package com.panelos.panelhome.domain.model

/** Size of the virtual monitor. [isFallback] when it is not the size of this screen. */
data class DesktopSize(val width: Int, val height: Int, val isFallback: Boolean)
