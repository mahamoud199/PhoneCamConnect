package com.phonecam.connect.net

import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.BatteryManager
import android.os.Build
import android.util.Base64
import android.util.Log
import com.phonecam.connect.bluetooth.BluetoothPeerSession
import com.phonecam.connect.data.TrustedPc
import kotlinx.coroutines.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.json.JSONArray
import org.json.JSONObject
import java.io.*
import java.net.*
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.atomic.AtomicInteger

data class PairingRequestInfo(
    val clientId: String,
    val clientName: String,
    val pairingCode: String?,
    val transport: String
)

data class BtVideoConfig(
    val width: Int = 320,
    val height: Int = 240,
    val fps: Int = 12,
    val quality: Int = 36
)

data class BtH264Config(
    val width: Int = 512,
    val height: Int = 288,
    val fps: Int = 15,
    val bitrateKbps: Int = 450
)

/**
 * Discovery (UDP 47810) + Unified Authenticated Control (TCP 47811 + Bluetooth RFCOMM)
 * + Authenticated Video (TCP 47812 framed H.264).
 *
 * Security guarantees:
 * - Both TCP 47811 and Bluetooth RFCOMM require pairing (multi-PC tokens or user approval).
 * - TCP 47812 video connections are accepted ONLY from IPs holding an actively paired
 *   TCP control session (works identically over Wi-Fi, USB tethering, hotspot, and adb forward).
 * - Token comparison is constant-time.
 */
class PhoneCamServer(
    private val context: Context,
    private val deviceId: String,
    private val trustedPcsProvider: () -> List<TrustedPc>,
    private val onPairingRequest: suspend (PairingRequestInfo) -> Boolean,
    private val onTrustedPcSaved: suspend (clientId: String, clientName: String, token: String) -> Unit,
    private val onTrustedPcTouched: suspend (clientId: String, clientName: String) -> Unit,
    private val onConfig: suspend (Protocol.VideoConfig) -> Unit,
    private val onCameraControl: suspend (Protocol.CameraControlUpdate) -> Unit,
    private val onRequestKeyframe: () -> Unit,
    private val onStreamStart: suspend () -> Unit,
    private val onStreamStop: suspend () -> Unit,
    private val onBtVideoChanged: (BtVideoConfig?) -> Unit = {},
    private val onBtH264Changed: (BtH264Config?) -> Unit = {},
    private val onBtH264Congestion: (avgWriteMs: Long, dropped: Boolean) -> Unit = { _, _ -> },
    private val onClientsChanged: (tcpClientName: String?, btClientName: String?) -> Unit,
    private val onVideoClientConnected: () -> Unit,
    private val statusProvider: () -> JSONObject,
    private val bluetoothActiveProvider: () -> Boolean
) {
    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private val videoLock = Any()
    private val pairingMutex = Mutex()
    private val seq = AtomicInteger(0)

    @Volatile private var discoverySocket: DatagramSocket? = null
    @Volatile private var controlServer: ServerSocket? = null
    @Volatile private var videoServer: ServerSocket? = null
    @Volatile private var videoSocket: Socket? = null
    @Volatile private var videoOut: OutputStream? = null
    @Volatile private var lastCodecConfig: ByteArray? = null
    @Volatile private var started = false
    @Volatile private var lastBestIp: String? = null

    private val activeControlSessions = CopyOnWriteArraySet<ControlSession>()
    private val btSessionMap = ConcurrentHashMap<BluetoothPeerSession, ControlSession>()
    private val btVideoPeers = CopyOnWriteArraySet<BluetoothPeerSession>()
    private val btH264Peers = CopyOnWriteArraySet<BluetoothPeerSession>()
    private val btWriteMsSum = java.util.concurrent.atomic.AtomicLong(0L)
    private val btWriteCount = java.util.concurrent.atomic.AtomicInteger(0)
    private val btDroppedFlag = java.util.concurrent.atomic.AtomicBoolean(false)
    @Volatile private var activeBtVideoConfig: BtVideoConfig? = null
    @Volatile private var activeBtH264Config: BtH264Config? = null

    @Volatile var config: Protocol.VideoConfig = Protocol.VideoConfig.STANDARD

    private interface SessionTransport {
        val kind: String // "tcp" or "bluetooth"
        val remoteIp: String?
        val btPeer: BluetoothPeerSession? get() = null
        fun send(obj: JSONObject)
        fun close()
    }

    private class TcpTransport(
        private val socket: Socket,
        private val writer: PrintWriter
    ) : SessionTransport {
        private val writeLock = Any()
        override val kind: String = "tcp"
        override val remoteIp: String? = normalizeIp(socket.inetAddress?.hostAddress)

        override fun send(obj: JSONObject) {
            val line = obj.toString()
            try {
                synchronized(writeLock) {
                    writer.println(line)
                    writer.flush()
                }
            } catch (_: Exception) {
                // Socket closed
            }
        }

        override fun close() {
            try { socket.close() } catch (_: Exception) {}
        }
    }

    private class BtTransport(
        private val peer: BluetoothPeerSession
    ) : SessionTransport {
        override val kind: String = "bluetooth"
        override val remoteIp: String? = null
        override val btPeer: BluetoothPeerSession = peer
        override fun send(obj: JSONObject) = peer.send(obj)
        override fun close() = peer.close()
    }

    private class ControlSession(
        val transport: SessionTransport,
        @Volatile var paired: Boolean = false,
        @Volatile var clientId: String? = null,
        @Volatile var clientName: String? = null
    ) {
        fun send(obj: JSONObject) = transport.send(obj)
        fun close() = transport.close()
    }

    fun start() {
        if (started) return
        started = true
        lastBestIp = getNetworkAddresses().firstOrNull()?.ip
        scope.launch { discoveryLoop() }
        scope.launch { controlLoop() }
        scope.launch { videoLoop() }
        scope.launch { statusBroadcastLoop() }
    }

    fun stop() {
        started = false
        try { discoverySocket?.close() } catch (_: Exception) {}
        try { controlServer?.close() } catch (_: Exception) {}
        try { videoServer?.close() } catch (_: Exception) {}
        synchronized(videoLock) {
            try { videoSocket?.close() } catch (_: Exception) {}
            videoSocket = null
            videoOut = null
        }
        activeControlSessions.forEach { it.close() }
        activeControlSessions.clear()
        btSessionMap.clear()
        btVideoPeers.clear()
        btH264Peers.clear()
        activeBtVideoConfig = null
        activeBtH264Config = null
        onBtVideoChanged(null)
        onBtH264Changed(null)
        scope.cancel()
        notifyClientSummary()
    }

    fun revokeActiveSessions() {
        activeControlSessions.forEach { session ->
            session.paired = false
            session.close()
        }
        activeControlSessions.clear()
        btSessionMap.clear()
        btVideoPeers.clear()
        btH264Peers.clear()
        activeBtVideoConfig = null
        activeBtH264Config = null
        onBtVideoChanged(null)
        onBtH264Changed(null)
        synchronized(videoLock) {
            try { videoSocket?.close() } catch (_: Exception) {}
            videoSocket = null
            videoOut = null
        }
        notifyClientSummary()
    }

    fun revokeClient(clientId: String) {
        val toClose = activeControlSessions.filter { it.clientId == clientId }
        toClose.forEach { session ->
            session.paired = false
            session.close()
            activeControlSessions.remove(session)
        }
        btSessionMap.entries.removeIf { it.value.clientId == clientId }
        if (activeControlSessions.none { it.paired && it.transport.kind == "tcp" }) {
            synchronized(videoLock) {
                try { videoSocket?.close() } catch (_: Exception) {}
                videoSocket = null
                videoOut = null
            }
        }
        notifyClientSummary()
    }

    private fun notifyClientSummary() {
        val tcpName = activeControlSessions.firstOrNull { it.paired && it.transport.kind == "tcp" }?.clientName
        val btName = activeControlSessions.firstOrNull { it.paired && it.transport.kind == "bluetooth" }?.clientName
        onClientsChanged(tcpName, btName)
    }

    fun notifyStatusChanged() {
        val status = buildStatusJson()
        activeControlSessions.forEach { session ->
            if (session.paired) session.send(status)
        }
    }

    // ---- Bluetooth session hooks (same auth + command handling as TCP 47811) ----

    fun onBluetoothClientConnected(peer: BluetoothPeerSession) {
        val session = ControlSession(BtTransport(peer), clientName = peer.remoteName)
        btSessionMap[peer] = session
        activeControlSessions.add(session)
    }

    fun onBluetoothClientLine(peer: BluetoothPeerSession, line: String) {
        val session = btSessionMap[peer] ?: return
        scope.launch {
            handleControlLine(session, line)
        }
    }

    fun onBluetoothClientDisconnected(peer: BluetoothPeerSession) {
        val session = btSessionMap.remove(peer)
        if (btVideoPeers.remove(peer) && btVideoPeers.isEmpty()) {
            activeBtVideoConfig = null
            onBtVideoChanged(null)
        }
        if (btH264Peers.remove(peer) && btH264Peers.isEmpty()) {
            activeBtH264Config = null
            onBtH264Changed(null)
        }
        if (session != null) {
            activeControlSessions.remove(session)
            notifyClientSummary()
        }
    }

    fun sendBluetoothH264Frame(data: ByteArray, keyframe: Boolean, ptsUs: Long, isConfig: Boolean) {
        if (isConfig) lastCodecConfig = data.copyOf()
        if (btH264Peers.isEmpty() || data.isEmpty()) return
        val packet = Protocol.packFrame(
            if (isConfig) Protocol.FRAME_TYPE_CONFIG else Protocol.FRAME_TYPE_VIDEO,
            keyframe || isConfig,
            ptsUs,
            seq.getAndIncrement(),
            data
        )
        var anyDropped = false
        btH264Peers.forEach { peer ->
            val ok = peer.trySendBinaryFrame(packet, keyframe || isConfig) { ms ->
                btWriteMsSum.addAndGet(ms)
                btWriteCount.incrementAndGet()
            }
            if (!ok) anyDropped = true
        }
        if (anyDropped) btDroppedFlag.set(true)
    }

    fun sendBluetoothJpegFrame(jpeg: ByteArray, width: Int, height: Int) {
        if (btVideoPeers.isEmpty() || jpeg.isEmpty()) return
        val msg = JSONObject()
            .put("type", "bt_frame")
            .put("width", width)
            .put("height", height)
            .put("ts", System.currentTimeMillis())
            .put("jpeg", Base64.encodeToString(jpeg, Base64.NO_WRAP))
        btVideoPeers.forEach { peer ->
            peer.trySendIfIdle(msg)
        }
    }

    private fun batteryInfo(): Pair<Int, Double?> {
        return try {
            val i = context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
            val level = i?.getIntExtra(BatteryManager.EXTRA_LEVEL, -1) ?: -1
            val scale = i?.getIntExtra(BatteryManager.EXTRA_SCALE, 100) ?: 100
            val pct = if (level >= 0 && scale > 0) (level * 100 / scale).coerceIn(0, 100) else -1
            val tempTenths = i?.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, Int.MIN_VALUE) ?: Int.MIN_VALUE
            val tempC = if (tempTenths != Int.MIN_VALUE && tempTenths > -400 && tempTenths < 1200) {
                tempTenths / 10.0
            } else {
                null
            }
            pct to tempC
        } catch (_: Exception) {
            -1 to null
        }
    }

    private fun buildHelloAckJson(): JSONObject {
        val transports = mutableListOf("wifi", "usb")
        if (bluetoothActiveProvider()) transports.add("bluetooth")
        val (pct, _) = batteryInfo()
        return JSONObject()
            .put("type", "hello_ack")
            .put("version", Protocol.PROTOCOL_VERSION)
            .put("deviceId", deviceId)
            .put("deviceName", Build.MODEL ?: "Android Phone")
            .put("model", Build.MODEL ?: "Android")
            .put("controlPort", Protocol.CONTROL_PORT)
            .put("videoPort", Protocol.VIDEO_PORT)
            .put("transports", JSONArray(transports))
            .put("requiresPairing", true)
            .put("supportsCameraControl", true)
            .put("supportsNetworkInfo", true)
            .apply {
                if (pct in 0..100) put("battery", pct)
            }
    }

    private fun buildNetworkInfoJson(): JSONObject {
        val addresses = getNetworkAddresses()
        val arr = JSONArray()
        addresses.forEach { arr.put(it.toJson()) }
        val hotspotActive = addresses.any { it.kind == "hotspot" }
        val bestIp = addresses.firstOrNull()?.ip
        return JSONObject()
            .put("type", "network_info")
            .put("controlPort", Protocol.CONTROL_PORT)
            .put("videoPort", Protocol.VIDEO_PORT)
            .put("hotspotActive", hotspotActive)
            .put("bestIp", bestIp ?: JSONObject.NULL)
            .put("addresses", arr)
    }

    private fun buildStatusJson(): JSONObject {
        val s = statusProvider()
        s.put("type", "device_status")
        val (pct, tempC) = batteryInfo()
        if (pct in 0..100) s.put("battery", pct)
        if (tempC != null) {
            s.put("temperatureC", tempC)
            s.put("thermalWarning", tempC >= 42.0)
        }
        val bestIp = getNetworkAddresses().firstOrNull()?.ip
        if (bestIp != null) s.put("bestIp", bestIp)
        return s
    }

    private suspend fun statusBroadcastLoop() {
        while (currentCoroutineContext().isActive) {
            delay(2000)
            val currentBestIp = getNetworkAddresses().firstOrNull()?.ip
            val ipChanged = currentBestIp != lastBestIp
            if (ipChanged) {
                lastBestIp = currentBestIp
            }
            if (activeControlSessions.any { it.paired }) {
                if (btH264Peers.isNotEmpty()) {
                    val cnt = btWriteCount.getAndSet(0)
                    val sum = btWriteMsSum.getAndSet(0L)
                    val avg = if (cnt > 0) sum / cnt else 0L
                    val dropped = btDroppedFlag.getAndSet(false)
                    if (cnt > 0 || dropped) onBtH264Congestion(avg, dropped)
                }
                notifyStatusChanged()
                if (ipChanged) {
                    val netInfo = buildNetworkInfoJson()
                    activeControlSessions.forEach { session ->
                        if (session.paired) session.send(netInfo)
                    }
                }
            }
        }
    }

    private suspend fun discoveryLoop() {
        var socket: DatagramSocket? = null
        try {
            socket = DatagramSocket(null).apply {
                reuseAddress = true
                broadcast = true
                bind(InetSocketAddress(Protocol.DISCOVERY_PORT))
            }
            discoverySocket = socket
            val buf = ByteArray(2048)
            while (currentCoroutineContext().isActive) {
                val packet = DatagramPacket(buf, buf.size)
                try {
                    socket.receive(packet)
                } catch (_: Exception) {
                    break
                }
                val msgText = String(packet.data, 0, packet.length, Charsets.UTF_8)
                val isDiscover = try {
                    JSONObject(msgText).optString("type") == "discover"
                } catch (_: Exception) {
                    msgText.contains("\"discover\"")
                }
                if (!isDiscover) continue

                val transports = mutableListOf("wifi", "usb")
                if (bluetoothActiveProvider()) transports.add("bluetooth")
                val (pct, _) = batteryInfo()
                val replyObj = JSONObject()
                    .put("type", "device_announce")
                    .put("version", Protocol.PROTOCOL_VERSION)
                    .put("deviceId", deviceId)
                    .put("deviceName", Build.MODEL ?: "Android Phone")
                    .put("model", Build.MODEL ?: "Android")
                    .put("controlPort", Protocol.CONTROL_PORT)
                    .put("videoPort", Protocol.VIDEO_PORT)
                    .put("transports", JSONArray(transports))
                if (pct in 0..100) replyObj.put("battery", pct)
                val reply = replyObj.toString().toByteArray(Charsets.UTF_8)
                try {
                    socket.send(DatagramPacket(reply, reply.size, packet.address, packet.port))
                } catch (e: Exception) {
                    Log.w("PhoneCam", "discovery reply failed", e)
                }
            }
        } catch (e: Exception) {
            Log.e("PhoneCam", "discovery server error", e)
        } finally {
            try { socket?.close() } catch (_: Exception) {}
            if (discoverySocket === socket) discoverySocket = null
        }
    }

    private suspend fun controlLoop() {
        var server: ServerSocket? = null
        try {
            server = ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(Protocol.CONTROL_PORT))
            }
            controlServer = server
            while (currentCoroutineContext().isActive) {
                val client = try { server.accept() } catch (_: Exception) { break }
                try { client.tcpNoDelay = true } catch (_: Exception) {}
                scope.launch { handleTcpControl(client) }
            }
        } catch (e: Exception) {
            Log.e("PhoneCam", "control server error", e)
        } finally {
            try { server?.close() } catch (_: Exception) {}
            if (controlServer === server) controlServer = null
        }
    }

    private suspend fun handleTcpControl(client: Socket) {
        val reader = BufferedReader(InputStreamReader(client.getInputStream(), Charsets.UTF_8))
        val writer = PrintWriter(OutputStreamWriter(client.getOutputStream(), Charsets.UTF_8), true)
        val session = ControlSession(TcpTransport(client, writer))
        activeControlSessions.add(session)
        try {
            while (currentCoroutineContext().isActive) {
                val line = reader.readLine() ?: break
                if (line.isBlank()) continue
                val keepOpen = handleControlLine(session, line)
                if (!keepOpen) break
            }
        } catch (_: Exception) {
            // client disconnected
        } finally {
            activeControlSessions.remove(session)
            session.close()
            notifyClientSummary()
        }
    }

    private fun findMatchingTrustedPc(clientId: String, token: String): TrustedPc? {
        if (token.isEmpty()) return null
        val candidateBytes = token.toByteArray(Charsets.UTF_8)
        val list = trustedPcsProvider()
        // Prefer exact clientId match, then fallback to legacy-pc or any matching token
        for (pc in list) {
            if (pc.clientId == clientId || pc.clientId == "legacy-pc") {
                if (MessageDigest.isEqual(pc.token.toByteArray(Charsets.UTF_8), candidateBytes)) {
                    return pc
                }
            }
        }
        return null
    }

    private suspend fun handleControlLine(session: ControlSession, line: String): Boolean {
        val msg = try {
            JSONObject(line)
        } catch (_: Exception) {
            session.send(JSONObject().put("type", "error").put("code", "bad_json").put("message", "Invalid JSON"))
            return true
        }
        when (msg.optString("type")) {
            "hello" -> {
                session.send(buildHelloAckJson())
            }
            "pair_request" -> {
                val token = if (msg.isNull("pairingToken")) "" else msg.optString("pairingToken", "")
                val clientName = msg.optString("clientName", session.clientName ?: "Windows PC").ifBlank { "Windows PC" }
                val clientId = msg.optString("clientId", clientName).ifBlank { clientName }
                val pairingCode = if (msg.isNull("pairingCode")) null else msg.optString("pairingCode", "").ifBlank { null }

                val matchedPc = findMatchingTrustedPc(clientId, token)
                val tokenMatched = matchedPc != null

                val approved = if (tokenMatched) {
                    onTrustedPcTouched(clientId, clientName)
                    if (matchedPc!!.clientId == "legacy-pc" && clientId != "legacy-pc") {
                        onTrustedPcSaved(clientId, clientName, token)
                    }
                    true
                } else {
                    pairingMutex.withLock {
                        withTimeoutOrNull(60_000L) {
                            onPairingRequest(PairingRequestInfo(clientId, clientName, pairingCode, session.transport.kind))
                        } ?: false
                    }
                }

                session.paired = approved
                session.clientId = if (approved) clientId else null
                session.clientName = if (approved) clientName else null

                var issued: String? = null
                if (approved && !tokenMatched) {
                    val bytes = ByteArray(32).also { SecureRandom().nextBytes(it) }
                    issued = Base64.encodeToString(bytes, Base64.NO_WRAP)
                    onTrustedPcSaved(clientId, clientName, issued)
                }

                val reply = JSONObject()
                    .put("type", "pair_result")
                    .put("approved", approved)
                    .put("pairingToken", issued ?: JSONObject.NULL)
                    .put("deviceId", deviceId)
                    .put("deviceName", Build.MODEL ?: "Android Phone")
                session.send(reply)
                if (!approved) {
                    session.close()
                    return false
                }
                notifyClientSummary()
                session.send(buildStatusJson())
                session.send(buildNetworkInfoJson())
            }
            "get_network_info" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                session.send(buildNetworkInfoJson())
            }
            "status" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                session.send(buildStatusJson())
            }
            "camera_config" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                val updated = Protocol.VideoConfig.fromJson(msg, config)
                config = updated
                onConfig(updated)
                session.send(buildStatusJson())
            }
            "camera_control" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                val update = Protocol.CameraControlUpdate.fromJson(msg)
                onCameraControl(update)
                session.send(buildStatusJson())
            }
            "request_keyframe" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                onRequestKeyframe()
            }
            "stream_start" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                onStreamStart()
                session.send(buildStatusJson())
            }
            "bt_h264_start" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                val peer = session.transport.btPeer
                if (peer != null) {
                    // Stop legacy JPEG fallback if active
                    if (btVideoPeers.isNotEmpty()) {
                        btVideoPeers.clear()
                        activeBtVideoConfig = null
                        onBtVideoChanged(null)
                    }
                    val cfg = BtH264Config(
                        width = (msg.optInt("width", 512).coerceIn(320, 854) and 15.inv()).coerceAtLeast(320),
                        height = (msg.optInt("height", 288).coerceIn(240, 480) and 15.inv()).coerceAtLeast(240),
                        fps = msg.optInt("fps", 15).coerceIn(8, 24),
                        bitrateKbps = msg.optInt("bitrateKbps", 450).coerceIn(200, 900)
                    )
                    btWriteCount.set(0); btWriteMsSum.set(0L); btDroppedFlag.set(false)
                    btH264Peers.add(peer)
                    activeBtH264Config = cfg
                    onBtH264Changed(cfg)
                    session.send(buildStatusJson().put("btH264", true))
                }
            }
            "bt_h264_stop" -> {
                if (!session.paired) return true
                val peer = session.transport.btPeer
                if (peer != null && btH264Peers.remove(peer) && btH264Peers.isEmpty()) {
                    activeBtH264Config = null
                    onBtH264Changed(null)
                }
                session.send(buildStatusJson().put("btH264", false))
            }
            "bt_video_start" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                val peer = session.transport.btPeer
                if (peer != null) {
                    val cfg = BtVideoConfig(
                        width = msg.optInt("width", 320).coerceIn(160, 640) and 1.inv(),
                        height = msg.optInt("height", 240).coerceIn(120, 480) and 1.inv(),
                        fps = msg.optInt("fps", 12).coerceIn(1, 20),
                        quality = msg.optInt("quality", 36).coerceIn(18, 80)
                    )
                    btVideoPeers.add(peer)
                    activeBtVideoConfig = cfg
                    onBtVideoChanged(cfg)
                    session.send(buildStatusJson().put("btVideo", true))
                }
            }
            "bt_video_stop" -> {
                if (!session.paired) return true
                val peer = session.transport.btPeer
                if (peer != null && btVideoPeers.remove(peer) && btVideoPeers.isEmpty()) {
                    activeBtVideoConfig = null
                    onBtVideoChanged(null)
                }
                session.send(buildStatusJson().put("btVideo", false))
            }
            "stream_stop" -> {
                if (!session.paired) {
                    session.send(JSONObject().put("type", "error").put("code", "not_paired").put("message", "Pair first"))
                    return true
                }
                onStreamStop()
                session.send(buildStatusJson())
            }
            "ping" -> {
                session.send(JSONObject().put("type", "pong").put("ts", msg.optLong("ts", 0L)))
            }
        }
        return true
    }

    private fun isVideoPeerAuthorized(remoteIp: String?): Boolean {
        val normalized = normalizeIp(remoteIp) ?: return false
        return activeControlSessions.any { session ->
            session.paired &&
                session.transport.kind == "tcp" &&
                session.transport.remoteIp == normalized
        }
    }

    private suspend fun videoLoop() {
        var server: ServerSocket? = null
        try {
            server = ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(Protocol.VIDEO_PORT))
            }
            videoServer = server
            while (currentCoroutineContext().isActive) {
                val client = try { server.accept() } catch (_: Exception) { break }
                val remoteIp = client.inetAddress?.hostAddress
                if (!isVideoPeerAuthorized(remoteIp)) {
                    Log.w("PhoneCam", "Rejected unauthorized video client from $remoteIp")
                    try { client.close() } catch (_: Exception) {}
                    continue
                }
                try {
                    client.tcpNoDelay = true
                    client.sendBufferSize = 512 * 1024
                } catch (_: Exception) {}
                val bos = BufferedOutputStream(client.getOutputStream(), 256 * 1024)
                val cachedCfg = lastCodecConfig
                synchronized(videoLock) {
                    try { videoSocket?.close() } catch (_: Exception) {}
                    videoSocket = client
                    videoOut = bos
                    if (cachedCfg != null) {
                        try {
                            Protocol.writeFrame(
                                bos, Protocol.FRAME_TYPE_CONFIG, true, 0L,
                                seq.getAndIncrement(), cachedCfg
                            )
                        } catch (_: Exception) {
                            try { client.close() } catch (_: Exception) {}
                            videoSocket = null
                            videoOut = null
                        }
                    }
                }
                onVideoClientConnected()
            }
        } catch (e: Exception) {
            Log.e("PhoneCam", "video server error", e)
        } finally {
            try { server?.close() } catch (_: Exception) {}
            if (videoServer === server) videoServer = null
        }
    }

    fun sendVideoFrame(data: ByteArray, keyframe: Boolean, ptsUs: Long, isConfig: Boolean) {
        if (isConfig) {
            lastCodecConfig = data.copyOf()
        }
        synchronized(videoLock) {
            val out = videoOut ?: return
            try {
                Protocol.writeFrame(
                    out,
                    if (isConfig) Protocol.FRAME_TYPE_CONFIG else Protocol.FRAME_TYPE_VIDEO,
                    keyframe,
                    ptsUs,
                    seq.getAndIncrement(),
                    data
                )
            } catch (_: Exception) {
                try { videoSocket?.close() } catch (_: Exception) {}
                videoSocket = null
                videoOut = null
            }
        }
    }

    companion object {
        private fun normalizeIp(ip: String?): String? {
            if (ip.isNullOrBlank()) return null
            return if (ip.startsWith("::ffff:", ignoreCase = true)) ip.substring(7) else ip
        }

        private fun classifyInterface(name: String): Pair<String, Int>? {
            val lower = name.lowercase()
            return when {
                lower.startsWith("rmnet") || lower.startsWith("ccmni") ||
                    lower.startsWith("pdp") || lower.startsWith("tun") ||
                    lower.startsWith("ppp") || lower.startsWith("veth") ||
                    lower.startsWith("docker") -> null
                lower.startsWith("rndis") || lower.startsWith("usb") ||
                    lower.startsWith("ncm") -> "usb_tether" to 120
                lower.startsWith("swlan") || lower.startsWith("ap") ||
                    lower.startsWith("softap") || lower == "wlan1" -> "hotspot" to 110
                lower.startsWith("wlan") || lower.startsWith("eth") ||
                    lower.startsWith("wifi") -> "wifi" to 100
                else -> "other" to 50
            }
        }

        fun getNetworkAddresses(): List<Protocol.NetworkAddress> {
            val result = mutableListOf<Protocol.NetworkAddress>()
            try {
                val ifaces = NetworkInterface.getNetworkInterfaces() ?: return emptyList()
                for (iface in ifaces) {
                    if (!iface.isUp || iface.isLoopback) continue
                    val cls = classifyInterface(iface.name) ?: continue
                    for (addr in iface.inetAddresses) {
                        if (addr is Inet4Address && !addr.isLoopbackAddress && !addr.isLinkLocalAddress) {
                            val ip = addr.hostAddress ?: continue
                            result.add(Protocol.NetworkAddress(ip, cls.first, iface.name, cls.second))
                        }
                    }
                }
            } catch (_: Exception) {
            }
            return result.sortedByDescending { it.priority }
        }

        fun getLocalIpAddress(): String? = getNetworkAddresses().firstOrNull()?.ip
    }
}
