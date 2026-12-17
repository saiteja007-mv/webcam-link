package com.saiteja.webcamlink

import android.app.Service
import org.junit.Assert.assertEquals
import org.junit.Test

class CamServiceTest {
    /** A system restart (null intent) must stop, not start a camera foreground service from the background. */
    @Test fun systemRestart_stopsAndStaysNotSticky() {
        assertEquals(Service.START_NOT_STICKY, CamService().onStartCommand(null, 0, 1))
    }
}
