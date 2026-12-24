package com.phonecam.connect.bluetooth

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothServerSocket
import android.bluetooth.BluetoothSocket
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.os.Build
import android.util.Log
import androidx.core.content.ContextCompat
import org.json.JSONObject
import java.io.BufferedOutputStream
import java.io.BufferedReader
import java.io.InputStreamReader
import java.util.UUID
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

enum class BluetoothState {
    STARTING,
    LISTENING,
    CONNECTED,
    PERMISSION_REQUIRED,
    DISABLED,
    UNAVAILABLE,
    ERROR
}

/**
 * Full-duplex, synchronized JSON control channel over Classic Bluetooth RFCOMM SPP.
 * Used for authenticated pairing, discovery/bootstrap (get_network_info), telemetry push,
 * and out-of-band remote control — never HD video.
 */
interface BluetoothPeerSession {
    val remoteName: String
    val remoteAddress: String
    fun send(obj: JSONObject)
    fun trySendIfIdle(obj: JSONObject): Boolean
    /** Enqueue a raw binary PCC1 H.264 frame atomically on the same RFCOMM stream.
     *  Returns false if congested (caller should wait for next IDR keyframe). */
    fun trySendBinaryFrame(packet: ByteArray, isKeyOrConfig: Boolean, onWriteDone: (Long) -> Unit = {}): Boolean
    fun close()
}

class BluetoothControl(
    private val context: Context,
    private val onClientConnected: (BluetoothPeerSession) -> Unit,
    private val onClientLine: (BluetoothPeerSession, String) -> Unit,
    private val onClientDisconnected: (BluetoothPeerSession) -> Unit,
    private val onStateChanged: (BluetoothState) -> Unit = {}
) {
    companion object {
        val SPP_UUID: UUID = UUID.fromString("00001101-0000-1000-8000-00805F9B34FB")
        const val SERVICE_NAME = "PhoneCamConnect"
    }

    private class SocketSession(
        private val socket: BluetoothSocket,
        override val remoteName: String,
        override val remoteAddress: String
    ) : BluetoothPeerSession {
        private val outStream = BufferedOutputStream(socket.outputStream, 16 * 1024)
        private val writeLock = Any()
        private val pendingCount = AtomicInteger(0)
        private val queuedVideoBytes = AtomicLong(0L)
        @Volatile private var waitingForKeyframe = false
        private val sendExecutor = Executors.newSingleThreadExecutor { r ->
            Thread(r, "bt-write").apply { isDaemon = true }
        }
        @Volatile private var closed = false

        override fun send(obj: JSONObject) {
            if (closed) return
            val bytes = (obj.toString() + "\n").toByteArray(Charsets.UTF_8)
            pendingCount.incrementAndGet()
            try {
                sendExecutor.execute {
                    try {
                        if (closed) return@execute
                        synchronized(writeLock) {
                            outStream.write(bytes)
                            outStream.flush()
                        }
                    } catch (_: Exception) {
                        close()
                    } finally {
                        pendingCount.decrementAndGet()
                    }
                }
            } catch (_: Exception) {
                pendingCount.decrementAndGet()
            }
        }

        override fun trySendIfIdle(obj: JSONObject): Boolean {
            if (closed || pendingCount.get() >= 1) return false
            send(obj)
            return true
        }

        override fun trySendBinaryFrame(
            packet: ByteArray,
            isKeyOrConfig: Boolean,
            onWriteDone: (Long) -> Unit
        ): Boolean {
            if (closed) return false
            if (waitingForKeyframe && !isKeyOrConfig) return false
            val maxQueueBytes = if (isKeyOrConfig) 180_000L else 90_000L
            if (queuedVideoBytes.get() > maxQueueBytes) {
                waitingForKeyframe = true
                return false
            }
            if (isKeyOrConfig) waitingForKeyframe = false

            queuedVideoBytes.addAndGet(packet.size.toLong())
            try {
                sendExecutor.execute {
                    val t0 = System.currentTimeMillis()
                    try {
                        if (closed) return@execute
                        synchronized(writeLock) {
                            outStream.write(packet)
                            outStream.flush()
                        }
                        onWriteDone(System.currentTimeMillis() - t0)
                    } catch (_: Exception) {
                        close()
                    } finally {
                        queuedVideoBytes.addAndGet(-packet.size.toLong())
                    }
                }
                return true
            } catch (_: Exception) {
                queuedVideoBytes.addAndGet(-packet.size.toLong())
                return false
            }
        }

        override fun close() {
            if (closed) return
            closed = true
            sendExecutor.shutdownNow()
            try { socket.close() } catch (_: Exception) {}
        }
    }

    @Volatile private var running = false
    @Volatile private var stoppedExplicitly = false
    @Volatile private var receiverRegistered = false
    @Volatile private var serverSocket: BluetoothServerSocket? = null
    @Volatile var state: BluetoothState = BluetoothState.UNAVAILABLE
        private set

    private val activeSessions = CopyOnWriteArraySet<SocketSession>()

    private val btStateReceiver = object : BroadcastReceiver() {
        override fun onReceive(ctx: Context?, intent: Intent?) {
            if (intent?.action != BluetoothAdapter.ACTION_STATE_CHANGED) return
            when (intent.getIntExtra(BluetoothAdapter.EXTRA_STATE, BluetoothAdapter.ERROR)) {
                BluetoothAdapter.STATE_ON -> {
                    if (!stoppedExplicitly && !running) {
                        Log.i("PhoneCam", "Bluetooth turned ON — restarting RFCOMM server")
                        startServerLoop()
                    }
                }
                BluetoothAdapter.STATE_TURNING_OFF, BluetoothAdapter.STATE_OFF -> {
                    stopServerLoopOnly()
                    updateState(BluetoothState.DISABLED)
                }
            }
        }
    }

    private fun updateState(next: BluetoothState) {
        state = next
        onStateChanged(next)
    }

    private fun updateListeningOrConnected() {
        if (!running) return
        updateState(if (activeSessions.isNotEmpty()) BluetoothState.CONNECTED else BluetoothState.LISTENING)
    }

    fun hasConnectPermission(): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_CONNECT) ==
                PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
    }

    fun hasAdvertisePermission(): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_ADVERTISE) ==
                PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
    }

    private fun getAdapter(): BluetoothAdapter? {
        val manager = context.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
        return manager?.adapter
    }

    fun start() {
        stoppedExplicitly = false
        registerStateReceiverIfNeeded()
        startServerLoop()
    }

    private fun registerStateReceiverIfNeeded() {
        if (receiverRegistered) return
        try {
            val filter = IntentFilter(BluetoothAdapter.ACTION_STATE_CHANGED)
            ContextCompat.registerReceiver(
                context, btStateReceiver, filter, ContextCompat.RECEIVER_NOT_EXPORTED
            )
            receiverRegistered = true
        } catch (e: Exception) {
            Log.w("PhoneCam", "bt receiver register failed", e)
        }
    }

    @SuppressLint("MissingPermission")
    private fun startServerLoop() {
        if (running) return
        val adapter = getAdapter()
        if (adapter == null) {
            updateState(BluetoothState.UNAVAILABLE)
            return
        }
        if (!hasConnectPermission()) {
            updateState(BluetoothState.PERMISSION_REQUIRED)
            return
        }
        if (!adapter.isEnabled) {
            updateState(BluetoothState.DISABLED)
            return
        }

        running = true
        updateState(BluetoothState.STARTING)
        Thread({
            try {
                val srv = adapter.listenUsingRfcommWithServiceRecord(SERVICE_NAME, SPP_UUID)
                serverSocket = srv
                updateListeningOrConnected()
                while (running) {
                    val socket = try { srv.accept() } catch (_: Exception) { break } ?: break
                    val devName = try { socket.remoteDevice?.name } catch (_: Exception) { null } ?: "Bluetooth PC"
                    val devAddr = try { socket.remoteDevice?.address } catch (_: Exception) { null } ?: ""
                    val session = SocketSession(socket, devName, devAddr)
                    activeSessions.add(session)
                    updateListeningOrConnected()
                    onClientConnected(session)

                    Thread({
                        try {
                            val reader = BufferedReader(InputStreamReader(socket.inputStream, Charsets.UTF_8))
                            while (running) {
                                val line = reader.readLine() ?: break
                                if (line.isBlank()) continue
                                onClientLine(session, line)
                            }
                        } catch (e: Exception) {
                            Log.d("PhoneCam", "bt client closed: ${e.message}")
                        } finally {
                            activeSessions.remove(session)
                            session.close()
                            onClientDisconnected(session)
                            updateListeningOrConnected()
                        }
                    }, "bt-client-read").apply { isDaemon = true; start() }
                }
            } catch (e: SecurityException) {
                Log.w("PhoneCam", "bt permission denied", e)
                updateState(BluetoothState.PERMISSION_REQUIRED)
            } catch (e: Exception) {
                if (running) {
                    Log.w("PhoneCam", "bt server error", e)
                    updateState(BluetoothState.ERROR)
                }
            } finally {
                running = false
                try { serverSocket?.close() } catch (_: Exception) {}
                serverSocket = null
            }
        }, "bt-server").apply { isDaemon = true; start() }
    }

    private fun stopServerLoopOnly() {
        running = false
        try { serverSocket?.close() } catch (_: Exception) {}
        serverSocket = null
        activeSessions.forEach { it.close() }
        activeSessions.clear()
    }

    fun stop() {
        stoppedExplicitly = true
        stopServerLoopOnly()
        if (receiverRegistered) {
            try { context.unregisterReceiver(btStateReceiver) } catch (_: Exception) {}
            receiverRegistered = false
        }
    }

    fun makeEnableBluetoothIntent(): Intent = Intent(BluetoothAdapter.ACTION_REQUEST_ENABLE)

    fun makeDiscoverableIntent(seconds: Int = 120): Intent =
        Intent(BluetoothAdapter.ACTION_REQUEST_DISCOVERABLE).apply {
            putExtra(BluetoothAdapter.EXTRA_DISCOVERABLE_DURATION, seconds)
        }
}
