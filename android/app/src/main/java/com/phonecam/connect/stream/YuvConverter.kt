package com.phonecam.connect.stream

import android.graphics.ImageFormat
import android.graphics.Rect
import android.graphics.YuvImage
import android.media.Image
import androidx.camera.core.ImageProxy
import java.io.ByteArrayOutputStream

enum class YuvFormat { I420, NV12 }

/**
 * Low-allocation, fast conversion of CameraX YUV_420_888 to packed I420 (Planar)
 * or NV12 (SemiPlanar), honoring cropRect, aspect-ratio center-crop, rowStride,
 * pixelStride, and optional encoder input stride/sliceHeight alignment.
 * All scratch buffers & X-mapping LUTs are reused across frames to minimize GC at 60 FPS.
 */
class YuvConverter {
    private var outBuffer: ByteArray = ByteArray(0)
    private var yRowScratch: ByteArray = ByteArray(0)
    private var uRowScratch: ByteArray = ByteArray(0)
    private var vRowScratch: ByteArray = ByteArray(0)
    private var yRowOut: ByteArray = ByteArray(0)
    private var uRowOut: ByteArray = ByteArray(0)
    private var vRowOut: ByteArray = ByteArray(0)

    private var yXMap: IntArray = IntArray(0)
    private var uXMap: IntArray = IntArray(0)
    private var vXMap: IntArray = IntArray(0)

    private var cachedMapKey = 0L

    fun convert(
        image: ImageProxy,
        outW: Int,
        outH: Int,
        format: YuvFormat,
        stride: Int = outW,
        sliceHeight: Int = outH
    ): ByteArray {
        val safeStride = maxOf(stride, outW)
        val safeSliceH = maxOf(sliceHeight, outH)
        val yPlaneSize = safeStride * safeSliceH
        val cHeight = outH / 2
        val total = yPlaneSize + safeStride * (safeSliceH / 2)
        if (outBuffer.size != total) outBuffer = ByteArray(total)
        val out = outBuffer

        val crop = image.cropRect
        val rawW = crop.width().coerceAtLeast(1)
        val rawH = crop.height().coerceAtLeast(1)
        var cropLeft = crop.left.coerceAtLeast(0)
        var cropTop = crop.top.coerceAtLeast(0)

        // Center-crop to match output aspect ratio (prevents stretching when CameraX picks 4:3 for 16:9).
        var srcW = rawW
        var srcH = rawH
        val targetAspect = outW.toDouble() / outH.toDouble()
        val srcAspect = rawW.toDouble() / rawH.toDouble()
        if (kotlin.math.abs(srcAspect - targetAspect) > 0.02) {
            if (srcAspect > targetAspect) {
                srcW = (rawH * targetAspect).toInt().coerceIn(2, rawW) and 1.inv()
                cropLeft += (rawW - srcW) / 2
            } else {
                srcH = (rawW / targetAspect).toInt().coerceIn(2, rawH) and 1.inv()
                cropTop += (rawH - srcH) / 2
            }
        }

        val yPlane = image.planes[0]
        val uPlane = image.planes[1]
        val vPlane = image.planes[2]

        val yBuf = yPlane.buffer.duplicate()
        val uBuf = uPlane.buffer.duplicate()
        val vBuf = vPlane.buffer.duplicate()

        val yRowStride = yPlane.rowStride
        val yPixStride = yPlane.pixelStride
        val uRowStride = uPlane.rowStride
        val uPixStride = uPlane.pixelStride
        val vRowStride = vPlane.rowStride
        val vPixStride = vPlane.pixelStride

        if (yRowScratch.size < yRowStride) yRowScratch = ByteArray(yRowStride)
        if (uRowScratch.size < uRowStride) uRowScratch = ByteArray(uRowStride)
        if (vRowScratch.size < vRowStride) vRowScratch = ByteArray(vRowStride)

        val cw = outW / 2
        val srcCw = (srcW / 2).coerceAtLeast(1)
        val srcCh = (srcH / 2).coerceAtLeast(1)
        val cLeft = cropLeft / 2
        val cTop = cropTop / 2
        val maxCy = (image.height / 2 - 1).coerceAtLeast(0)
        val maxCx = (image.width / 2 - 1).coerceAtLeast(0)

        // Rebuild cached X LUTs only when geometry/strides change.
        val mapKey = (outW.toLong() shl 48) xor (srcW.toLong() shl 32) xor
            (cropLeft.toLong() shl 16) xor (image.width.toLong() shl 12) xor
            ((yPixStride shl 8) or (uPixStride shl 4) or vPixStride).toLong()
        if (yXMap.size != outW || uXMap.size != cw || vXMap.size != cw || cachedMapKey != mapKey) {
            if (yXMap.size != outW) yXMap = IntArray(outW)
            if (uXMap.size != cw) uXMap = IntArray(cw)
            if (vXMap.size != cw) vXMap = IntArray(cw)
            for (x in 0 until outW) {
                yXMap[x] = (cropLeft + (x * srcW) / outW).coerceIn(0, image.width - 1) * yPixStride
            }
            for (x in 0 until cw) {
                val cx = (cLeft + (x * srcCw) / cw).coerceIn(0, maxCx)
                uXMap[x] = cx * uPixStride
                vXMap[x] = cx * vPixStride
            }
            cachedMapKey = mapKey
        }

        // Y plane — fast bulk copy when dimensions match and tightly packed.
        if (srcW == outW && srcH == outH && yPixStride == 1 && cropLeft == 0 && cropTop == 0) {
            for (y in 0 until outH) {
                val pos = y * yRowStride
                val maxRead = (yBuf.limit() - pos).coerceAtLeast(0)
                val copyLen = minOf(outW, maxRead)
                if (copyLen > 0) {
                    yBuf.position(pos)
                    yBuf.get(out, y * safeStride, copyLen)
                }
            }
        } else {
            val yx = yXMap
            for (y in 0 until outH) {
                val sy = (cropTop + (y * srcH) / outH).coerceIn(0, image.height - 1)
                val rowStart = sy * yRowStride
                val readLen = yRowStride.coerceAtMost(yBuf.limit() - rowStart).coerceAtLeast(0)
                if (readLen == 0) continue
                yBuf.position(rowStart)
                yBuf.get(yRowScratch, 0, readLen)
                val dstRow = y * safeStride
                if (srcW == outW && yPixStride == 1 && cropLeft + outW <= readLen) {
                    System.arraycopy(yRowScratch, cropLeft, out, dstRow, outW)
                } else {
                    for (x in 0 until outW) {
                        val idx = yx[x]
                        out[dstRow + x] = if (idx < readLen) yRowScratch[idx] else 0
                    }
                }
            }
        }

        // U / V planes
        if (format == YuvFormat.NV12) {
            if (srcW == outW && srcH == outH && cropLeft == 0 && cropTop == 0 && uPixStride == 2 && vPixStride == 2) {
                for (y in 0 until cHeight) {
                    val uStart = y * uRowStride
                    val vStart = y * vRowStride
                    val uLen = uRowStride.coerceAtMost(uBuf.limit() - uStart).coerceAtLeast(0)
                    val vLen = vRowStride.coerceAtMost(vBuf.limit() - vStart).coerceAtLeast(0)
                    if (uLen > 0) { uBuf.position(uStart); uBuf.get(uRowScratch, 0, uLen) }
                    if (vLen > 0) { vBuf.position(vStart); vBuf.get(vRowScratch, 0, vLen) }
                    var dst = yPlaneSize + y * safeStride
                    var p = 0
                    for (x in 0 until cw) {
                        out[dst++] = if (p < uLen) uRowScratch[p] else 128.toByte()
                        out[dst++] = if (p < vLen) vRowScratch[p] else 128.toByte()
                        p += 2
                    }
                }
            } else {
                val ux = uXMap
                val vx = vXMap
                for (y in 0 until cHeight) {
                    val sy = (cTop + (y * srcCh) / cHeight).coerceIn(0, maxCy)
                    val uStart = sy * uRowStride
                    val vStart = sy * vRowStride
                    val uLen = uRowStride.coerceAtMost(uBuf.limit() - uStart).coerceAtLeast(0)
                    val vLen = vRowStride.coerceAtMost(vBuf.limit() - vStart).coerceAtLeast(0)
                    if (uLen > 0) { uBuf.position(uStart); uBuf.get(uRowScratch, 0, uLen) }
                    if (vLen > 0) { vBuf.position(vStart); vBuf.get(vRowScratch, 0, vLen) }
                    var dst = yPlaneSize + y * safeStride
                    for (x in 0 until cw) {
                        val ui = ux[x]
                        val vi = vx[x]
                        out[dst++] = if (ui < uLen) uRowScratch[ui] else 128.toByte()
                        out[dst++] = if (vi < vLen) vRowScratch[vi] else 128.toByte()
                    }
                }
            }
        } else {
            val cStride = safeStride / 2
            val uBase = yPlaneSize
            val vBase = yPlaneSize + cStride * (safeSliceH / 2)
            for (plane in 0..1) {
                val buf = if (plane == 0) uBuf else vBuf
                val rowStride = if (plane == 0) uRowStride else vRowStride
                val pixStride = if (plane == 0) uPixStride else vPixStride
                val scratch = if (plane == 0) uRowScratch else vRowScratch
                val base = if (plane == 0) uBase else vBase
                val xMap = if (plane == 0) uXMap else vXMap
                for (y in 0 until cHeight) {
                    val sy = (cTop + (y * srcCh) / cHeight).coerceIn(0, maxCy)
                    val rowStart = sy * rowStride
                    val readLen = rowStride.coerceAtMost(buf.limit() - rowStart).coerceAtLeast(0)
                    if (readLen == 0) continue
                    buf.position(rowStart)
                    buf.get(scratch, 0, readLen)
                    val dstRow = base + y * cStride
                    if (srcW == outW && pixStride == 1 && cLeft + cw <= readLen) {
                        System.arraycopy(scratch, cLeft, out, dstRow, cw)
                    } else {
                        for (x in 0 until cw) {
                            val idx = xMap[x]
                            out[dstRow + x] = if (idx < readLen) scratch[idx] else 128.toByte()
                        }
                    }
                }
            }
        }
        return out
    }

    /**
     * Writes CameraX YUV_420_888 directly into a MediaCodec input Image (from getInputImage),
     * letting Android's codec plane metadata handle ANY vendor alignment/stride/sliceHeight/NV12/I420
     * layout automatically — eliminates Qualcomm magenta/green chroma shifts at 720p/1080p/60fps.
     * Returns a debug string on the first frame if requested.
     */
    fun convertIntoMediaImage(image: ImageProxy, dst: Image, outW: Int, outH: Int, logSample: Boolean = false): String? {
        val crop = image.cropRect
        val rawW = crop.width().coerceAtLeast(1)
        val rawH = crop.height().coerceAtLeast(1)
        var cropLeft = crop.left.coerceAtLeast(0)
        var cropTop = crop.top.coerceAtLeast(0)
        var srcW = rawW
        var srcH = rawH
        val targetAspect = outW.toDouble() / outH.toDouble()
        val srcAspect = rawW.toDouble() / rawH.toDouble()
        if (kotlin.math.abs(srcAspect - targetAspect) > 0.02) {
            if (srcAspect > targetAspect) {
                srcW = (rawH * targetAspect).toInt().coerceIn(2, rawW) and 1.inv()
                cropLeft += (rawW - srcW) / 2
            } else {
                srcH = (rawW / targetAspect).toInt().coerceIn(2, rawH) and 1.inv()
                cropTop += (rawH - srcH) / 2
            }
        }

        val yPlane = image.planes[0]
        val uPlane = image.planes[1]
        val vPlane = image.planes[2]
        val yBuf = yPlane.buffer.duplicate()
        val uBuf = uPlane.buffer.duplicate()
        val vBuf = vPlane.buffer.duplicate()
        val yRS = yPlane.rowStride; val yPS = yPlane.pixelStride
        val uRS = uPlane.rowStride; val uPS = uPlane.pixelStride
        val vRS = vPlane.rowStride; val vPS = vPlane.pixelStride

        if (yRowScratch.size < yRS) yRowScratch = ByteArray(yRS)
        if (uRowScratch.size < uRS) uRowScratch = ByteArray(uRS)
        if (vRowScratch.size < vRS) vRowScratch = ByteArray(vRS)

        val dstY = dst.planes[0]
        val dstU = dst.planes[1]
        val dstV = dst.planes[2]
        val dYBuf = dstY.buffer
        val dUBuf = dstU.buffer
        val dVBuf = dstV.buffer
        val dYRS = dstY.rowStride; val dYPS = dstY.pixelStride
        val dURS = dstU.rowStride; val dUPS = dstU.pixelStride
        val dVRS = dstV.rowStride; val dVPS = dstV.pixelStride

        val cw = outW / 2
        val ch = outH / 2
        val srcCw = (srcW / 2).coerceAtLeast(1)
        val srcCh = (srcH / 2).coerceAtLeast(1)
        val cLeft = cropLeft / 2
        val cTop = cropTop / 2
        val maxCy = (image.height / 2 - 1).coerceAtLeast(0)
        val maxCx = (image.width / 2 - 1).coerceAtLeast(0)

        val mapKey = (outW.toLong() shl 48) xor (srcW.toLong() shl 32) xor
            (cropLeft.toLong() shl 16) xor (image.width.toLong() shl 12) xor
            ((yPS shl 8) or (uPS shl 4) or vPS).toLong()
        if (yXMap.size != outW || uXMap.size != cw || vXMap.size != cw || cachedMapKey != mapKey) {
            if (yXMap.size != outW) yXMap = IntArray(outW)
            if (uXMap.size != cw) uXMap = IntArray(cw)
            if (vXMap.size != cw) vXMap = IntArray(cw)
            for (x in 0 until outW) {
                yXMap[x] = (cropLeft + (x * srcW) / outW).coerceIn(0, image.width - 1) * yPS
            }
            for (x in 0 until cw) {
                val cx = (cLeft + (x * srcCw) / cw).coerceIn(0, maxCx)
                uXMap[x] = cx * uPS
                vXMap[x] = cx * vPS
            }
            cachedMapKey = mapKey
        }

        // Y plane — fast bulk row copy (1 put/row instead of 2M put(idx,b) calls/frame!)
        val yx = yXMap
        val dYLimit = dYBuf.limit()
        if (yRowOut.size < outW) yRowOut = ByteArray(outW)
        for (y in 0 until outH) {
            val sy = (cropTop + (y * srcH) / outH).coerceIn(0, image.height - 1)
            val start = sy * yRS
            val readLen = yRS.coerceAtMost(yBuf.limit() - start).coerceAtLeast(0)
            if (readLen == 0) continue
            yBuf.position(start)
            yBuf.get(yRowScratch, 0, readLen)
            val dRow = y * dYRS
            if (dYPS == 1 && dRow + outW <= dYLimit) {
                if (srcW == outW && yPS == 1 && cropLeft + outW <= readLen) {
                    dYBuf.position(dRow)
                    dYBuf.put(yRowScratch, cropLeft, outW)
                } else {
                    for (x in 0 until outW) {
                        val si = yx[x]
                        yRowOut[x] = if (si < readLen) yRowScratch[si] else 0
                    }
                    dYBuf.position(dRow)
                    dYBuf.put(yRowOut, 0, outW)
                }
            } else {
                for (x in 0 until outW) {
                    val di = dRow + x * dYPS
                    if (di < dYLimit) {
                        val si = yx[x]
                        dYBuf.put(di, if (si < readLen) yRowScratch[si] else 0)
                    }
                }
            }
        }

        // U and V planes — bulk row copy for planar (ps=1) AND interleaved NV12/NV21 (ps=2)!
        val ux = uXMap
        val vx = vXMap
        val dULimit = dUBuf.limit()
        val dVLimit = dVBuf.limit()
        if (uRowOut.size < cw) uRowOut = ByteArray(cw)
        if (vRowOut.size < cw) vRowOut = ByteArray(cw)
        for (y in 0 until ch) {
            val sy = (cTop + (y * srcCh) / ch).coerceIn(0, maxCy)
            val uStart = sy * uRS
            val vStart = sy * vRS
            val uLen = uRS.coerceAtMost(uBuf.limit() - uStart).coerceAtLeast(0)
            val vLen = vRS.coerceAtMost(vBuf.limit() - vStart).coerceAtLeast(0)
            if (uLen > 0) { uBuf.position(uStart); uBuf.get(uRowScratch, 0, uLen) }
            if (vLen > 0) { vBuf.position(vStart); vBuf.get(vRowScratch, 0, vLen) }
            val duRow = y * dURS
            val dvRow = y * dVRS
            if (dUPS == 1 && dVPS == 1 && duRow + cw <= dULimit && dvRow + cw <= dVLimit) {
                for (x in 0 until cw) {
                    val ui = ux[x]; val vi = vx[x]
                    uRowOut[x] = if (ui < uLen) uRowScratch[ui] else 128.toByte()
                    vRowOut[x] = if (vi < vLen) vRowScratch[vi] else 128.toByte()
                }
                dUBuf.position(duRow); dUBuf.put(uRowOut, 0, cw)
                dVBuf.position(dvRow); dVBuf.put(vRowOut, 0, cw)
            } else {
                for (x in 0 until cw) {
                    val ui = ux[x]; val vi = vx[x]
                    val dui = duRow + x * dUPS
                    val dvi = dvRow + x * dVPS
                    if (dui < dULimit) dUBuf.put(dui, if (ui < uLen) uRowScratch[ui] else 128.toByte())
                    if (dvi < dVLimit) dVBuf.put(dvi, if (vi < vLen) vRowScratch[vi] else 128.toByte())
                }
            }
        }

        return if (logSample) {
            val cy = (outH / 2) * dYRS + (outW / 2) * dYPS
            val cu = (ch / 2) * dURS + (cw / 2) * dUPS
            val cv = (ch / 2) * dVRS + (cw / 2) * dVPS
            val yVal = if (cy < dYLimit) dYBuf.get(cy).toInt() and 0xFF else -1
            val uVal = if (cu < dULimit) dUBuf.get(cu).toInt() and 0xFF else -1
            val vVal = if (cv < dVLimit) dVBuf.get(cv).toInt() and 0xFF else -1
            "src=${image.width}x${image.height}(yPS=$yPS,uPS=$uPS,vPS=$vPS) dstY(rs=$dYRS,ps=$dYPS) dstU(rs=$dURS,ps=$dUPS) dstV(rs=$dVRS,ps=$dVPS) centerYUV=($yVal,$uVal,$vVal)"
        } else null
    }

    private var nv21Buffer: ByteArray = ByteArray(0)
    private val jpegOutStream = ByteArrayOutputStream(16 * 1024)
    private var btYXMap: IntArray = IntArray(0)
    private var btUXMap: IntArray = IntArray(0)
    private var btVXMap: IntArray = IntArray(0)
    private var btCachedKey: Long = 0L

    /**
     * Converts CameraX YUV_420_888 to center-cropped NV21 and encodes a compact JPEG
     * for fast Bluetooth-only fallback video (zero Wi-Fi / zero USB required).
     * Reuses X LUTs so downsampling runs several times faster with minimal GC pressure.
     */
    fun encodeJpegNv21(image: ImageProxy, outW: Int, outH: Int, quality: Int): ByteArray? {
        return try {
            val safeW = outW and 1.inv()
            val safeH = outH and 1.inv()
            val ySize = safeW * safeH
            val total = ySize + (safeW * safeH) / 2
            if (nv21Buffer.size != total) nv21Buffer = ByteArray(total)
            val nv21 = nv21Buffer

            val crop = image.cropRect
            val rawW = crop.width().coerceAtLeast(1)
            val rawH = crop.height().coerceAtLeast(1)
            var cropLeft = crop.left.coerceAtLeast(0)
            var cropTop = crop.top.coerceAtLeast(0)
            var srcW = rawW
            var srcH = rawH
            val targetAspect = safeW.toDouble() / safeH.toDouble()
            val srcAspect = rawW.toDouble() / rawH.toDouble()
            if (kotlin.math.abs(srcAspect - targetAspect) > 0.02) {
                if (srcAspect > targetAspect) {
                    srcW = (rawH * targetAspect).toInt().coerceIn(2, rawW) and 1.inv()
                    cropLeft += (rawW - srcW) / 2
                } else {
                    srcH = (rawW / targetAspect).toInt().coerceIn(2, rawH) and 1.inv()
                    cropTop += (rawH - srcH) / 2
                }
            }

            val yPlane = image.planes[0]
            val uPlane = image.planes[1]
            val vPlane = image.planes[2]
            val yBuf = yPlane.buffer.duplicate()
            val uBuf = uPlane.buffer.duplicate()
            val vBuf = vPlane.buffer.duplicate()
            val yRS = yPlane.rowStride; val yPS = yPlane.pixelStride
            val uRS = uPlane.rowStride; val uPS = uPlane.pixelStride
            val vRS = vPlane.rowStride; val vPS = vPlane.pixelStride

            if (yRowScratch.size < yRS) yRowScratch = ByteArray(yRS)
            if (uRowScratch.size < uRS) uRowScratch = ByteArray(uRS)
            if (vRowScratch.size < vRS) vRowScratch = ByteArray(vRS)

            val cw = safeW / 2
            val ch = safeH / 2
            val maxCx = (image.width / 2 - 1).coerceAtLeast(0)
            val maxCy = (image.height / 2 - 1).coerceAtLeast(0)
            val cLeft = cropLeft / 2
            val cTop = cropTop / 2
            val srcCw = (srcW / 2).coerceAtLeast(1)
            val srcCh = (srcH / 2).coerceAtLeast(1)

            val key = (safeW.toLong() shl 44) xor (srcW.toLong() shl 28) xor
                (cropLeft.toLong() shl 14) xor (image.width.toLong() shl 8) xor
                ((yPS shl 4) or (uPS shl 2) or vPS).toLong()
            if (btYXMap.size != safeW || btUXMap.size != cw || btVXMap.size != cw || btCachedKey != key) {
                if (btYXMap.size != safeW) btYXMap = IntArray(safeW)
                if (btUXMap.size != cw) btUXMap = IntArray(cw)
                if (btVXMap.size != cw) btVXMap = IntArray(cw)
                for (x in 0 until safeW) {
                    btYXMap[x] = (cropLeft + (x * srcW) / safeW).coerceIn(0, image.width - 1) * yPS
                }
                for (x in 0 until cw) {
                    val cx = (cLeft + (x * srcCw) / cw).coerceIn(0, maxCx)
                    btUXMap[x] = cx * uPS
                    btVXMap[x] = cx * vPS
                }
                btCachedKey = key
            }

            val yx = btYXMap
            for (y in 0 until safeH) {
                val sy = (cropTop + (y * srcH) / safeH).coerceIn(0, image.height - 1)
                val start = sy * yRS
                val len = yRS.coerceAtMost(yBuf.limit() - start).coerceAtLeast(0)
                if (len == 0) continue
                yBuf.position(start); yBuf.get(yRowScratch, 0, len)
                val dstRow = y * safeW
                for (x in 0 until safeW) {
                    val sx = yx[x]
                    nv21[dstRow + x] = if (sx < len) yRowScratch[sx] else 0
                }
            }

            val ux = btUXMap
            val vx = btVXMap
            var dst = ySize
            for (y in 0 until ch) {
                val sy = (cTop + (y * srcCh) / ch).coerceIn(0, maxCy)
                val uStart = sy * uRS; val vStart = sy * vRS
                val uLen = uRS.coerceAtMost(uBuf.limit() - uStart).coerceAtLeast(0)
                val vLen = vRS.coerceAtMost(vBuf.limit() - vStart).coerceAtLeast(0)
                if (uLen > 0) { uBuf.position(uStart); uBuf.get(uRowScratch, 0, uLen) }
                if (vLen > 0) { vBuf.position(vStart); vBuf.get(vRowScratch, 0, vLen) }
                for (x in 0 until cw) {
                    val vi = vx[x]
                    val ui = ux[x]
                    nv21[dst++] = if (vi < vLen) vRowScratch[vi] else 128.toByte()
                    nv21[dst++] = if (ui < uLen) uRowScratch[ui] else 128.toByte()
                }
            }

            jpegOutStream.reset()
            val img = YuvImage(nv21, ImageFormat.NV21, safeW, safeH, null)
            img.compressToJpeg(Rect(0, 0, safeW, safeH), quality.coerceIn(18, 85), jpegOutStream)
            jpegOutStream.toByteArray()
        } catch (_: Exception) {
            null
        }
    }
}
