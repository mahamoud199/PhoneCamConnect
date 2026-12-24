package com.phonecam.connect.stream

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicLong

/**
 * Hardware-first H.264 (AVC) encoder supporting zero-copy Surface input
 * (COLOR_FormatSurface via MediaCodec.createInputSurface) as well as fallback
 * NV12/I420 byte-buffer input, live bitrate updates, PTS monotonicity, and dropped-frame counters.
 */
class H264Encoder(
    val width: Int,
    val height: Int,
    val fps: Int,
    initialBitrateKbps: Int,
    private val iFrameIntervalSec: Int = 1,
    val useSurface: Boolean = false,
    private val onFrame: (ByteArray, Boolean, Long, Boolean) -> Unit
) {
    private val lock = Any()
    private var codec: MediaCodec? = null
    private var drainThread: Thread? = null
    private var lastPtsUs: Long = -1L
    private var loggedFirstFrame = false

    @Volatile var inputSurface: Surface? = null
        private set

    @Volatile var isSurfaceMode: Boolean = false
        private set

    @Volatile var bitrateKbps: Int = initialBitrateKbps
        private set

    @Volatile var running = false
        private set

    var yuvFormat: YuvFormat = YuvFormat.I420
        private set

    var inputStride: Int = width
        private set

    var inputSliceHeight: Int = height
        private set

    @Volatile var lastOutputMs: Long = 0L
        private set

    val droppedFrames = AtomicLong(0L)

    @Suppress("DEPRECATION")
    private fun chooseEncoder(): Pair<String?, Int> {
        val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
        var fallbackCandidate: Pair<String, Int>? = null
        var fallbackFmt: YuvFormat = YuvFormat.I420

        for (info in list.codecInfos) {
            if (!info.isEncoder) continue
            if (!info.supportedTypes.any { it.equals(MediaFormat.MIMETYPE_VIDEO_AVC, ignoreCase = true) }) continue
            val caps = try { info.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC) } catch (_: Exception) { continue }
            val formats = caps.colorFormats.toSet()
            val chosenColor = when {
                MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420SemiPlanar in formats -> {
                    YuvFormat.NV12 to MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420SemiPlanar
                }
                MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Planar in formats -> {
                    YuvFormat.I420 to MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Planar
                }
                else -> continue
            }

            val lowerName = info.name.lowercase()
            val isSoftware = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                !info.isHardwareAccelerated
            } else {
                lowerName.startsWith("omx.google.") || lowerName.startsWith("c2.android.")
            }

            if (!isSoftware) {
                yuvFormat = chosenColor.first
                return info.name to chosenColor.second
            } else if (fallbackCandidate == null) {
                fallbackCandidate = info.name to chosenColor.second
                fallbackFmt = chosenColor.first
            }
        }

        if (fallbackCandidate != null) {
            yuvFormat = fallbackFmt
            return fallbackCandidate
        }
        yuvFormat = YuvFormat.I420
        return null to MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Planar
    }

    @Suppress("DEPRECATION")
    private fun chooseSurfaceEncoder(): String? {
        val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
        var fallbackCandidate: String? = null
        for (info in list.codecInfos) {
            if (!info.isEncoder) continue
            if (!info.supportedTypes.any { it.equals(MediaFormat.MIMETYPE_VIDEO_AVC, ignoreCase = true) }) continue
            val caps = try { info.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC) } catch (_: Exception) { continue }
            if (MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface !in caps.colorFormats) continue
            val lowerName = info.name.lowercase()
            val isSoftware = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                !info.isHardwareAccelerated
            } else {
                lowerName.startsWith("omx.google.") || lowerName.startsWith("c2.android.")
            }
            if (!isSoftware) return info.name
            if (fallbackCandidate == null) fallbackCandidate = info.name
        }
        return fallbackCandidate
    }

    fun start() {
        synchronized(lock) {
            if (running) return
            val encoderName: String?
            val colorFmt: Int
            if (useSurface) {
                encoderName = chooseSurfaceEncoder()
                colorFmt = MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface
                isSurfaceMode = true
            } else {
                val chosen = chooseEncoder()
                encoderName = chosen.first
                colorFmt = chosen.second
                isSurfaceMode = false
            }
            val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, colorFmt)
                setInteger(MediaFormat.KEY_BIT_RATE, bitrateKbps * 1000)
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, iFrameIntervalSec.coerceIn(1, 10))
                setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
                setInteger(MediaFormat.KEY_PRIORITY, 0)
                setInteger(MediaFormat.KEY_LATENCY, 1) // override Qualcomm default latency=4 (~100ms saved!)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
                    setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1)
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                }
            }

            val c = if (encoderName != null) {
                MediaCodec.createByCodecName(encoderName)
            } else {
                MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            }
            try {
                c.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            } catch (_: Exception) {
                val minimal = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height).apply {
                    setInteger(MediaFormat.KEY_COLOR_FORMAT, colorFmt)
                    setInteger(MediaFormat.KEY_BIT_RATE, bitrateKbps * 1000)
                    setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                    setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, iFrameIntervalSec.coerceIn(1, 10))
                }
                c.configure(minimal, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            }
            if (useSurface) {
                inputSurface = c.createInputSurface()
                inputStride = width
                inputSliceHeight = height
            } else {
                try {
                    val inFmt = c.inputFormat
                    inputStride = if (inFmt.containsKey(MediaFormat.KEY_STRIDE)) {
                        maxOf(width, inFmt.getInteger(MediaFormat.KEY_STRIDE))
                    } else width
                    inputSliceHeight = if (inFmt.containsKey(MediaFormat.KEY_SLICE_HEIGHT)) {
                        maxOf(height, inFmt.getInteger(MediaFormat.KEY_SLICE_HEIGHT))
                    } else height
                } catch (_: Exception) {
                    inputStride = width
                    inputSliceHeight = height
                }
            }

            lastPtsUs = -1L
            loggedFirstFrame = false
            droppedFrames.set(0L)
            c.start()
            codec = c
            running = true
            lastOutputMs = System.currentTimeMillis()
            drainThread = Thread({ drain(c) }, "h264-drain").also { it.start() }
            val modeLabel = if (isSurfaceMode) "SURFACE" else "$yuvFormat, stride=$inputStride, sliceH=$inputSliceHeight"
            Log.i(
                "PhoneCam",
                "H264Encoder started ${width}x${height}@${fps} (${encoderName ?: "default"}, $modeLabel)"
            )
        }
    }

    fun updateBitrate(newBitrateKbps: Int) {
        val clamped = newBitrateKbps.coerceIn(200, 30000)
        synchronized(lock) {
            bitrateKbps = clamped
            val c = codec ?: return
            if (!running) return
            try {
                val bundle = Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, clamped * 1000) }
                c.setParameters(bundle)
                Log.i("PhoneCam", "Updated bitrate live -> ${clamped}kbps")
            } catch (e: Exception) {
                Log.w("PhoneCam", "updateBitrate failed", e)
            }
        }
    }

    fun requestKeyFrame() {
        synchronized(lock) {
            val c = codec ?: return
            if (!running) return
            try {
                val bundle = Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }
                c.setParameters(bundle)
            } catch (e: Exception) {
                Log.w("PhoneCam", "requestKeyFrame failed", e)
            }
        }
    }

    fun offerImage(image: androidx.camera.core.ImageProxy, converter: YuvConverter, ptsUs: Long) {
        synchronized(lock) {
            val c = codec ?: return
            if (!running) return
            try {
                val idx = c.dequeueInputBuffer(5_000)
                if (idx < 0) {
                    droppedFrames.incrementAndGet()
                    return
                }
                val dstImg = try { c.getInputImage(idx) } catch (_: Exception) { null }
                val safePts = if (ptsUs <= lastPtsUs) lastPtsUs + 1L else ptsUs
                lastPtsUs = safePts
                if (dstImg != null) {
                    val dbg = converter.convertIntoMediaImage(image, dstImg, width, height, logSample = !loggedFirstFrame)
                    if (dbg != null) {
                        loggedFirstFrame = true
                        Log.i("PhoneCam", "First inputImage ${width}x${height}: $dbg")
                    }
                    val bufCap = try { c.getInputBuffer(idx)?.capacity() ?: (width * height * 3 / 2) } catch (_: Exception) { width * height * 3 / 2 }
                    c.queueInputBuffer(idx, 0, bufCap, safePts, 0)
                } else {
                    val frame = converter.convert(image, width, height, yuvFormat, inputStride, inputSliceHeight)
                    val buf: ByteBuffer = c.getInputBuffer(idx) ?: run {
                        droppedFrames.incrementAndGet()
                        return
                    }
                    buf.clear()
                    val n = minOf(frame.size, buf.capacity())
                    buf.put(frame, 0, n)
                    c.queueInputBuffer(idx, 0, n, safePts, 0)
                }
            } catch (e: Exception) {
                droppedFrames.incrementAndGet()
                Log.w("PhoneCam", "offerImage error", e)
            }
        }
    }

    fun offerFrame(frame: ByteArray, ptsUs: Long) {
        synchronized(lock) {
            val c = codec ?: return
            if (!running) return
            try {
                val idx = c.dequeueInputBuffer(5_000)
                if (idx < 0) {
                    droppedFrames.incrementAndGet()
                    return
                }
                val buf: ByteBuffer = c.getInputBuffer(idx) ?: run {
                    droppedFrames.incrementAndGet()
                    return
                }
                buf.clear()
                val n = minOf(frame.size, buf.capacity())
                buf.put(frame, 0, n)
                val safePts = if (ptsUs <= lastPtsUs) lastPtsUs + 1L else ptsUs
                lastPtsUs = safePts
                c.queueInputBuffer(idx, 0, n, safePts, 0)
            } catch (e: Exception) {
                droppedFrames.incrementAndGet()
                Log.w("PhoneCam", "offerFrame error", e)
            }
        }
    }

    private fun drain(c: MediaCodec) {
        val info = MediaCodec.BufferInfo()
        while (running) {
            val idx = try {
                c.dequeueOutputBuffer(info, 10_000)
            } catch (_: Exception) {
                break
            }
            when {
                idx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                    try {
                        val f = c.outputFormat
                        val sps = f.getByteBuffer("csd-0")?.duplicate()
                        val pps = f.getByteBuffer("csd-1")?.duplicate()
                        if (sps != null && pps != null) {
                            val spsLen = sps.remaining()
                            val ppsLen = pps.remaining()
                            val cfg = ByteArray(spsLen + ppsLen)
                            sps.get(cfg, 0, spsLen)
                            pps.get(cfg, spsLen, ppsLen)
                            onFrame(cfg, true, 0L, true)
                        } else if (sps != null && sps.remaining() > 0) {
                            val cfg = ByteArray(sps.remaining())
                            sps.get(cfg)
                            onFrame(cfg, true, 0L, true)
                        }
                    } catch (e: Exception) {
                        Log.w("PhoneCam", "format changed parse error", e)
                    }
                }
                idx >= 0 -> {
                    try {
                        val buf = c.getOutputBuffer(idx)
                        if (buf != null && info.size > 0) {
                            val data = ByteArray(info.size)
                            buf.position(info.offset)
                            buf.limit(info.offset + info.size)
                            buf.get(data)
                            val key = (info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0
                            val cfg = (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                            lastOutputMs = System.currentTimeMillis()
                            onFrame(data, key, info.presentationTimeUs, cfg)
                        }
                        c.releaseOutputBuffer(idx, false)
                    } catch (e: Exception) {
                        Log.w("PhoneCam", "drain release error", e)
                    }
                }
            }
        }
    }

    fun stop() {
        val threadToJoin: Thread?
        val codecToClose: MediaCodec?
        val surfaceToClose: Surface?
        synchronized(lock) {
            running = false
            threadToJoin = drainThread
            drainThread = null
            codecToClose = codec
            codec = null
            surfaceToClose = inputSurface
            inputSurface = null
        }
        try { threadToJoin?.join(1500) } catch (_: InterruptedException) {}
        if (codecToClose != null) {
            try { codecToClose.stop() } catch (e: Exception) { Log.w("PhoneCam", "encoder stop", e) }
            try { codecToClose.release() } catch (e: Exception) { Log.w("PhoneCam", "encoder release", e) }
        }
        if (surfaceToClose != null) {
            try { surfaceToClose.release() } catch (_: Exception) {}
        }
    }
}
