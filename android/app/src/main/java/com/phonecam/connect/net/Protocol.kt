package com.phonecam.connect.net

import org.json.JSONObject
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

object Protocol {
    const val PROTOCOL_VERSION = 2
    const val DISCOVERY_PORT = 47810
    const val CONTROL_PORT = 47811
    const val VIDEO_PORT = 47812
    const val FRAME_TYPE_VIDEO = 1
    const val FRAME_TYPE_CONFIG = 2
    val MAGIC = byteArrayOf('P'.code.toByte(), 'C'.code.toByte(), 'C'.code.toByte(), '1'.code.toByte())

    val VALID_WB_MODES = setOf("auto", "daylight", "cloudy", "tungsten", "fluorescent")
    val VALID_AF_MODES = setOf("auto", "locked")

    data class VideoConfig(
        val camera: String,
        val width: Int,
        val height: Int,
        val fps: Int,
        val bitrateKbps: Int,
        val flash: Boolean
    ) {
        fun toJson(): JSONObject = JSONObject()
            .put("camera", camera)
            .put("width", width)
            .put("height", height)
            .put("fps", fps)
            .put("bitrateKbps", bitrateKbps)
            .put("flash", flash)

        companion object {
            val LOW = VideoConfig("back", 640, 480, 15, 800, false)
            val STANDARD = VideoConfig("back", 1280, 720, 30, 4000, false)
            val HIGH = VideoConfig("back", 1920, 1080, 30, 8000, false)
            val SMOOTH = VideoConfig("back", 1280, 720, 60, 6000, false)

            fun fromPresetName(name: String): VideoConfig = when (name.uppercase()) {
                "LOW" -> LOW
                "HIGH" -> HIGH
                "SMOOTH" -> SMOOTH
                else -> STANDARD
            }

            fun fromJson(o: JSONObject, fallback: VideoConfig): VideoConfig {
                val cam = o.optString("camera", fallback.camera)
                val safeCam = if (cam == "front" || cam == "back") cam else fallback.camera
                val w = o.optInt("width", fallback.width).coerceIn(320, 1920)
                val h = o.optInt("height", fallback.height).coerceIn(240, 1080)
                val fps = o.optInt("fps", fallback.fps).let { if (it in setOf(15, 24, 30, 60)) it else fallback.fps }
                val kbps = o.optInt("bitrateKbps", fallback.bitrateKbps).coerceIn(200, 30000)
                return VideoConfig(safeCam, w and 1.inv(), h and 1.inv(), fps, kbps, o.optBoolean("flash", fallback.flash))
            }
        }
    }

    data class CameraControlUpdate(
        val zoom: Float? = null,
        val exposureEv: Int? = null,
        val wbMode: String? = null,
        val afMode: String? = null,
        val triggerFocus: Boolean = false
    ) {
        companion object {
            fun fromJson(o: JSONObject): CameraControlUpdate {
                val zoom = if (o.has("zoom") && !o.isNull("zoom")) {
                    o.optDouble("zoom", Double.NaN).takeIf { !it.isNaN() }?.toFloat()?.coerceIn(0.5f, 20f)
                } else null
                val ev = if (o.has("exposureEv") && !o.isNull("exposureEv")) {
                    o.optInt("exposureEv", 0).coerceIn(-24, 24)
                } else null
                val wb = if (o.has("wbMode") && !o.isNull("wbMode")) {
                    o.optString("wbMode", "").takeIf { it in VALID_WB_MODES }
                } else null
                val af = if (o.has("afMode") && !o.isNull("afMode")) {
                    o.optString("afMode", "").takeIf { it in VALID_AF_MODES }
                } else null
                return CameraControlUpdate(zoom, ev, wb, af, o.optBoolean("triggerFocus", false))
            }
        }
    }

    data class NetworkAddress(
        val ip: String,
        val kind: String,
        val iface: String,
        val priority: Int
    ) {
        fun toJson(): JSONObject = JSONObject()
            .put("ip", ip)
            .put("kind", kind)
            .put("iface", iface)
            .put("priority", priority)
    }

    /** Build a 24-byte PCC1 framed packet as a single byte array (for atomic RFCOMM writes). */
    fun packFrame(
        type: Int,
        keyframe: Boolean,
        ptsUs: Long,
        seq: Int,
        payload: ByteArray
    ): ByteArray {
        val buf = ByteArray(24 + payload.size)
        val h = ByteBuffer.wrap(buf, 0, 24).order(ByteOrder.LITTLE_ENDIAN)
        h.put(MAGIC)
        h.put(type.toByte())
        h.put(if (keyframe) 1 else 0)
        h.putShort(0)
        h.putLong(ptsUs)
        h.putInt(payload.size)
        h.putInt(seq)
        System.arraycopy(payload, 0, buf, 24, payload.size)
        return buf
    }

    /** 24-byte frame header, little-endian. See shared/protocol/PROTOCOL.md */
    fun writeFrame(
        out: OutputStream,
        type: Int,
        keyframe: Boolean,
        ptsUs: Long,
        seq: Int,
        payload: ByteArray
    ) {
        val h = ByteBuffer.allocate(24).order(ByteOrder.LITTLE_ENDIAN)
        h.put(MAGIC)
        h.put(type.toByte())
        h.put(if (keyframe) 1 else 0)
        h.putShort(0)
        h.putLong(ptsUs)
        h.putInt(payload.size)
        h.putInt(seq)
        out.write(h.array())
        out.write(payload)
        out.flush()
    }
}
