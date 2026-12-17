package com.saiteja.webcamlink.media

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Rect
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.CaptureResult
import android.hardware.camera2.TotalCaptureResult
import android.hardware.camera2.params.MeteringRectangle
import android.hardware.camera2.params.OutputConfiguration
import android.hardware.camera2.params.SessionConfiguration
import android.opengl.EGLSurface
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import android.util.Range
import android.view.Surface
import com.saiteja.webcamlink.StateStore
import com.saiteja.webcamlink.proto.ControlCommand
import com.saiteja.webcamlink.proto.ControlMode
import com.saiteja.webcamlink.proto.EncoderConfig
import com.saiteja.webcamlink.proto.FormatCandidate
import com.saiteja.webcamlink.proto.FocusCaps
import com.saiteja.webcamlink.proto.FormatChooser
import com.saiteja.webcamlink.proto.LensId
import com.saiteja.webcamlink.proto.OrientationMode
import com.saiteja.webcamlink.proto.PhoneState
import com.saiteja.webcamlink.proto.SensorPoint
import com.saiteja.webcamlink.proto.ThermalPolicy
import com.saiteja.webcamlink.proto.ThermalState
import com.saiteja.webcamlink.proto.VideoFormat
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executor
import java.util.concurrent.TimeUnit
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * Camera2 capture → external texture → GL (rotation, mirror) → MediaCodec input surface and the phone preview.
 * Every piece of state lives on the "camera" thread; public methods post to it and never block (except
 * [setPreview], which must finish before a SurfaceView's surface goes away).
 */
class CameraEngine(context: Context, private val store: StateStore) {
    private val thread = HandlerThread("camera").apply { start() }
    private val handler = Handler(thread.looper)
    private val executor = Executor { handler.post(it) }
    private val manager = context.getSystemService(CameraManager::class.java)

    @Volatile var onVideo: (ByteArray, Boolean) -> Unit = { _, _ -> }
    @Volatile var onNotice: (String) -> Unit = {}

    // Wanted settings, kept across lens switches and restarts.
    private var lens = LensId.wide
    private var wanted = VideoFormat.HD1080P30
    private var stepped: VideoFormat? = null // thermal step-down in force
    private var orientation = OrientationMode.auto
    private var mirror = false
    private var stabilization = false
    private var zoom = 1.0
    private var torchOn = false
    private var bitrateOverride = 0.0
    private var focusMode = ControlMode.auto
    private var focusPosition: Double? = null
    private var focusPoint: Pair<Double, Double>? = null // sensor-normalized
    private var exposureMode = ControlMode.auto
    private var exposurePoint: Pair<Double, Double>? = null
    private var bias = 0.0
    private var manualIso: Int? = null
    private var manualShutterNs: Long? = null
    private var wbMode = ControlMode.auto
    private var wbKelvin: Int? = null
    private var deviceDegrees = 270
    private var previewDegrees = 0

    // Running state
    private val lensIds: Map<LensId, String> by lazy { findLenses() }
    private var gl: Gl? = null
    private var texture: SurfaceTexture? = null
    private var textureSurface: Surface? = null
    private val st = FloatArray(16)
    private var camera: CameraDevice? = null
    private var cameraId: String? = null
    private var chars: CameraCharacteristics? = null
    private var session: CameraCaptureSession? = null
    private var opening = false
    private var active: VideoFormat? = null
    private var encoder: VideoEncoder? = null
    private var encoderSurface: EGLSurface? = null
    private var encoderRetryAt = 0L
    private var preview: EGLSurface? = null
    private var cameraWanted = false
    private var streaming = false
    private var thermal = ThermalState.nominal
    private var lastStepDown = 0L
    private var framesFlowing = false
    private var lastIso: Int? = null
    private var lastExposureNs: Long? = null
    private var lastFocusDistance: Float? = null
    private val ticker = object : Runnable {
        override fun run() { publish(); handler.postDelayed(this, 1000) }
    }

    init {
        handler.post { publishLenses() }
    }

    // ---- public (any thread)

    fun setCamera(on: Boolean) = handler.post { cameraWanted = on; updateRunning() }
    fun setStreaming(on: Boolean) = handler.post {
        if (on != streaming) {
            streaming = on
            if (!on) releaseEncoder()
            publish()
        }
    }
    fun setThermal(t: ThermalState) = handler.post { thermalChanged(t) }
    fun requestKeyframe() = handler.post { encoder?.requestKeyframe() }
    fun apply(cmd: ControlCommand) = handler.post { applyNow(cmd); publish() }
    fun setDeviceDegrees(d: Int) = handler.post {
        if (d != deviceDegrees) {
            deviceDegrees = d
            if (orientation == OrientationMode.auto) encoder?.requestKeyframe()
        }
    }
    fun setPreviewDegrees(d: Int) = handler.post { previewDegrees = d }

    /** Phone tap on the preview at (x, y) 0–1 of the view, which shows the picture filled (cropped) at [viewAspect]. */
    fun focusAt(x: Double, y: Double, viewW: Int, viewH: Int) = handler.post {
        val f = active ?: return@post
        val rot = previewRotation()
        val (pw, ph) = rotated(natural(f), rot)
        val scale = max(viewW.toDouble() / pw, viewH.toDouble() / ph)
        val px = 0.5 + (x - 0.5) * viewW / (pw * scale)
        val py = 0.5 + (y - 0.5) * viewH / (ph * scale)
        val p = toSensor(SensorPoint.fromPicture(px, py, rot, false))
        focusMode = ControlMode.point; focusPoint = p
        exposureMode = ControlMode.point; exposurePoint = p
        updateRequest(); publish()
    }

    /** Attach (or detach, null) the preview window. Waits until the camera thread let go of the old one. */
    fun setPreview(surface: Surface?) {
        val done = CountDownLatch(1)
        handler.post {
            preview?.let { s -> gl?.releaseSurface(s) }
            preview = null
            if (surface != null && surface.isValid) preview = runCatching { ensureGl().windowSurface(surface) }.getOrNull()
            done.countDown()
        }
        done.await(1, TimeUnit.SECONDS)
    }

    // ---- run / stop

    private fun updateRunning() {
        val run = cameraWanted && thermal != ThermalState.critical
        if (run && camera == null && !opening) open()
        if (!run && (camera != null || opening)) closeCamera()
        if (run) { handler.removeCallbacks(ticker); handler.post(ticker) } else handler.removeCallbacks(ticker)
        publish()
    }

    @SuppressLint("MissingPermission") // the app only asks for the camera after CAMERA is granted
    private fun open() {
        val id = lensIds[lens] ?: lensIds[LensId.wide] ?: lensIds.values.firstOrNull() ?: run { onNotice("No camera available"); return }
        opening = true
        cameraId = id
        try {
            manager.openCamera(id, object : CameraDevice.StateCallback() {
                override fun onOpened(device: CameraDevice) {
                    opening = false
                    if (cameraId != id || !cameraWanted) { device.close(); if (cameraWanted) open(); return }
                    camera = device
                    configure()
                }
                override fun onDisconnected(device: CameraDevice) = lost(device, "Camera taken by another app")
                override fun onError(device: CameraDevice, error: Int) = lost(device, "Camera error $error")
            }, handler)
        } catch (e: Exception) {
            opening = false
            onNotice("Could not open the camera")
            Log.w(TAG, "openCamera", e)
            retryLater()
        }
    }

    private fun lost(device: CameraDevice, why: String) {
        device.close()
        if (camera === device || opening) {
            camera = null; session = null; opening = false; framesFlowing = false
            onNotice(why)
            retryLater()
        }
        publish()
    }

    private fun retryLater() = handler.postDelayed({ if (camera == null && !opening) updateRunning() }, 2000)

    private fun closeCamera() {
        releaseEncoder()
        session?.close(); session = null
        camera?.close(); camera = null
        opening = false
        framesFlowing = false
        cameraId = null
    }

    private fun ensureGl(): Gl {
        gl?.let { return it }
        val g = Gl()
        gl = g
        val t = SurfaceTexture(g.texture)
        t.setOnFrameAvailableListener({ onFrame() }, handler)
        texture = t
        textureSurface = Surface(t)
        return g
    }

    /** (Re)creates the capture session for the effective format on the open camera. */
    private fun configure() {
        val device = camera ?: return
        val c = manager.getCameraCharacteristics(device.id)
        chars = c
        val candidates = candidates(c)
        val target = stepped ?: wanted
        val i = FormatChooser.choose(target, candidates) ?: run { onNotice("No usable camera size"); return }
        val pick = candidates[i]
        val fps = min(target.fps, (pick.maxFps + 0.5).toInt())
        active = VideoFormat(pick.w, pick.h, fps)
        ensureGl()
        texture!!.setDefaultBufferSize(pick.w, pick.h)
        session?.close(); session = null
        releaseEncoder()
        val cfg = SessionConfiguration(SessionConfiguration.SESSION_REGULAR, listOf(OutputConfiguration(textureSurface!!)), executor,
            object : CameraCaptureSession.StateCallback() {
                override fun onConfigured(s: CameraCaptureSession) {
                    if (camera !== device) { s.close(); return }
                    session = s
                    updateRequest()
                    publish()
                }
                override fun onConfigureFailed(s: CameraCaptureSession) {
                    onNotice("Camera could not start at $target")
                    Log.w(TAG, "configure failed for $active")
                }
            })
        try { device.createCaptureSession(cfg) } catch (e: Exception) { Log.w(TAG, "createCaptureSession", e); onNotice("Camera could not start") }
        publishLenses()
    }

    private fun candidates(c: CameraCharacteristics): List<FormatCandidate> {
        val map = c[CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP] ?: return emptyList()
        val maxAe = c[CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES]?.maxOfOrNull { it.upper } ?: 30
        return map.getOutputSizes(SurfaceTexture::class.java).orEmpty().filter { it.width >= it.height }.map { s ->
            val minNs = map.getOutputMinFrameDuration(SurfaceTexture::class.java, s)
            FormatCandidate(s.width, s.height, min(if (minNs > 0) 1e9 / minNs else 30.0, maxAe.toDouble()))
        }
    }

    // ---- frames

    private fun onFrame() {
        val t = texture ?: return
        val g = gl ?: return
        try { t.updateTexImage() } catch (e: Exception) { return }
        if (camera == null) return
        t.getTransformMatrix(st)
        framesFlowing = true
        val f = active ?: return
        // Phone clock = System.nanoTime(); REALTIME camera timestamps count deep sleep too.
        val realtime = chars?.get(CameraCharacteristics.SENSOR_INFO_TIMESTAMP_SOURCE) == CameraMetadata.SENSOR_INFO_TIMESTAMP_SOURCE_REALTIME
        val ptsNs = if (realtime) t.timestamp - (SystemClock.elapsedRealtimeNanos() - System.nanoTime()) else t.timestamp
        if (streaming) {
            ensureEncoder()
            val e = encoder
            val s = encoderSurface
            if (e != null && s != null && e.backlog.tryQueue(SystemClock.elapsedRealtime()) && !g.draw(s, st, streamRotation(), streamMirror(), e.width, e.height, 0, 0, e.width, e.height, ptsNs)) {
                Log.w(TAG, "encoder surface draw failed")
                releaseEncoder()
            }
        }
        preview?.let { s ->
            val (sw, sh) = g.surfaceSize(s)
            val rot = previewRotation()
            val (pw, ph) = rotated(natural(f), rot)
            val scale = max(sw.toDouble() / pw, sh.toDouble() / ph) // fill the screen
            val vw = (pw * scale).roundToInt()
            val vh = (ph * scale).roundToInt()
            g.draw(s, st, rot, false, sw, sh, (sw - vw) / 2, (sh - vh) / 2, vw, vh)
        }
    }

    private fun front() = chars?.get(CameraCharacteristics.LENS_FACING) == CameraMetadata.LENS_FACING_FRONT
    private fun sensorOrientation() = chars?.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 90

    // Camera2 gives a SurfaceTexture the buffer transform that turns the sensor image upright in the device's natural
    // orientation, mirrored for the front camera (selfie view). Through `st`, the texture is that "natural" picture,
    // so rotations below are relative to it (sensor orientation 0) and only the device turn is left to undo.
    private fun streamRotation() = SensorPoint.uprightRotation(0, front(), SensorPoint.deviceDegrees(orientation, deviceDegrees))
    private fun previewRotation() = SensorPoint.uprightRotation(0, front(), previewDegrees)
    /** The PC gets an unmirrored picture unless it asked for `mirror` (§8), so the front camera's mirror is undone. */
    private fun streamMirror() = mirror != front()

    /** Size of the natural (upright, unrotated) picture: the buffer turned by the sensor orientation. */
    private fun natural(f: VideoFormat) = if (sensorOrientation() % 180 != 0) f.h to f.w else f.w to f.h
    private fun rotated(size: Pair<Int, Int>, rotation: Int) = if (rotation % 180 == 0) size else size.second to size.first

    /** Natural-picture point → normalized raw sensor point (metering coordinates), through the buffer transform. */
    private fun toSensor(p: Pair<Double, Double>): Pair<Double, Double> {
        val s = p.first.toFloat()
        val t = (1 - p.second).toFloat()
        val bs = st[0] * s + st[4] * t + st[12]
        val bt = st[1] * s + st[5] * t + st[13] // buffer rows top-down: bt is the raw image's y
        return bs.toDouble().coerceIn(0.0, 1.0) to bt.toDouble().coerceIn(0.0, 1.0)
    }

    private fun sentSize(): Pair<Int, Int>? {
        val f = active ?: return null
        return rotated(natural(f), streamRotation())
    }

    private fun ensureEncoder() {
        val f = active ?: return
        val (w, h) = sentSize() ?: return
        encoder?.let { if (it.width != w || it.height != h || it.fps != f.fps) releaseEncoder() }
        if (encoder != null || SystemClock.elapsedRealtime() < encoderRetryAt) return
        val cfg = EncoderConfig.forFormat(w, h, f.fps, bitrateOverride)
        try {
            val e = VideoEncoder(w, h, f.fps, cfg.bitrate, onPayload = { p, k -> onVideo(p, k) },
                onError = { handler.post { releaseEncoder(); encoderRetryAt = SystemClock.elapsedRealtime() + 500 } })
            encoder = e
            encoderSurface = gl!!.windowSurface(e.surface)
        } catch (e: Exception) {
            Log.w(TAG, "encoder", e)
            releaseEncoder()
            encoderRetryAt = SystemClock.elapsedRealtime() + 2000
            onNotice("Could not start the video encoder for ${w}×$h@${f.fps}")
        }
        publish()
    }

    private fun releaseEncoder() {
        encoderSurface?.let { gl?.releaseSurface(it) }
        encoderSurface = null
        encoder?.release()
        encoder = null
    }

    // ---- controls (§8)

    private fun applyNow(cmd: ControlCommand) {
        when (cmd) {
            is ControlCommand.Format -> {
                wanted = cmd.format
                stepped = null
                store.update { it.copy(stepDown = null) }
                if (camera != null) configure()
            }
            is ControlCommand.Lens -> {
                if (cmd.id == lens && camera != null) return
                if (cmd.id !in lensIds) { onNotice("This phone has no ${cmd.id} camera"); return }
                lens = cmd.id
                zoom = 1.0
                focusMode = ControlMode.auto; exposureMode = ControlMode.auto; wbMode = ControlMode.auto
                focusPoint = null; exposurePoint = null
                if (camera != null || opening) { closeCamera(); updateRunning() }
                publishLenses()
            }
            is ControlCommand.Zoom -> { zoom = cmd.factor; updateRequest() }
            is ControlCommand.Focus -> {
                if (!FocusCaps.adjustable(chars?.get(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE))) return // fixed focus: nothing to set
                cmd.mode?.let { focusMode = it }
                cmd.position?.let { focusPosition = it.coerceIn(0.0, 1.0) }
                if (cmd.mode == ControlMode.locked) focusPosition = currentFocusPosition()
                if (cmd.x != null && cmd.y != null) focusPoint = toSensor(SensorPoint.fromPicture(cmd.x, cmd.y, streamRotation(), streamMirror()))
                updateRequest()
            }
            is ControlCommand.Exposure -> {
                cmd.mode?.let { exposureMode = it }
                cmd.bias?.let { bias = it }
                cmd.iso?.let { manualIso = it.roundToInt() }
                cmd.shutterUs?.let { manualShutterNs = (it * 1000).toLong() }
                if (cmd.x != null && cmd.y != null) exposurePoint = toSensor(SensorPoint.fromPicture(cmd.x, cmd.y, streamRotation(), streamMirror()))
                updateRequest()
            }
            is ControlCommand.WhiteBalance -> {
                cmd.mode?.let { wbMode = it }
                cmd.kelvin?.let { wbKelvin = it.roundToInt() }
                updateRequest()
            }
            is ControlCommand.Stabilization -> { stabilization = cmd.on; updateRequest() }
            is ControlCommand.Torch -> { torchOn = cmd.on; updateRequest() } // level: Camera2 can't dim the torch while streaming
            is ControlCommand.Mirror -> { mirror = cmd.on; encoder?.requestKeyframe() }
            is ControlCommand.Orientation -> { orientation = cmd.mode; encoder?.requestKeyframe() }
            is ControlCommand.Bitrate -> {
                bitrateOverride = cmd.mbps
                val (w, h) = sentSize() ?: return
                encoder?.setBitrate(EncoderConfig.forFormat(w, h, active!!.fps, bitrateOverride).bitrate)
            }
            ControlCommand.Keyframe -> encoder?.requestKeyframe()
            else -> {} // demand, mic, voiceProcessing, screenDim: the app model
        }
    }

    private fun zoomRange(c: CameraCharacteristics): Pair<Double, Double> {
        if (Build.VERSION.SDK_INT >= 30) c[CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE]?.let {
            return it.lower.toDouble() to min(it.upper.toDouble(), 10.0)
        }
        return 1.0 to min((c[CameraCharacteristics.SCALER_AVAILABLE_MAX_DIGITAL_ZOOM] ?: 1f).toDouble(), 10.0)
    }

    private fun usesZoomRatio(c: CameraCharacteristics) =
        Build.VERSION.SDK_INT >= 30 && c[CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE] != null

    /** The region metering coordinates refer to: the active array (zoom ratio) or the crop region (API 29 zoom). */
    private fun meteringArea(c: CameraCharacteristics): Rect {
        val a = c[CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE]!!
        if (usesZoomRatio(c)) return Rect(0, 0, a.width(), a.height())
        val z = zoom.coerceIn(zoomRange(c).first, zoomRange(c).second)
        val w = (a.width() / z).toInt()
        val h = (a.height() / z).toInt()
        return Rect((a.width() - w) / 2, (a.height() - h) / 2, (a.width() + w) / 2, (a.height() + h) / 2)
    }

    private fun region(c: CameraCharacteristics, p: Pair<Double, Double>): Array<MeteringRectangle> {
        val a = c[CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE]!!
        val area = meteringArea(c)
        val cx = area.left + (p.first * area.width()).toInt()
        val cy = area.top + (p.second * area.height()).toInt()
        val half = min(a.width(), a.height()) / 20
        val r = Rect(max(0, cx - half), max(0, cy - half), min(a.width() - 1, cx + half), min(a.height() - 1, cy + half))
        return arrayOf(MeteringRectangle(r, MeteringRectangle.METERING_WEIGHT_MAX - 1))
    }

    private fun hasCapability(c: CameraCharacteristics, cap: Int) =
        c[CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES]?.contains(cap) == true

    private fun manualFocusOk(c: CameraCharacteristics) =
        (c[CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE] ?: 0f) > 0f &&
            c[CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES]?.contains(CameraMetadata.CONTROL_AF_MODE_OFF) == true

    private fun manualExposureOk(c: CameraCharacteristics) =
        hasCapability(c, CameraMetadata.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_SENSOR) &&
            c[CameraCharacteristics.CONTROL_AE_AVAILABLE_MODES]?.contains(CameraMetadata.CONTROL_AE_MODE_OFF) == true

    private fun currentFocusPosition(): Double? {
        val minD = chars?.get(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE) ?: return null
        val d = lastFocusDistance ?: return null
        // iOS lensPosition: 0 = nearest, 1 = farthest. Camera2: diopters, 0 = infinity, minD = nearest.
        return if (minD > 0) (1 - d / minD).toDouble().coerceIn(0.0, 1.0) else null
    }

    private fun fpsRange(c: CameraCharacteristics, fps: Int): Range<Int> {
        val ranges = c[CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES].orEmpty()
        return ranges.firstOrNull { it.lower == fps && it.upper == fps }
            ?: ranges.filter { it.upper == fps }.maxByOrNull { it.lower }
            ?: ranges.filter { it.upper >= fps }.minByOrNull { it.upper }
            ?: Range(fps, fps)
    }

    /** Builds the repeating request from the wanted settings. */
    private fun updateRequest() {
        val s = session ?: return
        val device = camera ?: return
        val c = chars ?: return
        val f = active ?: return
        val b = try { device.createCaptureRequest(CameraDevice.TEMPLATE_RECORD) } catch (e: Exception) { return }
        b.addTarget(textureSurface!!)
        b[CaptureRequest.CONTROL_MODE] = CameraMetadata.CONTROL_MODE_AUTO
        b[CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE] = fpsRange(c, f.fps)

        val (zlo, zhi) = zoomRange(c)
        val z = zoom.coerceIn(zlo, zhi)
        if (usesZoomRatio(c) && Build.VERSION.SDK_INT >= 30) b[CaptureRequest.CONTROL_ZOOM_RATIO] = z.toFloat()
        else if (z > 1.0) b[CaptureRequest.SCALER_CROP_REGION] = meteringArea(c)

        val afModes = c[CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES] ?: IntArray(0)
        val continuous = when {
            CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO in afModes -> CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO
            CameraMetadata.CONTROL_AF_MODE_AUTO in afModes -> CameraMetadata.CONTROL_AF_MODE_AUTO
            else -> CameraMetadata.CONTROL_AF_MODE_OFF
        }
        val minFocus = c[CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE] ?: 0f
        when (focusMode) {
            ControlMode.locked, ControlMode.manual -> if (manualFocusOk(c)) {
                b[CaptureRequest.CONTROL_AF_MODE] = CameraMetadata.CONTROL_AF_MODE_OFF
                b[CaptureRequest.LENS_FOCUS_DISTANCE] = ((1 - (focusPosition ?: 1.0)) * minFocus).toFloat()
            } else b[CaptureRequest.CONTROL_AF_MODE] = continuous
            ControlMode.point -> {
                b[CaptureRequest.CONTROL_AF_MODE] = continuous
                val p = focusPoint
                if (p != null && (c[CameraCharacteristics.CONTROL_MAX_REGIONS_AF] ?: 0) > 0) b[CaptureRequest.CONTROL_AF_REGIONS] = region(c, p)
            }
            ControlMode.auto -> b[CaptureRequest.CONTROL_AF_MODE] = continuous
        }

        val step = c[CameraCharacteristics.CONTROL_AE_COMPENSATION_STEP]?.toDouble() ?: 0.0
        val comp = c[CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE]
        if (step > 0 && comp != null) b[CaptureRequest.CONTROL_AE_EXPOSURE_COMPENSATION] = (bias / step).roundToInt().coerceIn(comp.lower, comp.upper)
        when (exposureMode) {
            ControlMode.manual -> if (manualExposureOk(c)) {
                b[CaptureRequest.CONTROL_AE_MODE] = CameraMetadata.CONTROL_AE_MODE_OFF
                val isoR = c[CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE]
                val expR = c[CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE]
                val frameNs = 1_000_000_000L / f.fps
                val iso = manualIso ?: lastIso ?: 100
                val shutter = manualShutterNs ?: lastExposureNs ?: (frameNs / 2)
                b[CaptureRequest.SENSOR_SENSITIVITY] = if (isoR != null) iso.coerceIn(isoR.lower, isoR.upper) else iso
                b[CaptureRequest.SENSOR_EXPOSURE_TIME] = min(if (expR != null) shutter.coerceIn(expR.lower, expR.upper) else shutter, frameNs)
                b[CaptureRequest.SENSOR_FRAME_DURATION] = frameNs
            } else b[CaptureRequest.CONTROL_AE_MODE] = CameraMetadata.CONTROL_AE_MODE_ON
            ControlMode.locked -> { b[CaptureRequest.CONTROL_AE_MODE] = CameraMetadata.CONTROL_AE_MODE_ON; b[CaptureRequest.CONTROL_AE_LOCK] = true }
            ControlMode.point -> {
                b[CaptureRequest.CONTROL_AE_MODE] = CameraMetadata.CONTROL_AE_MODE_ON
                val p = exposurePoint
                if (p != null && (c[CameraCharacteristics.CONTROL_MAX_REGIONS_AE] ?: 0) > 0) b[CaptureRequest.CONTROL_AE_REGIONS] = region(c, p)
            }
            ControlMode.auto -> b[CaptureRequest.CONTROL_AE_MODE] = CameraMetadata.CONTROL_AE_MODE_ON
        }

        when (wbMode) {
            ControlMode.locked -> { b[CaptureRequest.CONTROL_AWB_MODE] = CameraMetadata.CONTROL_AWB_MODE_AUTO; b[CaptureRequest.CONTROL_AWB_LOCK] = true }
            ControlMode.manual -> b[CaptureRequest.CONTROL_AWB_MODE] = wbPreset(c)?.first ?: CameraMetadata.CONTROL_AWB_MODE_AUTO
            else -> b[CaptureRequest.CONTROL_AWB_MODE] = CameraMetadata.CONTROL_AWB_MODE_AUTO
        }

        if (c[CameraCharacteristics.FLASH_INFO_AVAILABLE] == true) {
            b[CaptureRequest.FLASH_MODE] = if (torchOn) CameraMetadata.FLASH_MODE_TORCH else CameraMetadata.FLASH_MODE_OFF
        }
        if (c[CameraCharacteristics.CONTROL_AVAILABLE_VIDEO_STABILIZATION_MODES]?.contains(CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON) == true) {
            b[CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE] =
                if (stabilization) CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON else CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_OFF
        }
        try {
            s.setRepeatingRequest(b.build(), object : CameraCaptureSession.CaptureCallback() {
                override fun onCaptureCompleted(session: CameraCaptureSession, request: CaptureRequest, result: TotalCaptureResult) {
                    result[CaptureResult.SENSOR_SENSITIVITY]?.let { lastIso = it }
                    result[CaptureResult.SENSOR_EXPOSURE_TIME]?.let { lastExposureNs = it }
                    result[CaptureResult.LENS_FOCUS_DISTANCE]?.let { lastFocusDistance = it }
                }
            }, handler)
        } catch (e: Exception) {
            Log.w(TAG, "setRepeatingRequest", e)
        }
    }

    /**
     * Manual white balance = the nearest AWB preset to the asked kelvin.
     * ponytail: presets only; true kelvin needs per-device colour-correction gains (MANUAL_POST_PROCESSING).
     */
    private fun wbPreset(c: CameraCharacteristics): Pair<Int, Int>? {
        val k = wbKelvin ?: return null
        val modes = c[CameraCharacteristics.CONTROL_AWB_AVAILABLE_MODES] ?: IntArray(0)
        return WB_PRESETS.filter { it.first in modes }.minByOrNull { abs(it.second - k) }
    }

    // ---- thermal (§9)

    private fun thermalChanged(t: ThermalState) {
        val previous = thermal
        thermal = t
        val current = active ?: wanted
        when (t) {
            ThermalState.critical -> store.update { it.copy(stepDown = PhoneState.StepDown(current, null, "thermal critical")) }
            ThermalState.serious -> if (previous != ThermalState.serious || SystemClock.elapsedRealtime() - lastStepDown > 120_000) {
                val next = ThermalPolicy.next(current, ThermalState.serious)
                if (next != null && next != current) {
                    lastStepDown = SystemClock.elapsedRealtime()
                    stepped = next
                    if (camera != null) configure()
                    store.update { it.copy(stepDown = PhoneState.StepDown(current, next, "thermal serious")) }
                }
                // Step again in 2 minutes if it stays serious.
                handler.postDelayed({ if (thermal == ThermalState.serious) thermalChanged(ThermalState.serious) }, 121_000)
            }
            else -> {}
        }
        updateRunning()
    }

    // ---- lenses and State (§9)

    /** Camera ids per lens: the first back camera is "wide"; other back cameras by field of view. */
    private fun findLenses(): Map<LensId, String> {
        val out = linkedMapOf<LensId, String>()
        val usable = manager.cameraIdList.mapNotNull { id ->
            val c = runCatching { manager.getCameraCharacteristics(id) }.getOrNull() ?: return@mapNotNull null
            if (!hasCapability(c, CameraMetadata.REQUEST_AVAILABLE_CAPABILITIES_BACKWARD_COMPATIBLE)) return@mapNotNull null
            id to c
        }
        fun eq(c: CameraCharacteristics): Double? {
            val focal = c[CameraCharacteristics.LENS_INFO_AVAILABLE_FOCAL_LENGTHS]?.firstOrNull() ?: return null
            val width = c[CameraCharacteristics.SENSOR_INFO_PHYSICAL_SIZE]?.width ?: return null
            return focal / width.toDouble()
        }
        val backs = usable.filter { it.second[CameraCharacteristics.LENS_FACING] == CameraMetadata.LENS_FACING_BACK }
        backs.firstOrNull()?.let { (id, main) ->
            out[LensId.wide] = id
            val mainEq = eq(main)
            for ((other, c) in backs.drop(1)) {
                val r = (eq(c) ?: continue) / (mainEq ?: break)
                if (r < 0.8) out.putIfAbsent(LensId.ultra, other)
                if (r > 1.4) out.putIfAbsent(LensId.tele, other)
            }
        }
        usable.firstOrNull { it.second[CameraCharacteristics.LENS_FACING] == CameraMetadata.LENS_FACING_FRONT }?.let { out[LensId.front] = it.first }
        if (LensId.wide !in out) usable.firstOrNull()?.let { out[LensId.wide] = it.first } // e.g. a front-only tablet
        if (lens !in out) lens = out.keys.firstOrNull() ?: LensId.wide
        return out
    }

    private fun publishLenses() {
        val names = mapOf(LensId.ultra to "Ultra Wide", LensId.wide to "Wide", LensId.tele to "Telephoto", LensId.front to "Front")
        val lenses = LensId.entries.mapNotNull { id ->
            val c = runCatching { manager.getCameraCharacteristics(lensIds[id] ?: return@mapNotNull null) }.getOrNull() ?: return@mapNotNull null
            val (lo, hi) = zoomRange(c)
            PhoneState.Lens(id.name, names.getValue(id), lo, hi)
        }
        val c = chars ?: lensIds[lens]?.let { runCatching { manager.getCameraCharacteristics(it) }.getOrNull() }
        val formats = c?.let { ch -> FormatChooser.supported(candidates(ch)).filter { VideoEncoder.canEncode(it.w, it.h, it.fps) } }
        store.update { it.copy(lenses = lenses, activeLens = lens.name, formats = formats ?: VideoFormat.OFFERED) }
        publish()
    }

    private fun publish() {
        val f = active ?: stepped ?: wanted
        val size = sentSize()
        val bitrate = EncoderConfig.forFormat(size?.first ?: f.w, size?.second ?: f.h, f.fps, bitrateOverride).bitrate
        val c = chars
        val running = camera != null && framesFlowing
        store.update { s ->
            var n = s.copy(
                streaming = streaming && running && encoder != null,
                codec = encoder?.let { if (it.hevc) "hevc" else "h264" } ?: s.codec,
                activeLens = lens.name,
                activeFormat = f,
                sentSize = size?.let { PhoneState.Size(it.first, it.second) },
                bitrateMbps = bitrate / 1_000_000.0,
                stabilization = stabilization,
                mirror = mirror,
                orientation = orientation.name,
                torch = PhoneState.Torch(torchOn && running, c?.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true),
            )
            if (c != null) {
                val (lo, hi) = zoomRange(c)
                val isoR = c[CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE]
                val expR = c[CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE]
                val step = c[CameraCharacteristics.CONTROL_AE_COMPENSATION_STEP]?.toDouble() ?: 0.0
                val comp = c[CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE]
                n = n.copy(
                    zoom = zoom.coerceIn(lo, hi),
                    focus = if (FocusCaps.adjustable(c[CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE])) PhoneState.Focus(focusMode.name, currentFocusPosition()) else null,
                    exposure = PhoneState.Exposure(
                        mode = exposureMode.name, bias = bias, iso = lastIso?.toDouble(),
                        shutterUs = lastExposureNs?.let { (it / 1000.0).roundToInt().toDouble() },
                        minIso = isoR?.lower?.toDouble(), maxIso = isoR?.upper?.toDouble(),
                        minShutterUs = expR?.lower?.let { (it / 1000.0).roundToInt().toDouble() },
                        maxShutterUs = expR?.upper?.let { min(it, 1_000_000_000L / f.fps) / 1000.0 }?.roundToInt()?.toDouble(),
                        minBias = comp?.let { it.lower * step }, maxBias = comp?.let { it.upper * step },
                    ),
                    whiteBalance = PhoneState.WhiteBalance(wbMode.name, if (wbMode == ControlMode.manual) wbPreset(c)?.second?.toDouble() else null),
                )
            }
            n
        }
    }

    companion object {
        private const val TAG = "CameraEngine"
        /** AWB preset → nominal colour temperature. */
        private val WB_PRESETS = listOf(
            CameraMetadata.CONTROL_AWB_MODE_INCANDESCENT to 2700,
            CameraMetadata.CONTROL_AWB_MODE_WARM_FLUORESCENT to 3000,
            CameraMetadata.CONTROL_AWB_MODE_FLUORESCENT to 4200,
            CameraMetadata.CONTROL_AWB_MODE_DAYLIGHT to 5500,
            CameraMetadata.CONTROL_AWB_MODE_CLOUDY_DAYLIGHT to 6500,
            CameraMetadata.CONTROL_AWB_MODE_SHADE to 7500,
        )
    }
}
