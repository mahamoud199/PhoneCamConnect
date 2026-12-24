package com.phonecam.connect.data

import android.content.Context
import androidx.datastore.preferences.core.*
import androidx.datastore.preferences.preferencesDataStore
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

private val Context.dataStore by preferencesDataStore("phonecam_settings")

data class TrustedPc(
    val clientId: String,
    val clientName: String,
    val token: String,
    val lastSeenMs: Long
)

class SettingsRepository(private val context: Context) {
    private val presetKey = stringPreferencesKey("preset")
    private val cameraKey = stringPreferencesKey("camera")
    private val legacyTokenKey = stringPreferencesKey("pairing_token")
    private val trustedPcsKey = stringPreferencesKey("trusted_pcs_json")
    private val deviceIdKey = stringPreferencesKey("device_id")
    private val keepScreenOnKey = booleanPreferencesKey("keep_screen_on")
    private val dimScreenKey = booleanPreferencesKey("dim_screen_streaming")
    private val rotationLockKey = stringPreferencesKey("rotation_lock")

    val preset: Flow<String> = context.dataStore.data.map { it[presetKey] ?: "STANDARD" }
    val camera: Flow<String> = context.dataStore.data.map { it[cameraKey] ?: "back" }
    val keepScreenOn: Flow<Boolean> = context.dataStore.data.map { it[keepScreenOnKey] ?: true }
    val dimScreenWhileStreaming: Flow<Boolean> = context.dataStore.data.map { it[dimScreenKey] ?: false }
    val rotationLock: Flow<String> = context.dataStore.data.map { it[rotationLockKey] ?: "auto" }

    val trustedPcs: Flow<List<TrustedPc>> = context.dataStore.data.map { prefs ->
        val list = parseTrustedPcs(prefs[trustedPcsKey]).toMutableList()
        val legacy = prefs[legacyTokenKey]
        if (!legacy.isNullOrEmpty() && list.none { it.token == legacy }) {
            list.add(TrustedPc("legacy-pc", "Paired PC (legacy)", legacy, 0L))
        }
        list
    }

    suspend fun setPreset(v: String) = context.dataStore.edit { it[presetKey] = v }
    suspend fun setCamera(v: String) = context.dataStore.edit { it[cameraKey] = v }
    suspend fun setKeepScreenOn(v: Boolean) = context.dataStore.edit { it[keepScreenOnKey] = v }
    suspend fun setDimScreenWhileStreaming(v: Boolean) = context.dataStore.edit { it[dimScreenKey] = v }
    suspend fun setRotationLock(v: String) = context.dataStore.edit { it[rotationLockKey] = v }

    suspend fun saveTrustedPc(clientId: String, clientName: String, token: String) {
        context.dataStore.edit { prefs ->
            val current = parseTrustedPcs(prefs[trustedPcsKey])
                .filterNot { it.clientId == clientId }
                .toMutableList()
            current.add(0, TrustedPc(clientId, clientName, token, System.currentTimeMillis()))
            prefs[trustedPcsKey] = serializeTrustedPcs(current)
            prefs.remove(legacyTokenKey)
        }
    }

    suspend fun touchTrustedPc(clientId: String, clientName: String) {
        context.dataStore.edit { prefs ->
            val current = parseTrustedPcs(prefs[trustedPcsKey]).map {
                if (it.clientId == clientId) it.copy(clientName = clientName, lastSeenMs = System.currentTimeMillis())
                else it
            }
            prefs[trustedPcsKey] = serializeTrustedPcs(current)
        }
    }

    suspend fun removeTrustedPc(clientId: String) {
        context.dataStore.edit { prefs ->
            if (clientId == "legacy-pc") {
                prefs.remove(legacyTokenKey)
            }
            val remaining = parseTrustedPcs(prefs[trustedPcsKey]).filterNot { it.clientId == clientId }
            prefs[trustedPcsKey] = serializeTrustedPcs(remaining)
        }
    }

    suspend fun clearAllTrustedPcs() {
        context.dataStore.edit { prefs ->
            prefs.remove(legacyTokenKey)
            prefs.remove(trustedPcsKey)
        }
    }

    suspend fun deviceId(): String {
        var id: String? = null
        context.dataStore.edit { prefs ->
            id = prefs[deviceIdKey] ?: UUID.randomUUID().toString().also { prefs[deviceIdKey] = it }
        }
        return id!!
    }

    companion object {
        private fun parseTrustedPcs(json: String?): List<TrustedPc> {
            if (json.isNullOrBlank()) return emptyList()
            return try {
                val arr = JSONArray(json)
                buildList {
                    for (i in 0 until arr.length()) {
                        val o = arr.optJSONObject(i) ?: continue
                        val id = o.optString("clientId")
                        val token = o.optString("token")
                        if (id.isNotBlank() && token.isNotBlank()) {
                            add(
                                TrustedPc(
                                    clientId = id,
                                    clientName = o.optString("clientName", id),
                                    token = token,
                                    lastSeenMs = o.optLong("lastSeenMs", 0L)
                                )
                            )
                        }
                    }
                }
            } catch (_: Exception) {
                emptyList()
            }
        }

        private fun serializeTrustedPcs(list: List<TrustedPc>): String {
            val arr = JSONArray()
            for (pc in list) {
                arr.put(
                    JSONObject()
                        .put("clientId", pc.clientId)
                        .put("clientName", pc.clientName)
                        .put("token", pc.token)
                        .put("lastSeenMs", pc.lastSeenMs)
                )
            }
            return arr.toString()
        }
    }
}
