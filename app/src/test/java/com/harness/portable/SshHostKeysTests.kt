package com.harness.portable

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SshHostKeysTests {
    @Test
    fun fingerprintMatchesOpenSshSha256Format() {
        val key = byteArrayOf(1, 2, 3, 4)
        assertEquals("SHA256:n2SnR+G5fxMfq7a0Rylsm28CAeefs8U1bmx36JtqgGo", SshHostKeys.fingerprint(key))
        assertEquals("SHA256:n2SnR+G5fxMfq7a0Rylsm28CAeefs8U1bmx36JtqgGo", SshHostKeys.fingerprintFromBase64("AQIDBA=="))
        assertNull(SshHostKeys.fingerprintFromBase64("   "))
        assertNull(SshHostKeys.fingerprintFromBase64("not-valid-base64!"))
    }

    @Test
    fun aliasFormatsStandardAndCustomPorts() {
        assertEquals("nuc.ts.net", SshHostKeys.alias("nuc.ts.net", 22))
        assertEquals("[nuc.ts.net]:4322", SshHostKeys.alias("nuc.ts.net", 4322))
    }

    @Test
    fun isHostUsedByAnyMatchesHostCaseInsensitivelyAndPortExactly() {
        val profiles = listOf(
            TunnelProfile(id = "a", name = "A", sshHost = "Nuc.TS.Net", sshPort = 4322, user = "u")
        )
        assertTrue(SshHostKeys.isHostUsedByAny("nuc.ts.net", 4322, profiles))
        assertFalse(SshHostKeys.isHostUsedByAny("nuc.ts.net", 22, profiles))
        assertFalse(SshHostKeys.isHostUsedByAny("other.ts.net", 4322, profiles))
    }

    @Test
    fun resetPromptIncludesBothFingerprintsOnMismatch() {
        val mismatch = HostKeyMismatch(
            host = "nuc.ts.net",
            port = 4322,
            hostKeyAlias = "[nuc.ts.net]:4322",
            expectedType = "ssh-ed25519",
            expectedFingerprint = "SHA256:old",
            presentedType = "ssh-ed25519",
            presentedFingerprint = "SHA256:new"
        )
        val prompt = SshHostKeys.formatResetPrompt("NUC", "nuc.ts.net", 4322, mismatch)
        assertTrue(prompt.contains("nuc.ts.net:4322"))
        assertTrue(prompt.contains("SHA256:old"))
        assertTrue(prompt.contains("SHA256:new"))
    }
}
