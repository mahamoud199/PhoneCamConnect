package com.phonecam.connect.stream

import android.graphics.SurfaceTexture
import android.opengl.EGL14
import android.opengl.EGLConfig
import android.opengl.EGLContext
import android.opengl.EGLDisplay
import android.opengl.EGLExt
import android.opengl.EGLSurface
import android.opengl.GLES11Ext
import android.opengl.GLES20
import android.os.Handler
import android.os.HandlerThread
import android.util.Log
import android.view.Surface
import androidx.camera.core.SurfaceRequest
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executor
import java.util.concurrent.TimeUnit
import kotlin.math.abs

/**
 * Zero-copy GPU bridge from CameraX Preview (SurfaceTexture / GL_TEXTURE_EXTERNAL_OES)
 * straight into MediaCodec.createInputSurface() via EGL14 + GLES20.
 *
 * Eliminates all CPU YUV_420_888 plane copying, slashes latency & phone thermals,
 * avoids vendor chroma/stride bugs, and performs exact aspect-ratio center-crop in the
 * shader while preserving the raw unrotated sensor orientation expected by Windows.
 */
class SurfaceEncoderBridge {
    companion object {
        private const val TAG = "PhoneCam"
        private const val EGL_RECORDABLE_ANDROID = 0x3142

        private const val VERTEX_SHADER = """
            attribute vec2 aPosition;
            attribute vec2 aTexCoord;
            varying vec2 vTexCoord;
            void main() {
                gl_Position = vec4(aPosition, 0.0, 1.0);
                vTexCoord = aTexCoord;
            }
        """

        private const val FRAGMENT_SHADER = """
            #extension GL_OES_EGL_image_external : require
            precision mediump float;
            uniform samplerExternalOES sTexture;
            varying vec2 vTexCoord;
            void main() {
                gl_FragColor = texture2D(sTexture, vTexCoord);
            }
        """

        private val QUAD_COORDS = floatArrayOf(
            -1f, -1f,
             1f, -1f,
            -1f,  1f,
             1f,  1f
        )
    }

    private var thread: HandlerThread? = null
    private var handler: Handler? = null

    private var eglDisplay: EGLDisplay = EGL14.EGL_NO_DISPLAY
    private var eglContext: EGLContext = EGL14.EGL_NO_CONTEXT
    private var eglConfig: EGLConfig? = null
    private var dummySurface: EGLSurface = EGL14.EGL_NO_SURFACE
    private var encoderSurface: EGLSurface = EGL14.EGL_NO_SURFACE

    private var program = 0
    private var aPositionLoc = -1
    private var aTexCoordLoc = -1
    private var sTextureLoc = -1
    private var oesTexId = 0
    private var surfaceTexture: SurfaceTexture? = null

    private val posBuffer: FloatBuffer = ByteBuffer.allocateDirect(QUAD_COORDS.size * 4)
        .order(ByteOrder.nativeOrder()).asFloatBuffer().apply {
            put(QUAD_COORDS)
            position(0)
        }
    private val texCoords = FloatArray(8)
    private val texBuffer: FloatBuffer = ByteBuffer.allocateDirect(8 * 4)
        .order(ByteOrder.nativeOrder()).asFloatBuffer()
    private val stMatrix = FloatArray(16)

    @Volatile private var srcWidth = 1280
    @Volatile private var srcHeight = 720
    @Volatile private var encWidth = 0
    @Volatile private var encHeight = 0
    @Volatile private var targetFps = 0
    private var lastEncodedNs = 0L
    private var lastPtsNs = 0L
    private var loggedMatrix = false
    private var currentOwnerToken: Any? = null

    @Volatile var isReady = false
        private set

    val glExecutor: Executor = Executor { runnable ->
        val h = handler
        if (h != null && thread?.isAlive == true) {
            h.post(runnable)
        } else {
            runnable.run()
        }
    }

    fun start(): Boolean {
        if (isReady) return true
        val t = HandlerThread("gl-encoder", android.os.Process.THREAD_PRIORITY_DISPLAY)
        t.start()
        val h = Handler(t.looper)
        thread = t
        handler = h

        val latch = CountDownLatch(1)
        var ok = false
        h.post {
            ok = initEglAndGl()
            latch.countDown()
        }
        latch.await(3, TimeUnit.SECONDS)
        isReady = ok
        if (!ok) {
            Log.e(TAG, "SurfaceEncoderBridge failed to initialize EGL; will fall back to YUV mode")
            release()
        } else {
            Log.i(TAG, "SurfaceEncoderBridge initialized (GLES20 + EGL_RECORDABLE_ANDROID)")
        }
        return ok
    }

    fun provideCameraSurface(request: SurfaceRequest) {
        val h = handler ?: run {
            request.willNotProvideSurface()
            return
        }
        val reqW = request.resolution.width
        val reqH = request.resolution.height
        h.post {
            val st = surfaceTexture
            if (st == null || !isReady) {
                request.willNotProvideSurface()
                return@post
            }
            srcWidth = reqW
            srcHeight = reqH
            loggedMatrix = false
            st.setDefaultBufferSize(reqW, reqH)
            val camSurface = Surface(st)
            request.provideSurface(camSurface, glExecutor) {
                try { camSurface.release() } catch (_: Exception) {}
            }
            Log.i(TAG, "SurfaceEncoderBridge bound camera Surface ${reqW}x${reqH}")
        }
    }

    fun attachEncoder(owner: Any, surface: Surface, width: Int, height: Int, fps: Int): Boolean {
        val h = handler ?: return false
        if (!isReady) return false
        val latch = CountDownLatch(1)
        var ok = false
        h.post {
            ok = attachEncoderOnGl(owner, surface, width, height, fps)
            latch.countDown()
        }
        return latch.await(2, TimeUnit.SECONDS) && ok
    }

    fun detachEncoder(owner: Any? = null) {
        val h = handler ?: return
        if (Thread.currentThread() === thread) {
            detachEncoderOnGl(owner)
            return
        }
        val latch = CountDownLatch(1)
        if (!h.post {
                detachEncoderOnGl(owner)
                latch.countDown()
            }
        ) {
            return
        }
        latch.await(2, TimeUnit.SECONDS)
    }

    fun release() {
        val h = handler
        val t = thread
        isReady = false
        if (h != null && t != null && t.isAlive) {
            val latch = CountDownLatch(1)
            h.post {
                detachEncoderOnGl(null)
                releaseGlOnThread()
                latch.countDown()
            }
            latch.await(2, TimeUnit.SECONDS)
            t.quitSafely()
            try { t.join(1000) } catch (_: InterruptedException) {}
        }
        handler = null
        thread = null
    }

    private fun initEglAndGl(): Boolean {
        return try {
            val dpy = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY)
            if (dpy == EGL14.EGL_NO_DISPLAY) return false
            val version = IntArray(2)
            if (!EGL14.eglInitialize(dpy, version, 0, version, 1)) return false
            eglDisplay = dpy

            val attribs = intArrayOf(
                EGL14.EGL_RED_SIZE, 8,
                EGL14.EGL_GREEN_SIZE, 8,
                EGL14.EGL_BLUE_SIZE, 8,
                EGL14.EGL_ALPHA_SIZE, 8,
                EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT,
                EGL_RECORDABLE_ANDROID, 1,
                EGL14.EGL_NONE
            )
            val configs = arrayOfNulls<EGLConfig>(1)
            val numConfigs = IntArray(1)
            if (!EGL14.eglChooseConfig(dpy, attribs, 0, configs, 0, 1, numConfigs, 0) || numConfigs[0] <= 0) {
                return false
            }
            eglConfig = configs[0]

            val ctxAttribs = intArrayOf(EGL14.EGL_CONTEXT_CLIENT_VERSION, 2, EGL14.EGL_NONE)
            val ctx = EGL14.eglCreateContext(dpy, eglConfig, EGL14.EGL_NO_CONTEXT, ctxAttribs, 0)
            if (ctx == null || ctx == EGL14.EGL_NO_CONTEXT) return false
            eglContext = ctx

            val pbufAttribs = intArrayOf(EGL14.EGL_WIDTH, 1, EGL14.EGL_HEIGHT, 1, EGL14.EGL_NONE)
            val pbuf = EGL14.eglCreatePbufferSurface(dpy, eglConfig, pbufAttribs, 0)
            if (pbuf == null || pbuf == EGL14.EGL_NO_SURFACE) return false
            dummySurface = pbuf

            if (!EGL14.eglMakeCurrent(dpy, dummySurface, dummySurface, eglContext)) return false

            program = createProgram(VERTEX_SHADER, FRAGMENT_SHADER)
            if (program == 0) return false
            aPositionLoc = GLES20.glGetAttribLocation(program, "aPosition")
            aTexCoordLoc = GLES20.glGetAttribLocation(program, "aTexCoord")
            sTextureLoc = GLES20.glGetUniformLocation(program, "sTexture")

            val texIds = IntArray(1)
            GLES20.glGenTextures(1, texIds, 0)
            oesTexId = texIds[0]
            GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oesTexId)
            GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MIN_FILTER, GLES20.GL_LINEAR)
            GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MAG_FILTER, GLES20.GL_LINEAR)
            GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_S, GLES20.GL_CLAMP_TO_EDGE)
            GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_T, GLES20.GL_CLAMP_TO_EDGE)

            val st = SurfaceTexture(oesTexId)
            st.setDefaultBufferSize(srcWidth, srcHeight)
            st.setOnFrameAvailableListener({ onFrameAvailable() }, handler)
            surfaceTexture = st
            true
        } catch (e: Exception) {
            Log.e(TAG, "initEglAndGl failed", e)
            false
        }
    }

    private fun attachEncoderOnGl(owner: Any, surface: Surface, width: Int, height: Int, fps: Int): Boolean {
        return try {
            detachEncoderOnGl(null)
            val attribs = intArrayOf(EGL14.EGL_NONE)
            val winSurface = EGL14.eglCreateWindowSurface(eglDisplay, eglConfig, surface, attribs, 0)
            if (winSurface == null || winSurface == EGL14.EGL_NO_SURFACE) {
                Log.e(TAG, "eglCreateWindowSurface failed: 0x${Integer.toHexString(EGL14.eglGetError())}")
                return false
            }
            if (!EGL14.eglMakeCurrent(eglDisplay, winSurface, winSurface, eglContext)) {
                Log.e(TAG, "eglMakeCurrent(win) failed: 0x${Integer.toHexString(EGL14.eglGetError())}")
                EGL14.eglDestroySurface(eglDisplay, winSurface)
                return false
            }
            encoderSurface = winSurface
            currentOwnerToken = owner
            encWidth = width
            encHeight = height
            targetFps = fps
            lastEncodedNs = 0L
            loggedMatrix = false
            Log.i(TAG, "SurfaceEncoderBridge attached encoder ${width}x${height}@${fps}")
            true
        } catch (e: Exception) {
            Log.e(TAG, "attachEncoderOnGl failed", e)
            false
        }
    }

    private fun detachEncoderOnGl(owner: Any?) {
        if (owner != null && currentOwnerToken !== owner) return
        val old = encoderSurface
        encoderSurface = EGL14.EGL_NO_SURFACE
        currentOwnerToken = null
        encWidth = 0
        encHeight = 0
        if (eglDisplay != EGL14.EGL_NO_DISPLAY && dummySurface != EGL14.EGL_NO_SURFACE && eglContext != EGL14.EGL_NO_CONTEXT) {
            EGL14.eglMakeCurrent(eglDisplay, dummySurface, dummySurface, eglContext)
        }
        if (old != EGL14.EGL_NO_SURFACE && eglDisplay != EGL14.EGL_NO_DISPLAY) {
            EGL14.eglDestroySurface(eglDisplay, old)
        }
    }

    private fun onFrameAvailable() {
        val st = surfaceTexture ?: return
        try {
            st.updateTexImage()
        } catch (e: Exception) {
            Log.w(TAG, "updateTexImage failed", e)
            return
        }
        if (encoderSurface == EGL14.EGL_NO_SURFACE || encWidth <= 0 || encHeight <= 0) return

        val nowNs = System.nanoTime()
        if (targetFps in 1..27) {
            val minIntervalNs = (1_000_000_000L / targetFps) * 88L / 100L
            if (lastEncodedNs > 0L && (nowNs - lastEncodedNs) < minIntervalNs) {
                return
            }
        }
        lastEncodedNs = nowNs

        st.getTransformMatrix(stMatrix)
        // Extract crop box in raw sensor buffer texture coordinates from the 4 transformed unit corners.
        // This strips any BufferQueue rotation/mirror so the encoded frame always matches ImageAnalysis's
        // raw landscape sensor orientation (while Windows Auto-rotate uses transformationInfo.rotationDegrees).
        val u0 = stMatrix[12]
        val v0 = stMatrix[13]
        val u1 = stMatrix[0] + stMatrix[12]
        val v1 = stMatrix[1] + stMatrix[13]
        val u2 = stMatrix[4] + stMatrix[12]
        val v2 = stMatrix[5] + stMatrix[13]
        val u3 = stMatrix[0] + stMatrix[4] + stMatrix[12]
        val v3 = stMatrix[1] + stMatrix[5] + stMatrix[13]
        val minU = minOf(u0, u1, u2, u3)
        val maxU = maxOf(u0, u1, u2, u3)
        val minV = minOf(v0, v1, v2, v3)
        val maxV = maxOf(v0, v1, v2, v3)

        val srcAspect = srcWidth.toFloat() / srcHeight.coerceAtLeast(1).toFloat()
        val encAspect = encWidth.toFloat() / encHeight.coerceAtLeast(1).toFloat()
        var scaleU = 1f
        var scaleV = 1f
        if (abs(srcAspect - encAspect) > 0.02f) {
            if (srcAspect > encAspect) {
                scaleU = encAspect / srcAspect
            } else {
                scaleV = srcAspect / encAspect
            }
        }
        val midU = (minU + maxU) * 0.5f
        val halfU = (maxU - minU) * 0.5f * scaleU
        val midV = (minV + maxV) * 0.5f
        val halfV = (maxV - minV) * 0.5f * scaleV

        val uLeft = midU - halfU
        val uRight = midU + halfU
        val vTop = midV - halfV
        val vBottom = midV + halfV

        if (!loggedMatrix) {
            loggedMatrix = true
            Log.i(
                TAG,
                "Surface frame src=${srcWidth}x${srcHeight} enc=${encWidth}x${encHeight} " +
                    "st=[${"%.2f".format(stMatrix[0])},${"%.2f".format(stMatrix[1])},${"%.2f".format(stMatrix[4])},${"%.2f".format(stMatrix[5])}," +
                    "${"%.2f".format(stMatrix[12])},${"%.2f".format(stMatrix[13])}] " +
                    "uv=[${"%.3f".format(uLeft)}..${"%.3f".format(uRight)}, ${"%.3f".format(vTop)}..${"%.3f".format(vBottom)}]"
            )
        }

        // OpenGL quad vertices: BL(-1,-1), BR(1,-1), TL(-1,1), TR(1,1)
        // EGL_TEXTURE_EXTERNAL_OES raw buffer coords: (0,0) = top-left, (1,1) = bottom-right.
        texCoords[0] = uLeft;  texCoords[1] = vBottom
        texCoords[2] = uRight; texCoords[3] = vBottom
        texCoords[4] = uLeft;  texCoords[5] = vTop
        texCoords[6] = uRight; texCoords[7] = vTop
        texBuffer.clear()
        texBuffer.put(texCoords)
        texBuffer.position(0)

        GLES20.glViewport(0, 0, encWidth, encHeight)
        GLES20.glUseProgram(program)

        GLES20.glActiveTexture(GLES20.GL_TEXTURE0)
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oesTexId)
        GLES20.glUniform1i(sTextureLoc, 0)

        GLES20.glEnableVertexAttribArray(aPositionLoc)
        GLES20.glVertexAttribPointer(aPositionLoc, 2, GLES20.GL_FLOAT, false, 0, posBuffer)
        GLES20.glEnableVertexAttribArray(aTexCoordLoc)
        GLES20.glVertexAttribPointer(aTexCoordLoc, 2, GLES20.GL_FLOAT, false, 0, texBuffer)

        GLES20.glDrawArrays(GLES20.GL_TRIANGLE_STRIP, 0, 4)

        GLES20.glDisableVertexAttribArray(aPositionLoc)
        GLES20.glDisableVertexAttribArray(aTexCoordLoc)

        val safePtsNs = if (nowNs <= lastPtsNs) lastPtsNs + 1_000L else nowNs
        lastPtsNs = safePtsNs
        EGLExt.eglPresentationTimeANDROID(eglDisplay, encoderSurface, safePtsNs)
        EGL14.eglSwapBuffers(eglDisplay, encoderSurface)
    }

    private fun releaseGlOnThread() {
        try { surfaceTexture?.setOnFrameAvailableListener(null) } catch (_: Exception) {}
        try { surfaceTexture?.release() } catch (_: Exception) {}
        surfaceTexture = null

        if (oesTexId != 0) {
            GLES20.glDeleteTextures(1, intArrayOf(oesTexId), 0)
            oesTexId = 0
        }
        if (program != 0) {
            GLES20.glDeleteProgram(program)
            program = 0
        }
        if (eglDisplay != EGL14.EGL_NO_DISPLAY) {
            EGL14.eglMakeCurrent(eglDisplay, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
            if (dummySurface != EGL14.EGL_NO_SURFACE) EGL14.eglDestroySurface(eglDisplay, dummySurface)
            if (eglContext != EGL14.EGL_NO_CONTEXT) EGL14.eglDestroyContext(eglDisplay, eglContext)
            EGL14.eglReleaseThread()
            EGL14.eglTerminate(eglDisplay)
        }
        dummySurface = EGL14.EGL_NO_SURFACE
        eglContext = EGL14.EGL_NO_CONTEXT
        eglDisplay = EGL14.EGL_NO_DISPLAY
    }

    private fun loadShader(type: Int, source: String): Int {
        val shader = GLES20.glCreateShader(type)
        GLES20.glShaderSource(shader, source)
        GLES20.glCompileShader(shader)
        val compiled = IntArray(1)
        GLES20.glGetShaderiv(shader, GLES20.GL_COMPILE_STATUS, compiled, 0)
        if (compiled[0] == 0) {
            Log.e(TAG, "Shader compile error: ${GLES20.glGetShaderInfoLog(shader)}")
            GLES20.glDeleteShader(shader)
            return 0
        }
        return shader
    }

    private fun createProgram(vsSrc: String, fsSrc: String): Int {
        val vs = loadShader(GLES20.GL_VERTEX_SHADER, vsSrc)
        val fs = loadShader(GLES20.GL_FRAGMENT_SHADER, fsSrc)
        if (vs == 0 || fs == 0) return 0
        val prog = GLES20.glCreateProgram()
        GLES20.glAttachShader(prog, vs)
        GLES20.glAttachShader(prog, fs)
        GLES20.glLinkProgram(prog)
        GLES20.glDeleteShader(vs)
        GLES20.glDeleteShader(fs)
        val linked = IntArray(1)
        GLES20.glGetProgramiv(prog, GLES20.GL_LINK_STATUS, linked, 0)
        if (linked[0] == 0) {
            Log.e(TAG, "Program link error: ${GLES20.glGetProgramInfoLog(prog)}")
            GLES20.glDeleteProgram(prog)
            return 0
        }
        return prog
    }
}
