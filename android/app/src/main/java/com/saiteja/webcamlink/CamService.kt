package com.saiteja.webcamlink

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.os.IBinder
import android.os.PowerManager
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import com.saiteja.webcamlink.ui.MainActivity

/**
 * Keeps the server, camera and mic alive with the screen off or the app in the background (Android stops camera
 * access for background apps without a camera/microphone foreground service).
 */
class CamService : Service() {
    private var wake: PowerManager.WakeLock? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // No intent = the system recreating a killed service in the background. Android 12+ refuses to start a
        // camera/microphone foreground service from there, so stop; the user reopens the app to stream again.
        if (intent == null) {
            stopSelf()
            return START_NOT_STICKY
        }
        if (intent.action == ACTION_QUIT) {
            core.stop()
            stopSelf()
            return START_NOT_STICKY
        }
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CHANNEL, getString(R.string.app_name), NotificationManager.IMPORTANCE_LOW))
        if (!granted(Manifest.permission.CAMERA)) { stopSelf(); return START_NOT_STICKY } // nothing to keep alive without the camera
        if (android.os.Build.VERSION.SDK_INT >= 30) {
            // Android 11+ only lets a foreground service use what its type names, and only types already granted.
            var types = ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA
            if (granted(Manifest.permission.RECORD_AUDIO)) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
            ServiceCompat.startForeground(this, ID, notification(), types)
        } else {
            startForeground(ID, notification())
        }
        core.onStatus = { if (granted(Manifest.permission.POST_NOTIFICATIONS) || android.os.Build.VERSION.SDK_INT < 33) nm.notify(ID, notification()) }
        core.start()
        if (wake == null) {
            // Keeps capture and the socket running with the screen off; released on quit.
            wake = getSystemService(PowerManager::class.java).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "webcamlink:stream").apply { acquire() }
        }
        return START_NOT_STICKY // not sticky: a background restart of a camera service throws (see above)
    }

    override fun onDestroy() {
        core.onStatus = null
        wake?.let { if (it.isHeld) it.release() }
        wake = null
        super.onDestroy()
    }

    private fun granted(p: String) = ContextCompat.checkSelfPermission(this, p) == PackageManager.PERMISSION_GRANTED

    private fun notification(): Notification {
        val c = core
        val s = c.session
        val text = when {
            s == null -> "Waiting for a PC"
            c.live -> "Live · ${s.pcName}"
            else -> "Connected to ${s.pcName}"
        }
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val quit = PendingIntent.getService(this, 1, Intent(this, CamService::class.java).setAction(ACTION_QUIT), PendingIntent.FLAG_IMMUTABLE)
        return NotificationCompat.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_stat)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(text)
            .setOngoing(true)
            .setContentIntent(open)
            .addAction(0, "Quit", quit)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .build()
    }

    companion object {
        private const val CHANNEL = "stream"
        private const val ID = 1
        const val ACTION_QUIT = "quit"

        fun start(context: Context) = ContextCompat.startForegroundService(context, Intent(context, CamService::class.java))
        fun quit(context: Context) = context.startService(Intent(context, CamService::class.java).setAction(ACTION_QUIT))
    }
}
