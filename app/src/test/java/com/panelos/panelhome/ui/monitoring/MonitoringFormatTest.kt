package com.panelos.panelhome.ui.monitoring

import com.panelos.panelhome.ui.components.METRIC_UNAVAILABLE
import java.util.Locale
import org.junit.Assert.assertEquals
import org.junit.Test

class MonitoringFormatTest {
    @Test fun memoryUsesBinaryUnitsLikeTheTaskManager() {
        assertEquals("1 MiB", memoryText(1_048_576L, Locale.US))
        assertEquals("391 MiB", memoryText(410_000_000L, Locale.US)) // 410 MB decimal = 391 MiB
        assertEquals("1024 MiB", memoryText(1_073_741_823L, Locale.US))
        assertEquals("1.0 GiB", memoryText(1_073_741_824L, Locale.US))
        assertEquals("1.9 GiB", memoryText(2_000_000_000L, Locale.US))
        assertEquals("3.6 GiB", memoryText(3_646L * 1_048_576L, Locale.US))
        assertEquals(METRIC_UNAVAILABLE, memoryText(null, Locale.US))
    }
}
