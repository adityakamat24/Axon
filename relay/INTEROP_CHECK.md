# JS ↔ C# Crypto Interop Checklist

This document maps every crypto parameter between the browser's WebCrypto API (phone JS)
and the C# implementation in `src/Axon.Core/RtcPairing.cs`.  A mismatch in any field
causes silent authentication failure — the blob is received but `Open()` returns null.

## 1. Input Material (IKM)

| | JS (phone) | C# (PC) |
|---|---|---|
| Source | `rawCode` — the pairing code as typed/scanned, uppercased and stripped of dashes (see NormalizeCode contract) | `NormalizeCode(rawCode)` → `Encoding.UTF8.GetBytes(canonical)` |
| Encoding | `new TextEncoder().encode(normalizedCode)` | `Encoding.UTF8.GetBytes(normalizedCode)` |
| Must match | Both uppercase, no dashes, UTF-8 bytes | Same |

**JS normalization** (must mirror `RtcPairing.NormalizeCode`):
```js
const canonical = rawCode.replace(/-/g, '').replace(/ /g, '').toUpperCase().trim();
const ikm = new TextEncoder().encode(canonical);
```

## 2. HKDF Salt

| | JS | C# |
|---|---|---|
| String | `"axon-rtc-v1"` | `"axon-rtc-v1"` |
| Encoding | `new TextEncoder().encode("axon-rtc-v1")` | `Encoding.UTF8.GetBytes("axon-rtc-v1")` |
| Usage | Same salt for BOTH signaling key AND auth token derivations | Same |

## 3. HKDF Info Strings

| Key | JS info | C# info |
|---|---|---|
| Signaling key | `new TextEncoder().encode("signaling-aes-key")` | `Encoding.UTF8.GetBytes("signaling-aes-key")` |
| Auth token | `new TextEncoder().encode("auth-token")` | `Encoding.UTF8.GetBytes("auth-token")` |

## 4. HKDF Output Length

| Key | JS length | C# length |
|---|---|---|
| Signaling key | `length: 256` (bits) in `deriveBits`, then take 32 bytes | `KeySize = 32` bytes passed to `HKDF.DeriveKey` |
| Auth token | `length: 256` bits → 32 bytes → base64url-encode | `KeySize = 32` bytes → `Convert.ToBase64String` + url-safe swap |

## 5. HKDF Hash Algorithm

| | JS | C# |
|---|---|---|
| Hash | `{ name: "HKDF", hash: "SHA-256", ... }` | `HashAlgorithmName.SHA256` |

## 6. AES-256-GCM Key Import

```js
const sigKey = await crypto.subtle.importKey(
  "raw", keyBytes,        // 32-byte Uint8Array from HKDF deriveBits
  { name: "AES-GCM" },   // algorithm
  false,                  // not extractable
  ["encrypt", "decrypt"]
);
```

C# equivalent: `new AesGcm(key, TagSize)` where `key` is the 32-byte HKDF output.

## 7. Seal Layout (AES-256-GCM)

```
[ 12 bytes: random nonce ][ N bytes: ciphertext ][ 16 bytes: GCM auth tag ]
```

| Field | JS | C# |
|---|---|---|
| Nonce size | 12 bytes (`crypto.getRandomValues(new Uint8Array(12))`) | `NonceSize = 12` |
| Tag size (tagLength) | 128 bits = 16 bytes (`tagLength: 128`) | `TagSize = 16` |
| Layout | nonce prepended, tag appended by SubtleCrypto (last 16 bytes of `encrypt` output) | `nonce[0..12] + ciphertext + tag[last 16]` |

**Important**: `SubtleCrypto.encrypt({ name:"AES-GCM", iv, tagLength:128 }, key, plain)` returns
`ciphertext‖tag` as one contiguous ArrayBuffer.  The JS seal function must **prepend the nonce**
and produce `nonce ‖ ciphertext ‖ tag` to match C#'s layout:

```js
// SEAL (JS)
async function seal(keyBytes, plaintext) {
  const key = await crypto.subtle.importKey("raw", keyBytes, {name:"AES-GCM"}, false, ["encrypt"]);
  const nonce = crypto.getRandomValues(new Uint8Array(12));
  // SubtleCrypto produces ciphertext‖tag (16-byte tag appended):
  const ctWithTag = new Uint8Array(await crypto.subtle.encrypt(
    { name:"AES-GCM", iv: nonce, tagLength: 128 }, key, plaintext));
  // Wire format: nonce ‖ ciphertext ‖ tag
  const result = new Uint8Array(12 + ctWithTag.byteLength);
  result.set(nonce, 0);
  result.set(ctWithTag, 12);
  return result;
}

// OPEN (JS)
async function open(keyBytes, sealed) {
  const key = await crypto.subtle.importKey("raw", keyBytes, {name:"AES-GCM"}, false, ["decrypt"]);
  const nonce = sealed.slice(0, 12);
  const ctWithTag = sealed.slice(12);   // ciphertext + 16-byte tag (SubtleCrypto expects this layout)
  try {
    return new Uint8Array(await crypto.subtle.decrypt(
      { name:"AES-GCM", iv: nonce, tagLength: 128 }, key, ctWithTag));
  } catch { return null; }
}
```

## 8. Wire Encoding

| Step | JS | C# |
|---|---|---|
| Seal bytes → wire | `btoa(String.fromCharCode(...sealedBytes))` (standard base64) | `Convert.ToBase64String(sealed_)` |
| Wire → unseal | `Uint8Array.from(atob(b64), c => c.charCodeAt(0))` | `Convert.FromBase64String(b64)` |
| Inner JSON | `JSON.stringify({kind, type, sdp})` or `{kind, candidate, sdpMid, sdpMLineIndex}` | `JsonSerializer.Serialize(new{kind,type,sdp})` (camelCase) |

## 9. Auth Token Encoding

| | JS | C# |
|---|---|---|
| Base64url | `btoa(String.fromCharCode(...bytes)).replace(/\+/g,'-').replace(/\//g,'_').replace(/=/g,'')` | `Convert.ToBase64String(bytes).Replace('+','-').Replace('/','_').TrimEnd('=')` |

## 10. codeHash (Relay Channel ID)

| | JS | C# |
|---|---|---|
| Input | `new TextEncoder().encode(normalizedCode)` | `Encoding.UTF8.GetBytes(NormalizeCode(code))` |
| Hash | `crypto.subtle.digest("SHA-256", input)` | `SHA256.HashData(input)` |
| Encoding | `Array.from(new Uint8Array(hash)).map(b=>b.toString(16).padStart(2,'0')).join('')` | `Convert.ToHexString(hash).ToLowerInvariant()` |

## 11. ICE Message Fields

The JS `RTCIceCandidate` event exposes `.candidate`, `.sdpMid`, `.sdpMLineIndex`.
The inner JSON must be:
```json
{ "kind": "ice", "candidate": "...", "sdpMid": "0", "sdpMLineIndex": 0 }
```
C# parses `sdpMLineIndex` as `ushort`.  JS should send it as a number (not a string).

## Summary Checklist for Human Verifier

- [ ] JS `normalizedCode` == C# `NormalizeCode(code)` (uppercase, no dashes/spaces, trimmed, UTF-8)
- [ ] HKDF salt bytes == UTF-8(`"axon-rtc-v1"`) in both
- [ ] Signaling key info bytes == UTF-8(`"signaling-aes-key"`) in both
- [ ] Auth token info bytes == UTF-8(`"auth-token"`) in both
- [ ] HKDF output == 32 bytes (256 bits) in both
- [ ] HKDF hash == SHA-256 in both
- [ ] Nonce == 12 random bytes prepended to ciphertext in both
- [ ] Tag == 16 bytes (128-bit GCM) appended to ciphertext in both
- [ ] Wire base64 == standard (not url-safe) in both
- [ ] Auth token base64url has `+→-`, `/→_`, no padding in both
- [ ] `sdpMLineIndex` is a JSON number, not a string
