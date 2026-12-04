# Manual local content encryption

This feature encrypts selected private text on explicit request. It does not automatically encrypt notes. The settings form contains one password input. Its disclosure is: "原密码不作持久保存, 本机保存受保护的加密凭据".

## Portable derivation, format 1

1. Reject blank passwords and invalid Unicode. Normalize the password to Unicode NFC; preserve case and leading/trailing spaces. Encode as strict UTF-8 without a BOM, limited to 4096 bytes after normalization.
2. PBKDF2-HMAC-SHA256, 600000 iterations, salt equal to the ASCII bytes of `FastGoTo.LocalContent.v1`, output 32 bytes. The salt is public and fixed: no machine, user, TPM, DPAPI or installation input participates. This deliberate portability choice means equal passwords derive equal keys across users; choose a strong password.
3. Open Host `LocalContentEncryption.DeriveKey` uses .NET Framework `Rfc2898DeriveBytes` with the byte-array/SHA256 overload and these exact parameters; derivation does not call Core or depend on Windows identity. Host stores only `FGC1:` followed by canonical Base64 of the key in the unchanged protected credential vault, scoped to canonical feature UUID `194e5d26-c8d7-4241-a503-bd7ccf25712e` (source Base62 ID `0lkcTRxCaLdhg1Bq4H4hyA`), field `contentPassword`. This string is an internal storage representation, not a UI field. Local machine protection wraps the stored key without changing it. The old native export and bounded IPC action remain only for older Host compatibility, not as a fallback for new Host derivation.
4. Host transforms configuration input before credential encryption. Normal config and credential-manager edits share this path. Backup restore validates and restores derived keys verbatim; it does not derive a second time. Generic script credential operations cannot read or overwrite this reserved field. The internal execution-secret path supplies the key to the encryption runtime.

The original password is transient input, never a newly persisted config value, vault value, history value or log field. Managed JavaScript/.NET strings cannot promise immediate physical memory erasure; mutable password/key buffers are cleared when no longer needed. Previously stored legacy test credentials are not automatically deleted.

## Authenticated ciphertext

AES-256-GCM uses a freshly generated cryptographically random 12-byte IV for every encryption, and a full 16-byte authentication tag. The key is fixed for a given password; the IV is not. There is no deterministic-ciphertext mode. Random IV collision probability is negligible rather than mathematically zero; a key must not be used for 2^32 or more encryptions across all devices.

The binary payload is `0x01 || IV[12] || ciphertext[N] || tag[16]`. AAD is the ASCII bytes of `FastGoTo.LocalContent.v1` followed by byte `0x01`. The textual representation is `***` followed by one standard, canonical padded Base64 encoding of this complete binary payload. Format 1 permanently identifies these exact derivation and encryption parameters. Unsupported versions, malformed Base64, truncation, wrong keys and failed authentication are rejected. No plaintext is returned before authentication completes.

For N UTF-8 plaintext bytes, binary size is N+29 bytes, and text size including `***` is `3 + 4*ceil((N+29)/3)` characters. Characters are not UTF-8 bytes:

| Example | Unicode characters | UTF-8 bytes | New text length | Previous fixed-IV CBC/HMAC | Earlier salted GCM |
|---|---:|---:|---:|---:|---:|
| `secret` | 6 | 6 | 51 | 47 | 83 |
| `私密笔记` | 4 | 12 | 59 | 47 | 91 |
| 100 ASCII `a` | 100 | 100 | 175 | 175 | 207 |
| 1000 `密` | 1000 | 3000 | 4043 | 4039 | 4075 |

The retained file helpers gzip file bytes before applying the same binary envelope. They do not activate automatic note encryption. File decryption authenticates before writing a destination; asynchronous encryption stages ciphertext and atomically replaces its target after completion.

## Recovery and replacement

On another computer, set the same password using a compatible format-1 implementation, then decrypt the copied ciphertext. The ciphertext and these public format rules are sufficient when the password is known; no source-device secret is needed. A protected credential backup is another recovery path and requires that backup's own recovery material.

Changing the configured password does not convert existing ciphertext. Old content still needs its original password and format rules, or its original derived key. If both password and usable key/recovery materials are lost, recovery is not promised. Existing unpublished CBC/HMAC and FGKDF001 test formats are unsupported; their ciphertext and old stored credentials are left untouched, with no automatic migration. The temporary AES-128-CBC migration endpoint and runtime helper were retired after the owner confirmed migration was complete. Legacy key files and migration sources remain in the desktop migration archive for offline recovery; the active application does not load them. Existing ciphertext backups are unchanged.

## Plaintext exposure

Explicit one-key processing of selected ciphertext may decrypt it for a memory-only preview through `f.info(plaintext, true, '__temp')`. The Host reuses the OCR code-frame renderer with an inert placeholder, then inserts the literal plaintext in memory and binds its existing copy link locally, bypassing result caches, logs and the database-backed `copyUi(string)` helper. Ordinary Markdown code frames and copyUi retain their original database-backed copy-payload lookup for compatibility. Only __temp decrypted previews bypass this persistence path; historical database records are unchanged. The current visible session keeps its preview and copy action regardless of elapsed time. Only the next window wake checks whether the preview is at least ten seconds old and clears it; hiding alone does not clear it. Replacing the preview or closing the window also clears its owned references. Runtime sends this tag only to a connected Host advertising support, without offline queues or retries; an older Host retains the ordinary ciphertext commands without receiving preview plaintext. Command results retain ciphertext only.

Clipboard output is intentional and may be retained by Windows or third-party clipboard history; pasting into an editor may be saved by that editor. Preview expiry does not clear the clipboard. This feature does not silently clear user clipboard history or delete previous temporary/test records.

## Compatibility validation

Frozen recovery answers are maintained by the private test workspace. Explicit final Release acceptance checks the staged Host before promotion. Node payload construction requires the private compatibility checker and checks the staged runtime before archiving. Ordinary product compilation and npm lifecycle hooks do not run these suites. Existing recovery formats and parameters remain unchanged.
