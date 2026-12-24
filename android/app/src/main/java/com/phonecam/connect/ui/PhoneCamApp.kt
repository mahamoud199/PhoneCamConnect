package com.phonecam.connect.ui

import android.Manifest
import android.annotation.SuppressLint
import android.content.pm.PackageManager
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.os.Build
import android.util.Log
import android.util.Range
import android.util.Size
import android.view.MotionEvent
import android.view.OrientationEventListener
import android.view.Surface
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.camera2.interop.Camera2CameraControl
import androidx.camera.camera2.interop.Camera2Interop
import androidx.camera.camera2.interop.CaptureRequestOptions
import androidx.camera.core.*
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.camera.view.PreviewView
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.phonecam.connect.R
import com.phonecam.connect.bluetooth.BluetoothControl
import com.phonecam.connect.bluetooth.BluetoothState
import com.phonecam.connect.data.SettingsRepository
import com.phonecam.connect.data.TrustedPc
import com.phonecam.connect.net.BtH264Config
import com.phonecam.connect.net.BtVideoConfig
import com.phonecam.connect.net.PairingRequestInfo
import com.phonecam.connect.net.PhoneCamServer
import com.phonecam.connect.net.Protocol
import com.phonecam.connect.service.StreamingService
import com.phonecam.connect.stream.H264Encoder
import com.phonecam.connect.stream.SurfaceEncoderBridge
import com.phonecam.connect.stream.YuvConverter
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.json.JSONObject
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicReference

private data class StatusSnapshot(
    val streaming: Boolean = false,
    val camera: String = "back",
    val width: Int = 1280,
    val height: Int = 720,
    val fps: Int = 30,
    val bitrateKbps: Int = 4000,
    val flash: Boolean = false,
    val hasFlash: Boolean = true,
    val zoom: Float = 1.0f,
    val minZoom: Float = 1.0f,
    val maxZoom: Float = 1.0f,
    val exposureEv: Int = 0,
    val minExposureEv: Int = 0,
    val maxExposureEv: Int = 0,
    val wbMode: String = "auto",
    val afMode: String = "auto",
    val rotationDeg: Int = 0
)

@SuppressLint("UnsafeOptInUsageError")
@Composable
fun PhoneCamApp() {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val view = LocalView.current
    val settings = remember { SettingsRepository(context) }
    val scope = rememberCoroutineScope()

    var hasCameraPermission by remember {
        mutableStateOf(
            ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) ==
                PackageManager.PERMISSION_GRANTED
        )
    }

    val permissionsToRequest = remember {
        buildList {
            add(Manifest.permission.CAMERA)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                add(Manifest.permission.BLUETOOTH_CONNECT)
                add(Manifest.permission.BLUETOOTH_ADVERTISE)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                add(Manifest.permission.POST_NOTIFICATIONS)
            }
        }.toTypedArray()
    }

    var config by remember { mutableStateOf(Protocol.VideoConfig.STANDARD) }
    var streaming by remember { mutableStateOf(false) }
    var btVideoStreaming by remember { mutableStateOf(false) }
    var btH264Streaming by remember { mutableStateOf(false) }
    var elapsedSeconds by remember { mutableStateOf(0) }
    var status by remember { mutableStateOf(context.getString(R.string.waiting_pc)) }
    var tcpClientName by remember { mutableStateOf<String?>(null) }
    var btClientName by remember { mutableStateOf<String?>(null) }
    var localIp by remember { mutableStateOf(PhoneCamServer.getLocalIpAddress() ?: "—") }
    var deviceIdText by remember { mutableStateOf("—") }
    var keepScreenOnSetting by remember { mutableStateOf(true) }
    var dimScreenSetting by remember { mutableStateOf(false) }
    var dimOverlayVisible by remember { mutableStateOf(false) }
    var rotationLock by remember { mutableStateOf("auto") }
    var detectedRotationDeg by remember { mutableStateOf(0) }
    var sensorRotationDeg by remember { mutableStateOf(0) }
    var hasFlash by remember { mutableStateOf(true) }
    var showSettings by remember { mutableStateOf(false) }
    var btState by remember { mutableStateOf(BluetoothState.STARTING) }
    var rebindNonce by remember { mutableStateOf(0) }
    var activityVisible by remember { mutableStateOf(true) }
    var trustedPcs by remember { mutableStateOf<List<TrustedPc>>(emptyList()) }

    var zoomRatio by remember { mutableStateOf(1.0f) }
    var minZoom by remember { mutableStateOf(1.0f) }
    var maxZoom by remember { mutableStateOf(1.0f) }
    var exposureEv by remember { mutableStateOf(0) }
    var minExposureEv by remember { mutableStateOf(0) }
    var maxExposureEv by remember { mutableStateOf(0) }
    var wbMode by remember { mutableStateOf("auto") }
    var afMode by remember { mutableStateOf("auto") }

    // Thread-safe immutable snapshot for IO / Bluetooth threads (avoids reading Compose state off main thread).
    val snapshotRef = remember { AtomicReference(StatusSnapshot()) }
    val trustedPcsRef = remember { AtomicReference<List<TrustedPc>>(emptyList()) }
    val sensorRotationRef = remember { java.util.concurrent.atomic.AtomicInteger(0) }
    val activeAnalysisRef = remember { AtomicReference<ImageAnalysis?>(null) }
    val activeEncoderPreviewRef = remember { AtomicReference<Preview?>(null) }
    var useSurfaceMode by remember { mutableStateOf(true) }
    val surfaceBridge = remember {
        SurfaceEncoderBridge().also {
            if (!it.start()) Log.w("PhoneCam", "SurfaceEncoderBridge unavailable; using YUV fallback")
        }
    }

    fun publishSnapshot() {
        val effectiveRotation = when (rotationLock) {
            "0" -> 0
            "90" -> 90
            "180" -> 180
            "270" -> 270
            else -> sensorRotationDeg
        }
        snapshotRef.set(
            StatusSnapshot(
                streaming = streaming,
                camera = config.camera,
                width = config.width,
                height = config.height,
                fps = config.fps,
                bitrateKbps = config.bitrateKbps,
                flash = config.flash && hasFlash,
                hasFlash = hasFlash,
                zoom = zoomRatio,
                minZoom = minZoom,
                maxZoom = maxZoom,
                exposureEv = exposureEv,
                minExposureEv = minExposureEv,
                maxExposureEv = maxExposureEv,
                wbMode = wbMode,
                afMode = afMode,
                rotationDeg = effectiveRotation
            )
        )
    }

    LaunchedEffect(
        streaming, config, hasFlash, zoomRatio, minZoom, maxZoom,
        exposureEv, minExposureEv, maxExposureEv, wbMode, afMode,
        rotationLock, detectedRotationDeg, sensorRotationDeg
    ) {
        publishSnapshot()
    }

    DisposableEffect(context) {
        val listener = object : OrientationEventListener(context) {
            override fun onOrientationChanged(orientation: Int) {
                if (orientation == ORIENTATION_UNKNOWN) return
                val snapped = when (orientation) {
                    in 45..134 -> 270
                    in 135..224 -> 180
                    in 225..314 -> 90
                    else -> 0
                }
                if (snapped != detectedRotationDeg) {
                    detectedRotationDeg = snapped
                    val surfRot = when (snapped) {
                        90 -> Surface.ROTATION_90
                        180 -> Surface.ROTATION_180
                        270 -> Surface.ROTATION_270
                        else -> Surface.ROTATION_0
                    }
                    try { activeAnalysisRef.get()?.targetRotation = surfRot } catch (_: Exception) {}
                    try { activeEncoderPreviewRef.get()?.targetRotation = surfRot } catch (_: Exception) {}
                }
            }
        }
        if (listener.canDetectOrientation()) listener.enable()
        onDispose { listener.disable() }
    }

    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, event ->
            when (event) {
                Lifecycle.Event.ON_START, Lifecycle.Event.ON_RESUME -> activityVisible = true
                Lifecycle.Event.ON_STOP -> activityVisible = false
                else -> {}
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    var pendingPairing by remember { mutableStateOf<PairingRequestInfo?>(null) }
    var pairingDecision by remember { mutableStateOf<CompletableDeferred<Boolean>?>(null) }

    var encoder by remember { mutableStateOf<H264Encoder?>(null) }
    var server by remember { mutableStateOf<PhoneCamServer?>(null) }
    var btControl by remember { mutableStateOf<BluetoothControl?>(null) }
    var activeCamera by remember { mutableStateOf<Camera?>(null) }
    var cameraProvider by remember { mutableStateOf<ProcessCameraProvider?>(null) }

    // Single persistent PreviewView avoids surface teardown races when toggling front/back cameras.
    val previewView = remember { PreviewView(context) }
    val encoderRef = remember { AtomicReference<H264Encoder?>(null) }
    val btEncoderRef = remember { AtomicReference<H264Encoder?>(null) }
    val btBitrateRef = remember { java.util.concurrent.atomic.AtomicInteger(450) }
    val btVideoCfgRef = remember { AtomicReference<BtVideoConfig?>(null) }
    val lastBtFrameMsRef = remember { java.util.concurrent.atomic.AtomicLong(0L) }
    val yuvConverter = remember { YuvConverter() }
    val analysisExecutor = remember { Executors.newSingleThreadExecutor() }

    val btActionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) {
        btControl?.start()
    }

    val permissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { results ->
        hasCameraPermission = results[Manifest.permission.CAMERA] == true ||
            ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) ==
            PackageManager.PERMISSION_GRANTED
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S ||
            results[Manifest.permission.BLUETOOTH_CONNECT] == true
        ) {
            btControl?.start()
        }
    }

    LaunchedEffect(Unit) {
        val missing = permissionsToRequest.any {
            ContextCompat.checkSelfPermission(context, it) != PackageManager.PERMISSION_GRANTED
        }
        if (missing) permissionLauncher.launch(permissionsToRequest)

        val future = ProcessCameraProvider.getInstance(context)
        future.addListener({
            try {
                cameraProvider = future.get()
            } catch (e: Exception) {
                Log.e("PhoneCam", "CameraProvider init failed", e)
                status = context.getString(R.string.camera_error, e.message ?: context.getString(R.string.unknown_error))
            }
        }, ContextCompat.getMainExecutor(context))
    }

    fun applyCamera2Controls(cam: Camera?, wb: String, af: String) {
        cam ?: return
        try {
            val c2 = Camera2CameraControl.from(cam.cameraControl)
            val awbInt = when (wb) {
                "daylight" -> CaptureRequest.CONTROL_AWB_MODE_DAYLIGHT
                "cloudy" -> CaptureRequest.CONTROL_AWB_MODE_CLOUDY_DAYLIGHT
                "tungsten" -> CaptureRequest.CONTROL_AWB_MODE_INCANDESCENT
                "fluorescent" -> CaptureRequest.CONTROL_AWB_MODE_FLUORESCENT
                else -> CaptureRequest.CONTROL_AWB_MODE_AUTO
            }
            val afInt = if (af == "locked") {
                CaptureRequest.CONTROL_AF_MODE_AUTO
            } else {
                CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO
            }
            val opts = CaptureRequestOptions.Builder()
                .setCaptureRequestOption(CaptureRequest.CONTROL_AWB_MODE, awbInt)
                .setCaptureRequestOption(CaptureRequest.CONTROL_AF_MODE, afInt)
                .build()
            c2.setCaptureRequestOptions(opts)
        } catch (e: Exception) {
            Log.w("PhoneCam", "applyCamera2Controls failed", e)
        }
    }

    fun applyCameraControlUpdate(update: Protocol.CameraControlUpdate) {
        val cam = activeCamera
        if (update.zoom != null) {
            val clamped = update.zoom.coerceIn(minZoom, maxZoom)
            zoomRatio = clamped
            try { cam?.cameraControl?.setZoomRatio(clamped) } catch (_: Exception) {}
        }
        if (update.exposureEv != null && maxExposureEv >= minExposureEv) {
            val clamped = update.exposureEv.coerceIn(minExposureEv, maxExposureEv)
            exposureEv = clamped
            try { cam?.cameraControl?.setExposureCompensationIndex(clamped) } catch (_: Exception) {}
        }
        var c2Changed = false
        if (update.wbMode != null && update.wbMode != wbMode) {
            wbMode = update.wbMode
            c2Changed = true
        }
        if (update.afMode != null && update.afMode != afMode) {
            afMode = update.afMode
            c2Changed = true
        }
        if (c2Changed) {
            applyCamera2Controls(cam, wbMode, afMode)
        }
        if (update.triggerFocus && cam != null) {
            try {
                val point = previewView.meteringPointFactory.createPoint(
                    previewView.width.coerceAtLeast(1) / 2f,
                    previewView.height.coerceAtLeast(1) / 2f
                )
                cam.cameraControl.startFocusAndMetering(FocusMeteringAction.Builder(point).build())
            } catch (_: Exception) {}
        }
        publishSnapshot()
        server?.notifyStatusChanged()
    }

    fun stopBtH264Internal() {
        val old = btEncoderRef.getAndSet(null)
        if (old != null) {
            if (old.isSurfaceMode) surfaceBridge.detachEncoder(old)
            old.stop()
        }
        btH264Streaming = false
        if (!streaming && !btVideoStreaming) {
            StreamingService.stop(context)
            status = context.getString(R.string.waiting_pc)
        }
    }

    fun startBtH264Internal(cfg: BtH264Config) {
        stopBtH264Internal()
        var enc: H264Encoder? = null
        try {
            btBitrateRef.set(cfg.bitrateKbps)
            val trySurface = useSurfaceMode && surfaceBridge.isReady
            enc = H264Encoder(
                width = cfg.width,
                height = cfg.height,
                fps = cfg.fps,
                initialBitrateKbps = cfg.bitrateKbps,
                iFrameIntervalSec = 4,
                useSurface = trySurface
            ) { data, key, pts, isCfg ->
                server?.sendBluetoothH264Frame(data, key, pts, isCfg)
            }
            enc.start()
            if (enc.isSurfaceMode) {
                val surf = enc.inputSurface
                if (surf == null || !surfaceBridge.attachEncoder(enc, surf, cfg.width, cfg.height, cfg.fps)) {
                    throw IllegalStateException("Failed to attach BT encoder Surface")
                }
            }
            btEncoderRef.set(enc)
            btH264Streaming = true
            val lbl = context.getString(R.string.bt_h264_label, cfg.width, cfg.height, cfg.fps, cfg.bitrateKbps)
            status = lbl
            if (!streaming) StreamingService.start(context, lbl)
            enc.requestKeyFrame()
        } catch (e: Exception) {
            enc?.let {
                if (it.isSurfaceMode) surfaceBridge.detachEncoder(it)
                it.stop()
            }
            if (useSurfaceMode && surfaceBridge.isReady) {
                Log.w("PhoneCam", "BT H.264 Surface mode failed; retrying YUV fallback", e)
                useSurfaceMode = false
                startBtH264Internal(cfg)
            } else {
                Log.e("PhoneCam", "Failed to start BT H264 encoder", e)
                status = context.getString(R.string.bt_h264_error, e.message ?: context.getString(R.string.unknown_error))
            }
        }
    }

    fun startStreamingInternal() {
        if (streaming) return
        if (btH264Streaming) stopBtH264Internal()
        val activeConfig = config
        var enc: H264Encoder? = null
        try {
            val trySurface = useSurfaceMode && surfaceBridge.isReady
            enc = H264Encoder(
                width = activeConfig.width,
                height = activeConfig.height,
                fps = activeConfig.fps,
                initialBitrateKbps = activeConfig.bitrateKbps,
                useSurface = trySurface
            ) { data, key, pts, isCfg ->
                server?.sendVideoFrame(data, key, pts, isCfg)
            }
            enc.start()
            if (enc.isSurfaceMode) {
                val surf = enc.inputSurface
                if (surf == null || !surfaceBridge.attachEncoder(enc, surf, activeConfig.width, activeConfig.height, activeConfig.fps)) {
                    throw IllegalStateException("Failed to attach encoder Surface")
                }
            }
            encoder = enc
            encoderRef.set(enc)
            streaming = true
            dimOverlayVisible = dimScreenSetting
            val label = context.getString(R.string.streaming_label, activeConfig.width, activeConfig.height, activeConfig.fps)
            status = label
            StreamingService.start(context, label)
            publishSnapshot()
            server?.notifyStatusChanged()
        } catch (e: Exception) {
            enc?.let {
                if (it.isSurfaceMode) surfaceBridge.detachEncoder(it)
                it.stop()
            }
            if (useSurfaceMode && surfaceBridge.isReady) {
                Log.w("PhoneCam", "H.264 Surface mode failed; retrying YUV fallback", e)
                useSurfaceMode = false
                startStreamingInternal()
            } else {
                Log.e("PhoneCam", "Failed to start encoder", e)
                status = context.getString(R.string.encoder_error, e.message ?: context.getString(R.string.unknown_error))
            }
        }
    }

    fun stopStreamingInternal() {
        val oldEnc = encoderRef.getAndSet(null) ?: encoder
        if (oldEnc != null) {
            if (oldEnc.isSurfaceMode) surfaceBridge.detachEncoder(oldEnc)
            oldEnc.stop()
        }
        encoder = null
        streaming = false
        dimOverlayVisible = false
        val oldBtEnc = btEncoderRef.getAndSet(null)
        if (oldBtEnc != null) {
            if (oldBtEnc.isSurfaceMode) surfaceBridge.detachEncoder(oldBtEnc)
            oldBtEnc.stop()
        }
        btH264Streaming = false
        StreamingService.stop(context)
        status = context.getString(R.string.waiting_pc)
        publishSnapshot()
        server?.notifyStatusChanged()
    }

    fun applyConfig(next: Protocol.VideoConfig, persist: Boolean = true) {
        val geometryOrFpsChanged = next.width != config.width || next.height != config.height ||
            next.fps != config.fps
        val bitrateOnlyChanged = !geometryOrFpsChanged && next.bitrateKbps != config.bitrateKbps
        val cameraChanged = next.camera != config.camera
        val effectiveFlash = if (next.camera == "front") false else next.flash
        val normalized = next.copy(flash = effectiveFlash)
        val flashChanged = normalized.flash != config.flash

        config = normalized
        server?.config = normalized
        if (flashChanged && !cameraChanged) {
            try {
                activeCamera?.cameraControl?.enableTorch(normalized.flash && hasFlash)
            } catch (_: Exception) {}
        }
        if (persist) {
            scope.launch { settings.setCamera(normalized.camera) }
        }
        if (streaming && geometryOrFpsChanged) {
            stopStreamingInternal()
            startStreamingInternal()
        } else if (streaming && bitrateOnlyChanged) {
            encoderRef.get()?.updateBitrate(normalized.bitrateKbps)
        } else if (streaming && cameraChanged) {
            encoderRef.get()?.requestKeyFrame()
        }
        publishSnapshot()
        server?.notifyStatusChanged()
    }

    // Bind / rebind CameraX cleanly (including fps AE range for 60 FPS Smooth preset!).
    LaunchedEffect(
        cameraProvider,
        hasCameraPermission,
        config.camera,
        config.width,
        config.height,
        config.fps,
        streaming,
        btVideoStreaming,
        btH264Streaming,
        useSurfaceMode,
        activityVisible,
        rebindNonce
    ) {
        val provider = cameraProvider ?: return@LaunchedEffect
        if (!hasCameraPermission) return@LaunchedEffect

        val useBackgroundService = (streaming || btVideoStreaming || btH264Streaming) && !activityVisible
        if (useBackgroundService) {
            var waited = 0
            while (StreamingService.activeLifecycleOwner == null && waited < 10) {
                delay(100)
                waited++
            }
        }
        val targetOwner = if (useBackgroundService) {
            StreamingService.activeLifecycleOwner ?: return@LaunchedEffect
        } else {
            if (!activityVisible) {
                try { provider.unbindAll() } catch (_: Exception) {}
                return@LaunchedEffect
            }
            lifecycleOwner
        }

        val bindCam = config.camera
        // In BT-only video mode (when H.264 stream isn't active), bind CameraX at 640x480
        // instead of 1080p — slashes CPU work, phone heat, and latency!
        val useLowResForBt = (btVideoStreaming || btH264Streaming) && !streaming
        val bindW = if (useLowResForBt) 640 else config.width
        val bindH = if (useLowResForBt) 480 else config.height
        val bindFps = if (useLowResForBt) (if (btH264Streaming) 15 else 30) else config.fps
        try {
            val resSelector = ResolutionSelector.Builder()
                .setResolutionStrategy(
                    ResolutionStrategy(
                        Size(bindW, bindH),
                        ResolutionStrategy.FALLBACK_RULE_CLOSEST_HIGHER_THEN_LOWER
                    )
                )
                .build()
            val initSurfRot = when (detectedRotationDeg) {
                90 -> Surface.ROTATION_90
                180 -> Surface.ROTATION_180
                270 -> Surface.ROTATION_270
                else -> Surface.ROTATION_0
            }
            // Query the REAL supported AE FPS ranges for this exact lens (front/back)!
            // HONOR X9d Front only supports [10,30] (no [30,30], no [30,60], no [60,60]!).
            val desiredFacing = if (bindCam == "front") CameraCharacteristics.LENS_FACING_FRONT else CameraCharacteristics.LENS_FACING_BACK
            val bestRange: Range<Int>? = try {
                val cm = context.getSystemService(android.content.Context.CAMERA_SERVICE) as? CameraManager
                val camId = cm?.cameraIdList?.firstOrNull { id ->
                    cm.getCameraCharacteristics(id).get(CameraCharacteristics.LENS_FACING) == desiredFacing
                }
                val ranges = camId?.let {
                    cm.getCameraCharacteristics(it).get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES)
                }
                ranges?.filter { it.upper <= bindFps }
                    ?.maxWithOrNull(compareBy<Range<Int>>({ it.upper }, { it.lower }))
                    ?: ranges?.maxWithOrNull(compareBy<Range<Int>>({ it.upper }, { it.lower }))
            } catch (_: Exception) { null }

            val surfaceActive = useSurfaceMode && surfaceBridge.isReady && !btVideoStreaming
            val useCases = mutableListOf<UseCase>()
            var boundAnalysis: ImageAnalysis? = null
            var boundEncoderPreview: Preview? = null

            if (surfaceActive) {
                val encPreviewBuilder = Preview.Builder()
                    .setResolutionSelector(resSelector)
                    .setTargetRotation(initSurfRot)
                if (bestRange != null) {
                    Camera2Interop.Extender(encPreviewBuilder).setCaptureRequestOption(
                        CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE,
                        bestRange
                    )
                }
                val encPreview = encPreviewBuilder.build().also {
                    it.setSurfaceProvider(surfaceBridge.glExecutor) { request ->
                        request.setTransformationInfoListener(analysisExecutor) { info ->
                            val rotDeg = info.rotationDegrees
                            if (rotDeg != sensorRotationRef.getAndSet(rotDeg)) {
                                scope.launch(Dispatchers.Main) {
                                    sensorRotationDeg = rotDeg
                                    publishSnapshot()
                                    server?.notifyStatusChanged()
                                }
                            }
                        }
                        surfaceBridge.provideCameraSurface(request)
                    }
                }
                boundEncoderPreview = encPreview
                useCases.add(encPreview)
                activeEncoderPreviewRef.set(encPreview)
                activeAnalysisRef.set(null)
                Log.i("PhoneCam", "Selected AE FPS range (SURFACE) for $bindCam (target=$bindFps): $bestRange")
            } else {
                val analysisBuilder = ImageAnalysis.Builder()
                    .setResolutionSelector(resSelector)
                    .setTargetRotation(initSurfRot)
                    .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
                    .setOutputImageFormat(ImageAnalysis.OUTPUT_IMAGE_FORMAT_YUV_420_888)
                if (bestRange != null) {
                    Camera2Interop.Extender(analysisBuilder).setCaptureRequestOption(
                        CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE,
                        bestRange
                    )
                }
                val analysis = analysisBuilder.build()
                boundAnalysis = analysis
                activeAnalysisRef.set(analysis)
                activeEncoderPreviewRef.set(null)
                Log.i("PhoneCam", "Selected AE FPS range (YUV) for $bindCam (target=$bindFps): $bestRange")

                analysis.setAnalyzer(analysisExecutor) { image ->
                    try {
                        val rotDeg = image.imageInfo.rotationDegrees
                        if (rotDeg != sensorRotationRef.getAndSet(rotDeg)) {
                            scope.launch(Dispatchers.Main) {
                                sensorRotationDeg = rotDeg
                                publishSnapshot()
                                server?.notifyStatusChanged()
                            }
                        }
                        val enc = encoderRef.get()
                        if (enc != null && enc.running && !enc.isSurfaceMode) {
                            enc.offerImage(image, yuvConverter, System.nanoTime() / 1000L)
                        } else {
                            val btEnc = btEncoderRef.get()
                            if (btEnc != null && btEnc.running && !btEnc.isSurfaceMode) {
                                btEnc.offerImage(image, yuvConverter, System.nanoTime() / 1000L)
                            }
                        }
                        val btCfg = btVideoCfgRef.get()
                        if (btCfg != null) {
                            val nowMs = System.currentTimeMillis()
                            val intervalMs = (1000L / btCfg.fps.coerceAtLeast(1))
                            if (nowMs - lastBtFrameMsRef.get() >= intervalMs) {
                                lastBtFrameMsRef.set(nowMs)
                                val jpeg = yuvConverter.encodeJpegNv21(image, btCfg.width, btCfg.height, btCfg.quality)
                                if (jpeg != null) {
                                    server?.sendBluetoothJpegFrame(jpeg, btCfg.width, btCfg.height)
                                }
                            }
                        }
                    } catch (e: Exception) {
                        Log.w("PhoneCam", "frame error", e)
                    } finally {
                        image.close()
                    }
                }
                useCases.add(analysis)
            }

            val selector = if (bindCam == "front") {
                CameraSelector.DEFAULT_FRONT_CAMERA
            } else {
                CameraSelector.DEFAULT_BACK_CAMERA
            }
            provider.unbindAll()
            if (!useBackgroundService) {
                val preview = Preview.Builder().build().also {
                    it.setSurfaceProvider(previewView.surfaceProvider)
                }
                useCases.add(0, preview)
            }
            val camera = provider.bindToLifecycle(targetOwner, selector, *useCases.toTypedArray())
            activeCamera = camera
            hasFlash = camera.cameraInfo.hasFlashUnit()
            val zState = camera.cameraInfo.zoomState.value
            minZoom = zState?.minZoomRatio ?: 1.0f
            maxZoom = zState?.maxZoomRatio ?: 1.0f
            zoomRatio = zoomRatio.coerceIn(minZoom, maxZoom)
            try { camera.cameraControl.setZoomRatio(zoomRatio) } catch (_: Exception) {}

            val evState = camera.cameraInfo.exposureState
            minExposureEv = evState.exposureCompensationRange.lower
            maxExposureEv = evState.exposureCompensationRange.upper
            exposureEv = exposureEv.coerceIn(minExposureEv, maxExposureEv)
            try { camera.cameraControl.setExposureCompensationIndex(exposureEv) } catch (_: Exception) {}

            applyCamera2Controls(camera, wbMode, afMode)

            if (hasFlash) {
                camera.cameraControl.enableTorch(config.flash)
            } else if (config.flash) {
                config = config.copy(flash = false)
                server?.config = config
            }

            if (!useBackgroundService) {
                previewView.setOnTouchListener { v, event ->
                    if (event.action == MotionEvent.ACTION_UP) {
                        val point = previewView.meteringPointFactory.createPoint(event.x, event.y)
                        camera.cameraControl.startFocusAndMetering(
                            FocusMeteringAction.Builder(point).build()
                        )
                        v.performClick()
                    }
                    true
                }
            }
            publishSnapshot()
            server?.notifyStatusChanged()
            encoderRef.get()?.requestKeyFrame()
            Log.i(
                "PhoneCam",
                "CameraX bound $bindCam ${bindW}x${bindH}@${bindFps} (mode=${if (boundEncoderPreview != null) "SURFACE" else "YUV"}, bg=$useBackgroundService, hasFlash=$hasFlash)"
            )
            val _keep = boundAnalysis
            if (_keep != null && (encoderRef.get()?.isSurfaceMode == true || btEncoderRef.get()?.isSurfaceMode == true)) {
                Log.w("PhoneCam", "Note: Surface encoder active while YUV ImageAnalysis bound for BT JPEG")
            }
        } catch (e: Exception) {
            Log.e("PhoneCam", "Camera bind failed (bg=$useBackgroundService)", e)
            status = context.getString(R.string.camera_error, e.message ?: context.getString(R.string.unknown_error))
        }
    }

    // Watchdog: avoid thrashing a PENDING_OPEN camera every 5s!
    // Try keyframe first, wait >= 8s before first rebind, and rebind at most once per 15s (max 3x).
    LaunchedEffect(streaming) {
        elapsedSeconds = 0
        var lastWatchdogRebind = System.currentTimeMillis()
        var rebindCount = 0
        while (streaming) {
            delay(1000)
            elapsedSeconds++
            val enc = encoderRef.get()
            if (enc != null && enc.running) {
                val now = System.currentTimeMillis()
                val idleMs = now - enc.lastOutputMs
                if (idleMs > 6000) {
                    enc.requestKeyFrame()
                }
                if (idleMs > 8000 && rebindCount < 3 && (now - lastWatchdogRebind) > 15_000) {
                    lastWatchdogRebind = now
                    rebindCount++
                    Log.w("PhoneCam", "Encoder idle ${idleMs}ms — rebinding camera ($rebindCount/3)")
                    rebindNonce++
                }
            }
        }
    }

    DisposableEffect(keepScreenOnSetting, streaming, btH264Streaming) {
        view.keepScreenOn = keepScreenOnSetting && (streaming || btH264Streaming)
        onDispose { view.keepScreenOn = false }
    }

    LaunchedEffect(Unit) {
        launch {
            settings.trustedPcs.collect { list ->
                trustedPcs = list
                trustedPcsRef.set(list)
            }
        }
        launch { settings.keepScreenOn.collect { keepScreenOnSetting = it } }
        launch { settings.dimScreenWhileStreaming.collect { dimScreenSetting = it } }
        launch { settings.rotationLock.collect { rotationLock = it } }

        val initialPreset = settings.preset.first()
        val initialCamera = settings.camera.first()
        config = Protocol.VideoConfig.fromPresetName(initialPreset).copy(camera = initialCamera)
        publishSnapshot()

        val devId = settings.deviceId()
        deviceIdText = devId
        localIp = PhoneCamServer.getLocalIpAddress() ?: "—"

        lateinit var srv: PhoneCamServer
        val bt = BluetoothControl(
            context = context,
            onClientConnected = { peer -> srv.onBluetoothClientConnected(peer) },
            onClientLine = { peer, line -> srv.onBluetoothClientLine(peer, line) },
            onClientDisconnected = { peer -> srv.onBluetoothClientDisconnected(peer) },
            onStateChanged = { next -> scope.launch(Dispatchers.Main) { btState = next } }
        )
        srv = PhoneCamServer(
            context = context,
            deviceId = devId,
            trustedPcsProvider = { trustedPcsRef.get() },
            onPairingRequest = { req ->
                val d = CompletableDeferred<Boolean>()
                withContext(Dispatchers.Main) {
                    pendingPairing = req
                    pairingDecision = d
                }
                try {
                    d.await()
                } finally {
                    withContext(Dispatchers.Main) {
                        pendingPairing = null
                        pairingDecision = null
                    }
                }
            },
            onTrustedPcSaved = { clientId, clientName, tok ->
                settings.saveTrustedPc(clientId, clientName, tok)
            },
            onTrustedPcTouched = { clientId, clientName ->
                settings.touchTrustedPc(clientId, clientName)
            },
            onConfig = { cfg ->
                withContext(Dispatchers.Main) { applyConfig(cfg, persist = true) }
            },
            onCameraControl = { update ->
                withContext(Dispatchers.Main) { applyCameraControlUpdate(update) }
            },
            onRequestKeyframe = {
                encoderRef.get()?.requestKeyFrame()
                btEncoderRef.get()?.requestKeyFrame()
            },
            onStreamStart = {
                withContext(Dispatchers.Main) { startStreamingInternal() }
            },
            onStreamStop = {
                withContext(Dispatchers.Main) { stopStreamingInternal() }
            },
            onBtVideoChanged = { cfg ->
                btVideoCfgRef.set(cfg)
                scope.launch(Dispatchers.Main) {
                    btVideoStreaming = cfg != null
                    if (cfg != null) {
                        val lbl = context.getString(R.string.bt_video_label, cfg.width, cfg.height, cfg.fps)
                        status = lbl
                        if (!streaming) StreamingService.start(context, lbl)
                    } else if (!streaming) {
                        StreamingService.stop(context)
                        status = context.getString(R.string.waiting_pc)
                    }
                }
            },
            onBtH264Changed = { cfg ->
                scope.launch(Dispatchers.Main) {
                    if (cfg != null) startBtH264Internal(cfg)
                    else stopBtH264Internal()
                }
            },
            onBtH264Congestion = { avgWriteMs, dropped ->
                val btEnc = btEncoderRef.get() ?: return@PhoneCamServer
                val cur = btBitrateRef.get()
                val next = when {
                    dropped || avgWriteMs > 80 -> (cur - 90).coerceAtLeast(200)
                    avgWriteMs < 25 -> (cur + 60).coerceAtMost(750)
                    else -> cur
                }
                if (next != cur) {
                    btBitrateRef.set(next)
                    btEnc.updateBitrate(next)
                    scope.launch(Dispatchers.Main) {
                        if (btH264Streaming) {
                            status = context.getString(R.string.bt_h264_label, btEnc.width, btEnc.height, btEnc.fps, next)
                        }
                    }
                }
            },
            onClientsChanged = { tcpName, btName ->
                scope.launch(Dispatchers.Main) {
                    tcpClientName = tcpName
                    btClientName = btName
                    val display = tcpName ?: btName
                    if (display == null && !streaming) {
                        status = context.getString(R.string.waiting_pc)
                    } else if (display != null && !streaming) {
                        status = context.getString(R.string.connected_via, display)
                    }
                }
            },
            onVideoClientConnected = {
                encoderRef.get()?.requestKeyFrame()
            },
            statusProvider = {
                val snap = snapshotRef.get()
                JSONObject()
                    .put("streaming", snap.streaming)
                    .put("camera", snap.camera)
                    .put("width", snap.width)
                    .put("height", snap.height)
                    .put("fps", snap.fps)
                    .put("bitrateKbps", snap.bitrateKbps)
                    .put("flash", snap.flash)
                    .put("hasFlash", snap.hasFlash)
                    .put("zoom", snap.zoom.toDouble())
                    .put("minZoom", snap.minZoom.toDouble())
                    .put("maxZoom", snap.maxZoom.toDouble())
                    .put("exposureEv", snap.exposureEv)
                    .put("minExposureEv", snap.minExposureEv)
                    .put("maxExposureEv", snap.maxExposureEv)
                    .put("wbMode", snap.wbMode)
                    .put("afMode", snap.afMode)
                    .put("rotationDeg", snap.rotationDeg)
                    .put("droppedFrames", encoderRef.get()?.droppedFrames?.get() ?: 0L)
            },
            bluetoothActiveProvider = {
                bt.state == BluetoothState.LISTENING || bt.state == BluetoothState.CONNECTED
            }
        )
        srv.config = config
        server = srv
        btControl = bt
        StreamingService.onStopRequested = {
            scope.launch(Dispatchers.Main) { stopStreamingInternal() }
        }
        srv.start()
        bt.start()
    }

    DisposableEffect(Unit) {
        onDispose {
            StreamingService.onStopRequested = null
            StreamingService.stop(context)
            btControl?.stop()
            server?.stop()
            val oldEnc = encoderRef.getAndSet(null) ?: encoder
            if (oldEnc != null) {
                if (oldEnc.isSurfaceMode) surfaceBridge.detachEncoder(oldEnc)
                oldEnc.stop()
            }
            val oldBtEnc = btEncoderRef.getAndSet(null)
            if (oldBtEnc != null) {
                if (oldBtEnc.isSurfaceMode) surfaceBridge.detachEncoder(oldBtEnc)
                oldBtEnc.stop()
            }
            surfaceBridge.release()
            try { cameraProvider?.unbindAll() } catch (_: Exception) {}
            analysisExecutor.shutdown()
        }
    }

    LaunchedEffect(Unit) {
        while (true) {
            localIp = PhoneCamServer.getLocalIpAddress() ?: "—"
            delay(5000)
        }
    }

    val btLabel = when (btState) {
        BluetoothState.CONNECTED -> stringResource(R.string.bt_state_connected)
        BluetoothState.LISTENING -> stringResource(R.string.bt_state_listening)
        BluetoothState.PERMISSION_REQUIRED -> stringResource(R.string.bt_state_permission)
        BluetoothState.DISABLED -> stringResource(R.string.bt_state_disabled)
        BluetoothState.UNAVAILABLE -> stringResource(R.string.bt_state_unavailable)
        BluetoothState.STARTING -> stringResource(R.string.bt_state_starting)
        BluetoothState.ERROR -> stringResource(R.string.bt_state_error)
    }

    val connectedLabel = when {
        tcpClientName != null && btClientName != null -> stringResource(R.string.transport_wifi_usb_bt, tcpClientName!!)
        tcpClientName != null -> stringResource(R.string.transport_wifi_usb, tcpClientName!!)
        btClientName != null -> stringResource(R.string.transport_bluetooth, btClientName!!)
        else -> null
    }

    val phoneCamColors = darkColorScheme(
        primary = Color(0xFF2DD4BF),
        onPrimary = Color(0xFF04211D),
        background = Color(0xFF0B0F12),
        onBackground = Color(0xFFE6EEF2),
        surface = Color(0xFF151D22),
        onSurface = Color(0xFFE6EEF2),
        surfaceVariant = Color(0xFF1E2A31),
        onSurfaceVariant = Color(0xFFB7C7CF),
        error = Color(0xFFE5484D)
    )

    MaterialTheme(colorScheme = phoneCamColors) {
        Box(Modifier.fillMaxSize()) {
            Column(
                Modifier
                    .fillMaxSize()
                    .background(phoneCamColors.background)
            ) {
                Box(
                    Modifier
                        .weight(1f)
                        .fillMaxWidth()
                ) {
                    if (hasCameraPermission) {
                        AndroidView(
                            factory = { previewView },
                            modifier = Modifier.fillMaxSize()
                        )
                    } else {
                        Column(
                            modifier = Modifier.align(Alignment.Center),
                            horizontalAlignment = Alignment.CenterHorizontally,
                            verticalArrangement = Arrangement.spacedBy(12.dp)
                        ) {
                            Text(stringResource(R.string.camera_permission_required), color = Color.White)
                            Button(onClick = { permissionLauncher.launch(permissionsToRequest) }) {
                                Text(stringResource(R.string.grant_permission))
                            }
                        }
                    }

                    Row(
                        Modifier
                            .align(Alignment.TopStart)
                            .padding(16.dp),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Surface(
                            shape = RoundedCornerShape(50),
                            color = if (streaming) Color(0xFFE5484D) else Color(0xCC151D22)
                        ) {
                            val badgeText = if (streaming) {
                                "● ${stringResource(R.string.live)}  %02d:%02d".format(
                                    elapsedSeconds / 60, elapsedSeconds % 60
                                )
                            } else {
                                stringResource(R.string.ready)
                            }
                            Text(
                                badgeText,
                                color = Color.White,
                                fontWeight = FontWeight.SemiBold,
                                fontSize = 13.sp,
                                modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp)
                            )
                        }
                        Surface(shape = RoundedCornerShape(50), color = Color(0xCC151D22)) {
                            val camLabel = if (config.camera == "front") {
                                stringResource(R.string.front_camera)
                            } else {
                                stringResource(R.string.back_camera)
                            }
                            Text(
                                stringResource(R.string.fps_badge, config.height, config.fps, camLabel),
                                color = Color.White,
                                fontSize = 13.sp,
                                modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp)
                            )
                        }
                    }

                    if (maxZoom > minZoom + 0.05f && hasCameraPermission) {
                        Surface(
                            shape = RoundedCornerShape(50),
                            color = Color(0xBB151D22),
                            modifier = Modifier
                                .align(Alignment.BottomCenter)
                                .padding(bottom = 12.dp)
                        ) {
                            Row(
                                Modifier.padding(horizontal = 12.dp, vertical = 2.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                Text(
                                    stringResource(R.string.zoom_label, zoomRatio),
                                    color = Color.White,
                                    fontSize = 11.sp
                                )
                                Slider(
                                    value = zoomRatio,
                                    onValueChange = { v ->
                                        zoomRatio = v
                                        try { activeCamera?.cameraControl?.setZoomRatio(v) } catch (_: Exception) {}
                                        publishSnapshot()
                                    },
                                    onValueChangeFinished = { server?.notifyStatusChanged() },
                                    valueRange = minZoom..maxZoom.coerceAtMost(8f),
                                    modifier = Modifier.width(120.dp)
                                )
                            }
                        }
                    }
                }

                Column(
                    Modifier
                        .fillMaxWidth()
                        .background(
                            MaterialTheme.colorScheme.surface,
                            RoundedCornerShape(topStart = 24.dp, topEnd = 24.dp)
                        )
                        .padding(horizontal = 20.dp, vertical = 14.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    Row(
                        Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(Modifier.weight(1f)) {
                            Text(stringResource(R.string.app_name), style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold)
                            Text(status, color = MaterialTheme.colorScheme.onSurfaceVariant, fontSize = 13.sp)
                        }
                        TextButton(onClick = { showSettings = true }) {
                            Text(stringResource(R.string.settings))
                        }
                    }

                    Surface(
                        shape = RoundedCornerShape(12.dp),
                        color = MaterialTheme.colorScheme.surfaceVariant,
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Row(
                            Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 12.dp, vertical = 8.dp),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Column(Modifier.weight(1f)) {
                                Text(
                                    connectedLabel ?: stringResource(R.string.no_pc_connected),
                                    color = if (connectedLabel != null) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurface,
                                    fontWeight = FontWeight.SemiBold,
                                    fontSize = 13.sp
                                )
                                Text(
                                    stringResource(R.string.ip_port_label, localIp, Protocol.CONTROL_PORT),
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    fontSize = 11.sp
                                )
                            }
                            Text(
                                btLabel,
                                color = if (btState == BluetoothState.CONNECTED || btState == BluetoothState.LISTENING)
                                    MaterialTheme.colorScheme.primary
                                else MaterialTheme.colorScheme.onSurfaceVariant,
                                fontSize = 11.sp,
                                fontWeight = FontWeight.SemiBold
                            )
                        }
                    }

                    Row(
                        Modifier
                            .fillMaxWidth()
                            .horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Surface(shape = RoundedCornerShape(50), color = MaterialTheme.colorScheme.surfaceVariant) {
                            Text(stringResource(R.string.wifi_listening), fontSize = 11.sp, modifier = Modifier.padding(horizontal = 10.dp, vertical = 5.dp))
                        }
                        Surface(shape = RoundedCornerShape(50), color = MaterialTheme.colorScheme.surfaceVariant) {
                            Text(stringResource(R.string.usb_ready), fontSize = 11.sp, modifier = Modifier.padding(horizontal = 10.dp, vertical = 5.dp))
                        }
                        Surface(
                            shape = RoundedCornerShape(50),
                            color = if (btState == BluetoothState.CONNECTED) Color(0xFF123B36) else MaterialTheme.colorScheme.surfaceVariant
                        ) {
                            Text(
                                btLabel,
                                fontSize = 11.sp,
                                color = if (btState == BluetoothState.CONNECTED) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurface,
                                modifier = Modifier.padding(horizontal = 10.dp, vertical = 5.dp)
                            )
                        }
                    }

                    Row(
                        Modifier
                            .fillMaxWidth()
                            .horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        listOf(
                            Triple("LOW", stringResource(R.string.preset_low), Protocol.VideoConfig.LOW),
                            Triple("STANDARD", stringResource(R.string.preset_standard), Protocol.VideoConfig.STANDARD),
                            Triple("HIGH", stringResource(R.string.preset_high), Protocol.VideoConfig.HIGH),
                            Triple("SMOOTH", stringResource(R.string.preset_smooth), Protocol.VideoConfig.SMOOTH)
                        ).forEach { (keyName, label, preset) ->
                            FilterChip(
                                selected = config.width == preset.width && config.height == preset.height && config.fps == preset.fps,
                                onClick = {
                                    val next = preset.copy(camera = config.camera, flash = config.flash)
                                    scope.launch { settings.setPreset(keyName) }
                                    applyConfig(next, persist = false)
                                },
                                label = { Text(label) }
                            )
                        }
                    }

                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.fillMaxWidth()) {
                        FilledTonalButton(
                            onClick = {
                                val nextCam = if (config.camera == "back") "front" else "back"
                                val nextFlash = if (nextCam == "front") false else config.flash
                                applyConfig(config.copy(camera = nextCam, flash = nextFlash), persist = true)
                            },
                            modifier = Modifier.weight(1f)
                        ) {
                            Text(
                                if (config.camera == "back") stringResource(R.string.front_camera)
                                else stringResource(R.string.back_camera)
                            )
                        }
                        FilledTonalButton(
                            onClick = { applyConfig(config.copy(flash = !config.flash), persist = false) },
                            enabled = hasFlash,
                            modifier = Modifier.weight(1f)
                        ) {
                            Text(
                                when {
                                    !hasFlash -> stringResource(R.string.flash_unavailable)
                                    config.flash -> stringResource(R.string.flash_off)
                                    else -> stringResource(R.string.flash_on)
                                }
                            )
                        }
                    }

                    if (!streaming) {
                        Button(
                            onClick = { startStreamingInternal() },
                            modifier = Modifier
                                .fillMaxWidth()
                                .height(54.dp),
                            shape = RoundedCornerShape(16.dp)
                        ) {
                            Text(stringResource(R.string.start), fontWeight = FontWeight.Bold, fontSize = 16.sp)
                        }
                    } else {
                        Button(
                            onClick = { stopStreamingInternal() },
                            modifier = Modifier
                                .fillMaxWidth()
                                .height(54.dp),
                            shape = RoundedCornerShape(16.dp),
                            colors = ButtonDefaults.buttonColors(
                                containerColor = Color(0xFFE5484D),
                                contentColor = Color.White
                            )
                        ) {
                            Text(stringResource(R.string.stop), fontWeight = FontWeight.Bold, fontSize = 16.sp)
                        }
                    }
                }
            }

            // Optional OLED battery-saver dim overlay while streaming (tap anywhere to wake)
            if (streaming && dimOverlayVisible) {
                Box(
                    Modifier
                        .fillMaxSize()
                        .background(Color(0xEE000000))
                        .clickable { dimOverlayVisible = false },
                    contentAlignment = Alignment.Center
                ) {
                    Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                        Text(
                            "● ${stringResource(R.string.live)}  %02d:%02d".format(elapsedSeconds / 60, elapsedSeconds % 60),
                            color = Color(0xFFE5484D),
                            fontSize = 18.sp,
                            fontWeight = FontWeight.Bold
                        )
                        Text(
                            stringResource(R.string.dim_overlay_hint),
                            color = Color(0xFF8FA6AF),
                            fontSize = 13.sp
                        )
                    }
                }
            }
        }

        pendingPairing?.let { req ->
            AlertDialog(
                onDismissRequest = { pairingDecision?.complete(false) },
                title = { Text(stringResource(R.string.pairing_request)) },
                text = {
                    Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                        val via = if (req.transport == "bluetooth") {
                            stringResource(R.string.via_bluetooth)
                        } else {
                            stringResource(R.string.via_wifi_usb)
                        }
                        Text(stringResource(R.string.pairing_prompt_body, req.clientName, via))
                        if (!req.pairingCode.isNullOrBlank()) {
                            Surface(
                                shape = RoundedCornerShape(12.dp),
                                color = MaterialTheme.colorScheme.surfaceVariant,
                                modifier = Modifier.fillMaxWidth()
                            ) {
                                Text(
                                    req.pairingCode,
                                    fontFamily = FontFamily.Monospace,
                                    fontSize = 30.sp,
                                    fontWeight = FontWeight.Bold,
                                    color = MaterialTheme.colorScheme.primary,
                                    modifier = Modifier
                                        .padding(vertical = 12.dp)
                                        .wrapContentWidth(Alignment.CenterHorizontally)
                                )
                            }
                        }
                    }
                },
                confirmButton = {
                    Button(onClick = { pairingDecision?.complete(true) }) {
                        Text(stringResource(R.string.approve))
                    }
                },
                dismissButton = {
                    TextButton(onClick = { pairingDecision?.complete(false) }) {
                        Text(stringResource(R.string.reject))
                    }
                }
            )
        }

        if (showSettings) {
            AlertDialog(
                onDismissRequest = { showSettings = false },
                title = { Text(stringResource(R.string.settings)) },
                text = {
                    Column(
                        Modifier.verticalScroll(rememberScrollState()),
                        verticalArrangement = Arrangement.spacedBy(10.dp)
                    ) {
                        Row(
                            Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(stringResource(R.string.keep_screen_on), modifier = Modifier.weight(1f), fontSize = 14.sp)
                            Switch(
                                checked = keepScreenOnSetting,
                                onCheckedChange = { checked ->
                                    keepScreenOnSetting = checked
                                    scope.launch { settings.setKeepScreenOn(checked) }
                                }
                            )
                        }
                        Row(
                            Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(stringResource(R.string.dim_screen_streaming), modifier = Modifier.weight(1f), fontSize = 14.sp)
                            Switch(
                                checked = dimScreenSetting,
                                onCheckedChange = { checked ->
                                    dimScreenSetting = checked
                                    if (streaming) dimOverlayVisible = checked
                                    scope.launch { settings.setDimScreenWhileStreaming(checked) }
                                }
                            )
                        }

                        HorizontalDivider()
                        Text(stringResource(R.string.rotation_lock), fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
                        Row(
                            Modifier.horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            listOf("auto" to stringResource(R.string.rotation_auto), "0" to "0°", "90" to "90°", "180" to "180°", "270" to "270°").forEach { (key, label) ->
                                FilterChip(
                                    selected = rotationLock == key,
                                    onClick = {
                                        rotationLock = key
                                        scope.launch { settings.setRotationLock(key) }
                                    },
                                    label = { Text(label, fontSize = 11.sp) }
                                )
                            }
                        }

                        HorizontalDivider()
                        val allAddrs = remember(showSettings, localIp) { PhoneCamServer.getNetworkAddresses() }
                        if (allAddrs.isEmpty()) {
                            Text("${stringResource(R.string.local_ip)}: —", fontSize = 13.sp, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        } else {
                            allAddrs.forEach { a ->
                                val kindLabel = when (a.kind) {
                                    "usb_tether" -> stringResource(R.string.net_usb_tether)
                                    "hotspot" -> stringResource(R.string.net_hotspot)
                                    "wifi" -> stringResource(R.string.net_wifi)
                                    else -> stringResource(R.string.net_other)
                                }
                                Text("$kindLabel (${a.iface}): ${a.ip}", fontSize = 12.sp, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            }
                        }
                        Text("${stringResource(R.string.bluetooth_status)}: $btLabel", fontSize = 13.sp, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        Text("${stringResource(R.string.device_id)}: ${deviceIdText.take(12)}…", fontSize = 12.sp, color = MaterialTheme.colorScheme.onSurfaceVariant)

                        // Quick Bluetooth actions
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.fillMaxWidth()) {
                            if (btState == BluetoothState.DISABLED) {
                                OutlinedButton(
                                    onClick = {
                                        btControl?.let { btActionLauncher.launch(it.makeEnableBluetoothIntent()) }
                                    },
                                    modifier = Modifier.weight(1f)
                                ) {
                                    Text(stringResource(R.string.enable_bluetooth), fontSize = 11.sp)
                                }
                            } else if (btState == BluetoothState.LISTENING || btState == BluetoothState.CONNECTED) {
                                OutlinedButton(
                                    onClick = {
                                        btControl?.let { btActionLauncher.launch(it.makeDiscoverableIntent(120)) }
                                    },
                                    modifier = Modifier.weight(1f)
                                ) {
                                    Text(stringResource(R.string.make_discoverable), fontSize = 11.sp)
                                }
                            }
                        }

                        HorizontalDivider()
                        Text(stringResource(R.string.trusted_pcs), fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
                        if (trustedPcs.isEmpty()) {
                            Text(stringResource(R.string.no_trusted_pcs), fontSize = 12.sp, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        } else {
                            trustedPcs.forEach { pc ->
                                Row(
                                    Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text(pc.clientName, fontSize = 12.sp, modifier = Modifier.weight(1f))
                                    TextButton(onClick = {
                                        scope.launch { settings.removeTrustedPc(pc.clientId) }
                                        server?.revokeClient(pc.clientId)
                                    }) {
                                        Text(stringResource(R.string.revoke), color = Color(0xFFE5484D), fontSize = 12.sp)
                                    }
                                }
                            }
                        }

                        OutlinedButton(
                            onClick = {
                                scope.launch { settings.clearAllTrustedPcs() }
                                server?.revokeActiveSessions()
                                status = context.getString(R.string.pairing_revoked)
                                showSettings = false
                            },
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Text(stringResource(R.string.revoke_pairing), color = Color(0xFFE5484D))
                        }
                    }
                },
                confirmButton = {
                    TextButton(onClick = { showSettings = false }) {
                        Text(stringResource(R.string.close))
                    }
                }
            )
        }
    }
}
