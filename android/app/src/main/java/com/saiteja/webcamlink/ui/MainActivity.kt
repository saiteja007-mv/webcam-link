package com.saiteja.webcamlink.ui

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.hardware.display.DisplayManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.MotionEvent
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInteropFilter
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.content.ContextCompat
import com.saiteja.webcamlink.CamService
import com.saiteja.webcamlink.Core
import com.saiteja.webcamlink.R
import com.saiteja.webcamlink.core
import com.saiteja.webcamlink.proto.ControlCommand
import com.saiteja.webcamlink.proto.LensId
import com.saiteja.webcamlink.proto.ThermalState
import kotlinx.coroutines.delay

class MainActivity : ComponentActivity() {
    private var lastTouch by mutableLongStateOf(System.currentTimeMillis())
    private var displayRotation by mutableIntStateOf(0)

    private val askPermissions = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { started() }

    private val displayListener = object : DisplayManager.DisplayListener {
        override fun onDisplayAdded(id: Int) {}
        override fun onDisplayRemoved(id: Int) {}
        override fun onDisplayChanged(id: Int) = readRotation()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            MaterialTheme(colorScheme = darkColorScheme()) {
                Screen(core, onAskPermissions = ::requestPermissions, onTouch = { lastTouch = System.currentTimeMillis() })
            }
        }
        if (!granted(Manifest.permission.CAMERA)) requestPermissions() else started()
    }

    override fun onStart() {
        super.onStart()
        getSystemService(DisplayManager::class.java).registerDisplayListener(displayListener, null)
        readRotation()
        core.refreshPermissions()
        core.setPreview(true)
    }

    override fun onStop() {
        core.setPreview(false)
        getSystemService(DisplayManager::class.java).unregisterDisplayListener(displayListener)
        super.onStop()
    }

    override fun dispatchTouchEvent(ev: MotionEvent): Boolean {
        lastTouch = System.currentTimeMillis()
        return super.dispatchTouchEvent(ev)
    }

    private fun readRotation() {
        val r = when (window.decorView.display?.rotation) {
            Surface.ROTATION_90 -> 90; Surface.ROTATION_180 -> 180; Surface.ROTATION_270 -> 270; else -> 0
        }
        displayRotation = r
        core.engine.setPreviewDegrees((360 - r) % 360) // display turned r° CCW = device turned (360 - r)° CW
    }

    private fun requestPermissions() {
        val want = mutableListOf(Manifest.permission.CAMERA, Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= 33) want += Manifest.permission.POST_NOTIFICATIONS
        val missing = want.filter { !granted(it) }
        if (missing.isEmpty()) started() else askPermissions.launch(missing.toTypedArray())
    }

    /** After the permission answer: start the service once the camera is allowed. */
    private fun started() {
        core.refreshPermissions()
        if (granted(Manifest.permission.CAMERA)) CamService.start(this)
    }

    private fun granted(p: String) = ContextCompat.checkSelfPermission(this, p) == PackageManager.PERMISSION_GRANTED

    @Composable
    private fun Screen(c: Core, onAskPermissions: () -> Unit, onTouch: () -> Unit) {
        // Keep the screen on while the PC watches; dim it after 30 s without a touch when asked to.
        val live = c.live
        var dimmed by remember { mutableStateOf(false) }
        LaunchedEffect(live, c.screenDim, lastTouch) {
            if (live) window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            else window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            setDim(false); dimmed = false
            if (live && c.screenDim) { delay(30_000); setDim(true); dimmed = true }
        }

        Box(Modifier.fillMaxSize().background(Color.Black)) {
            if (c.hasCamera) Preview(c) else PermissionScreen(onAskPermissions)
            Column(Modifier.fillMaxSize().safeDrawingPadding().padding(12.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    StatusPill(c)
                    Spacer(Modifier.weight(1f))
                    var settings by remember { mutableStateOf(false) }
                    IconButton(onClick = { settings = true }) { Icon(Icons.Default.Settings, "Settings", tint = Color.White) }
                    if (settings) SettingsSheet(c) { settings = false }
                }
                c.notice?.let { Text(it, color = Color.White, fontSize = 13.sp, modifier = Modifier.padding(top = 8.dp).pill()) }
                Spacer(Modifier.weight(1f))
                if (c.hasCamera) Lenses(c)
            }
            if (dimmed) Box(Modifier.fillMaxSize().background(Color.Black).clickable { onTouch() }) {
                Text("Streaming · tap to wake", color = Color.DarkGray, modifier = Modifier.align(Alignment.Center))
            }
        }
        c.pairing?.let { PairingDialog(c, it.pcName, it.code, it.deadlineMs) }
    }

    private fun setDim(on: Boolean) {
        window.attributes = window.attributes.apply {
            screenBrightness = if (on) 0.01f else WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE
        }
    }

    @Composable
    private fun Preview(c: Core) {
        AndroidView(
            modifier = Modifier.fillMaxSize().pointerInteropFilter { e ->
                if (e.action == MotionEvent.ACTION_UP) {
                    // Tap to focus/expose there (the view shows the picture filling it).
                    c.engine.focusAt(e.x.toDouble() / maxOf(1, displayW), e.y.toDouble() / maxOf(1, displayH), displayW, displayH)
                }
                true
            },
            factory = { ctx ->
                SurfaceView(ctx).apply {
                    holder.addCallback(object : SurfaceHolder.Callback {
                        override fun surfaceCreated(h: SurfaceHolder) {}
                        override fun surfaceChanged(h: SurfaceHolder, f: Int, w: Int, hh: Int) {
                            displayW = w; displayH = hh
                            c.engine.setPreview(h.surface)
                        }
                        override fun surfaceDestroyed(h: SurfaceHolder) = c.engine.setPreview(null)
                    })
                }
            },
        )
    }

    private var displayW = 1
    private var displayH = 1

    @Composable
    private fun StatusPill(c: Core) {
        val s = c.session
        val text = when {
            c.thermal == ThermalState.critical -> "Paused · phone too hot"
            s == null -> if (c.listening) "Waiting for a PC" + (c.addresses.firstOrNull()?.let { " · $it" } ?: "") else "Starting…"
            else -> buildString {
                append("Connected to ${s.pcName} · ")
                append(if (s.usb) "USB" else "Wi-Fi")
                if (c.live) append(" · Live")
            }
        }
        val dot = when {
            c.live -> Color(0xFFFF3B30)
            s != null -> Color(0xFF34C759)
            else -> Color(0xFF8E8E93)
        }
        Row(Modifier.pill(), verticalAlignment = Alignment.CenterVertically) {
            Box(Modifier.size(8.dp).clip(CircleShape).background(dot))
            Spacer(Modifier.width(8.dp))
            Text(text, color = Color.White, fontSize = 14.sp, fontWeight = FontWeight.Medium)
        }
    }

    @Composable
    private fun Lenses(c: Core) {
        val lenses = c.state.lenses.orEmpty()
        if (lenses.size < 2) return
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.Center) {
            Row(Modifier.clip(RoundedCornerShape(50)).background(Color(0x99000000)).padding(4.dp)) {
                for (l in lenses) {
                    val active = c.state.activeLens == l.id
                    val label = when (l.id) { "ultra" -> "0.5×"; "wide" -> "1×"; "tele" -> "Tele"; else -> "Front" }
                    Box(
                        Modifier.clip(RoundedCornerShape(50))
                            .background(if (active) Color(0xFFFFF4E8) else Color.Transparent)
                            .clickable { c.apply(ControlCommand.Lens(LensId.valueOf(l.id))) }
                            .padding(horizontal = 14.dp, vertical = 8.dp),
                    ) { Text(label, color = if (active) Color.Black else Color.White, fontSize = 14.sp, fontWeight = FontWeight.SemiBold) }
                }
            }
        }
    }

    @Composable
    private fun PairingDialog(c: Core, pcName: String, code: String, deadline: Long) {
        var left by remember(code) { mutableLongStateOf((deadline - System.currentTimeMillis()) / 1000) }
        LaunchedEffect(code) { while (left > 0) { delay(1000); left = (deadline - System.currentTimeMillis()) / 1000 } }
        AlertDialog(
            onDismissRequest = {},
            title = { Text("Pair with $pcName?") },
            text = {
                Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.fillMaxWidth()) {
                    Text("${code.take(3)} ${code.drop(3)}", fontSize = 40.sp, fontFamily = FontFamily.Monospace, fontWeight = FontWeight.Bold)
                    Spacer(Modifier.height(8.dp))
                    Text("Pair only if the PC shows the same code.", fontSize = 14.sp)
                    Text("${maxOf(0, left)} s", fontSize = 12.sp, color = Color.Gray)
                }
            },
            confirmButton = { Button(onClick = { c.answerPairing(true) }) { Text("Pair") } },
            dismissButton = { TextButton(onClick = { c.answerPairing(false) }) { Text("Cancel") } },
        )
    }

    @OptIn(ExperimentalMaterial3Api::class)
    @Composable
    private fun SettingsSheet(c: Core, onClose: () -> Unit) {
        ModalBottomSheet(onDismissRequest = onClose) {
            Column(Modifier.verticalScroll(rememberScrollState()).padding(horizontal = 20.dp, vertical = 8.dp)) {
                Text(stringResource(R.string.app_name), style = MaterialTheme.typography.titleLarge)
                Spacer(Modifier.height(12.dp))
                var name by remember { mutableStateOf(c.phoneName) }
                OutlinedTextField(
                    value = name, onValueChange = { name = it }, singleLine = true, label = { Text("Name shown on the PC") },
                    modifier = Modifier.fillMaxWidth(),
                )
                LaunchedEffect(name) { delay(800); if (name.isNotBlank() && name != c.phoneName) c.changePhoneName(name.trim()) }

                Section("Paired PCs")
                if (c.pairedPcs.isEmpty()) Text("None yet. Open the app on your PC and pick this phone.", color = Color.Gray, fontSize = 14.sp)
                for (pc in c.pairedPcs) Row(verticalAlignment = Alignment.CenterVertically) {
                    Text(pc.name + if (c.session?.pcId == pc.id) " (connected)" else "", Modifier.weight(1f))
                    TextButton(onClick = { c.forget(pc) }) { Text("Forget") }
                }

                Section("Microphone")
                Toggle("Voice processing (echo and noise reduction)", c.voiceProcessing) { c.changeVoiceProcessing(it) }
                if (!c.hasMic) TextButton(onClick = ::openAppSettings) { Text("Allow microphone in Settings") }

                Section("Screen")
                Toggle("Dim the screen while streaming", c.screenDim) { c.changeScreenDim(it) }

                Section("Connection")
                Text(
                    (if (c.advertised) "Visible on the network" else "Not advertised") +
                        " · port 41890" + c.addresses.joinToString("") { "\n$it" } +
                        "\nUSB: adb forward tcp:<port> tcp:41890",
                    fontSize = 14.sp, color = Color.Gray,
                )
                Spacer(Modifier.height(16.dp))
                HorizontalDivider()
                TextButton(onClick = { CamService.quit(this@MainActivity); finish() }) { Text("Quit ${stringResource(R.string.app_name)}") }
                Text("Version ${c.appVersion}", fontSize = 12.sp, color = Color.Gray)
                Spacer(Modifier.height(24.dp))
            }
        }
    }

    @Composable
    private fun Section(title: String) {
        Spacer(Modifier.height(18.dp))
        Text(title, style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary)
        Spacer(Modifier.height(4.dp))
    }

    @Composable
    private fun Toggle(label: String, on: Boolean, set: (Boolean) -> Unit) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth().clickable { set(!on) }.padding(vertical = 6.dp)) {
            Text(label, Modifier.weight(1f))
            Switch(checked = on, onCheckedChange = set)
        }
    }

    @Composable
    private fun PermissionScreen(onAsk: () -> Unit) {
        Column(Modifier.fillMaxSize().padding(32.dp), verticalArrangement = Arrangement.Center, horizontalAlignment = Alignment.CenterHorizontally) {
            Text("Camera access needed", color = Color.White, style = MaterialTheme.typography.titleLarge)
            Spacer(Modifier.height(8.dp))
            Text("${stringResource(R.string.app_name)} sends this phone's camera and microphone to your PC.", color = Color.LightGray)
            Spacer(Modifier.height(16.dp))
            Button(onClick = onAsk) { Text("Allow") }
            TextButton(onClick = ::openAppSettings) { Text("Open Settings") }
        }
    }

    private fun openAppSettings() {
        startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", packageName, null)))
    }
}

private fun Modifier.pill() = clip(RoundedCornerShape(50)).background(Color(0x99000000)).padding(horizontal = 12.dp, vertical = 7.dp)
