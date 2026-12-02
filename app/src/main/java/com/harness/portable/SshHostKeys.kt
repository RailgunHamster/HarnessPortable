package com.harness.portable

import java.security.MessageDigest

data class HostKeyMismatch(
    val host: String,
    val port: Int,
    val hostKeyAlias: String,
    val expectedType: String?,
    val expectedFingerprint: String?,
    val presentedType: String,
    val presentedFingerprint: String
)

internal object SshHostKeys {
    private const val BASE64_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"

    fun alias(host: String, port: Int): String = if (port == 22) host else "[$host]:$port"

    fun fingerprint(rawKey: ByteArray): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(rawKey)
        return "SHA256:" + encodeBase64NoPadding(digest)
    }

    fun fingerprintFromBase64(keyBase64: String?): String? {
        if (keyBase64.isNullOrBlank()) return null
        val bytes = decodeBase64(keyBase64) ?: return null
        return fingerprint(bytes)
    }

    fun formatMismatchDetails(mismatch: HostKeyMismatch): String =
        "主机：${mismatch.host}:${mismatch.port}\n" +
            "已记录指纹（${mismatch.expectedType ?: "未知"}）：${mismatch.expectedFingerprint ?: "无法解析"}\n" +
            "当前新指纹（${mismatch.presentedType}）：${mismatch.presentedFingerprint}"

    fun formatResetPrompt(displayName: String, host: String, port: Int, mismatch: HostKeyMismatch?): String {
        if (mismatch != null) {
            return "确认清除旧的主机密钥并重新信任当前服务器？\n\n" +
                formatMismatchDetails(mismatch) +
                "\n\n仅在确认服务器已重装或手动更换过 SSH 密钥，且已核对上方新指纹后继续。"
        }
        return "清除“$displayName”（$host:$port）已保存的 SSH 主机密钥？\n\n" +
            "下次连接时将自动记录服务器当前提供的主机密钥。若有其他连接共用同一主机和端口，也会一同清除。"
    }

    fun isHostUsedByAny(host: String, port: Int, profiles: List<TunnelProfile>): Boolean {
        val normalized = host.trim()
        if (normalized.isEmpty()) return false
        return profiles.any { it.sshHost.trim().equals(normalized, ignoreCase = true) && it.sshPort == port }
    }

    private fun encodeBase64NoPadding(input: ByteArray): String {
        if (input.isEmpty()) return ""
        val out = StringBuilder((input.size * 4 + 2) / 3)
        var i = 0
        while (i < input.size) {
            val b0 = input[i++].toInt() and 0xff
            val hasB1 = i < input.size
            val b1 = if (hasB1) input[i++].toInt() and 0xff else 0
            val hasB2 = i < input.size
            val b2 = if (hasB2) input[i++].toInt() and 0xff else 0

            out.append(BASE64_ALPHABET[b0 ushr 2])
            out.append(BASE64_ALPHABET[((b0 and 0x03) shl 4) or (b1 ushr 4)])
            if (hasB1) out.append(BASE64_ALPHABET[((b1 and 0x0f) shl 2) or (b2 ushr 6)])
            if (hasB2) out.append(BASE64_ALPHABET[b2 and 0x3f])
        }
        return out.toString()
    }

    private fun decodeBase64(input: String): ByteArray? {
        val clean = buildString(input.length) {
            for (ch in input) {
                if (!ch.isWhitespace()) append(ch)
            }
        }
        if (clean.isEmpty() || clean.length % 4 == 1) return null
        val out = ByteArray((clean.length * 3) / 4)
        var outIndex = 0
        var i = 0
        while (i < clean.length) {
            val c0 = decodeChar(clean[i++])
            val c1 = if (i < clean.length) decodeChar(clean[i++]) else -2
            val c2Char = if (i < clean.length) clean[i++] else '='
            val c3Char = if (i < clean.length) clean[i++] else '='
            if (c0 < 0 || c1 < 0) return null
            val c2 = if (c2Char == '=') -1 else decodeChar(c2Char)
            val c3 = if (c3Char == '=') -1 else decodeChar(c3Char)
            if (c2 == -2 || c3 == -2) return null
            if (c2 == -1 && c3 != -1) return null
            if (c2Char == '=' && i < clean.length) return null
            if (c3Char == '=' && i < clean.length) return null

            out[outIndex++] = ((c0 shl 2) or (c1 ushr 4)).toByte()
            if (c2 >= 0) out[outIndex++] = (((c1 and 0x0f) shl 4) or (c2 ushr 2)).toByte()
            if (c3 >= 0) out[outIndex++] = (((c2 and 0x03) shl 6) or c3).toByte()
        }
        return out.copyOf(outIndex)
    }

    private fun decodeChar(ch: Char): Int = when (ch) {
        in 'A'..'Z' -> ch - 'A'
        in 'a'..'z' -> ch - 'a' + 26
        in '0'..'9' -> ch - '0' + 52
        '+' -> 62
        '/' -> 63
        else -> -2
    }
}
