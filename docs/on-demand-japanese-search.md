# On-demand Japanese search

Only `FastGoTo.Japanese.Kuromoji.dll` is language-selected. Lucene, J2N, their support DLLs, the mandatory Japanese notice, Chinese search resources, Node, OCR and other features remain in the normal package. Japanese matching, readings and result ordering are unchanged.

## Installation and language changes

Setup captures the initiating user's effective language before UAC. An existing explicit application language takes precedence through the bounded, non-sensitive locale hint. Missing, invalid, or `system` hints use that user's Windows UI language. The elevated account's profile is not used to choose the language. A legacy installation that has never written the hint uses Windows until its first normal startup publishes the current preference.

- A Japanese installation acquires the signed Japanese archive and stores it as an installation-owned seed. Other fresh installations omit it.
- The running application uses `%LOCALAPPDATA%/FastGoTo/SearchComponents/Japanese/<archive-sha256>`. Both installation modes use this user cache; runtime preparation never writes Program Files or requests elevation.
- Selecting Japanese prepares the component asynchronously before persisting or activating the language. The dialog supports cancellation and retry. Failure/cancellation retains the previous language and unrelated edits. Successful Core enablement is the completion point; a later cancellation cannot discard its retained package or report an already completed preparation as canceled.
- With Follow system selected, the next startup checks the effective Windows language before command discovery. If Japanese is required but unavailable, preparation offers retry/cancel; cancel exits without rewriting the saved setting or declaring startup healthy.
- A complete, authenticated version cache is reused across application versions that reference the same archive. Different content uses a different directory. No loaded dictionary is replaced in place.

`FastInstaller/JapaneseSearchLocale.cs` owns the six-byte advisory hint at `%LOCALAPPDATA%/FastGoTo/InstallPreferences/search-locale.txt`. It contains a canonical supported locale or `system`, carries no credentials, and grants no package or execution authority. Normal Host startup and successful language commits update it; isolated tests do not.

## Signed component and loading boundary

Schema 5 has an optional `japaneseSearch` descriptor with `version`, one `archive`, and exactly two `files`: the Kuromoji DLL and `THIRD-PARTY-NOTICES.txt`. The archive has the normal signed size, SHA-256, content-addressed asset and optional original asset version. Expanded entries have bounded sizes and provenance hashes. The notice remains in mandatory Core resources as well, because the shared Lucene dependencies remain installed.

The application uses its embedded release public key and the exact installed signed descriptor, rather than selecting the latest arbitrary component or accepting a configurable trust root. Preparation verifies the whole archive, exact ZIP membership/types/bounds, and the critical DLL. Retained no-follow directory/file handles prevent replacement during use; partial state is confined to fixed package-owned names. Readiness receipts are published after extraction/validation. Cancellation, corrupt downloads and corrupt regular receipts can be retried without clearing settings, authorization, usage or unrelated cache versions. Reparse points, aliases, hardlinks and unexpected files fail closed.

Core receives the fixed component path before launch, even if it does not exist yet. Host verifies and retains the package before enabling it. Broker grants read/execute only to the active exact Core AppContainer SID. The existing restricted process, inherited IPC channel and authorization rules remain unchanged. Core resolves only the expected Kuromoji assembly identity from that directory; other DLLs retain their existing source. Non-Japanese requests do not bind the optional assembly. A later language switch enables it in the same Core session.

The cache is writable by its owning normal user. It does not provide the same tamper resistance as an administrator-protected installation against that user or an administrator. Signature checks and retained objects protect the supported download/load transaction; they do not establish a hostile-same-user security boundary for the Host and its verification code.

This does not restore full expanded-file hashing during normal installation or startup. See the [archive performance contract](online-installation.md#archive-verification-performance-contract). RSA release integrity and Windows Authenticode publisher identity are separate records.

## Publisher and transition workflow

Use the existing `../fast-core/tests/host/test-package.bat -Mode Iterate/Deliver` workflow, managed D-drive workspace, reviewed Node ZIPs, closed-only obfuscation, signing identity and final gates. `new-install-feed.ps1` accepts `-JapaneseSearchMode Bundled|OnDemand` and the captured `-JapaneseSearchRoot`; keep this component separate from the six mandatory archives. Reuse the exact component ZIP and its signed original asset version when inputs match.

An old updater's exact mandatory Core inventory cannot consume an OnDemand target directly. Such a test delivery includes an ordered Bundled bridge and target. When needed, the workflow reserves consecutive unused versions and composes both from the same captured current product, Setup and Node bytes; it does not relabel old binaries. The bridge keeps Kuromoji mandatory and carries the new updater. Install/maintain the bridge with its supplied bootstrap, then use its installed updater for the genuinely newer OnDemand target. A verified compatible Bundled baseline can serve as the bridge. An already OnDemand-capable baseline takes the direct path instead; the handoff binds its signed version/manifest/signature and public source configuration. Preserve old signed feeds and acceptance evidence.

First-download readiness also requires the exact signed component object to be reachable at its original `assetVersion` through the tested instance's actual parameterized HTTPS asset sources. Offline packet inclusion or a successful seed/cache check does not establish this. Existing installations preserve their source configuration; an explicitly scoped test-source migration must retain the old public configuration and verify the supplied replacement. Uploading a new immutable candidate component object does not authorize modifying a prior object, publishing a new public application feed, or moving stable/latest.

Before signing/READY, verify both feed signatures, complete transport closure, exact component members, matching bootstrap, optional seed ownership, and read back the complete handoff. The acceptance prompt must distinguish the complete portable diagnostic runtime from the actual OnDemand installed target; a bundled diagnostic result does not prove component omission or download behavior.

Publisher source evidence uses inventory schema 1 with `archiveSchemaVersion` bound to the signed feed schema. `Get-ReleaseSourceFiles` keeps the optional DLL's logical `core/` hash in protection and native-dependency audit coverage, using the exact signed Japanese descriptor even when the mandatory file list omits it. Moving delivery to an optional archive must not remove those publisher checks or add a client expanded-file hash sweep.

Publisher source evidence uses inventory schema 1 with `archiveSchemaVersion` bound to the signed feed schema. `Get-ReleaseSourceFiles` keeps the optional DLL's logical `core/` hash in protection and native-dependency audit coverage, using the exact signed Japanese descriptor even when the mandatory file list omits it. Moving delivery to an optional archive must not remove those publisher checks or add a client expanded-file hash sweep.

Per-release target acceptance includes:

- Non-Japanese fresh installation omits the seed and Kuromoji base DLL; normal startup/search remains available.
- Japanese selection, Windows Follow system on next startup, and initiating-user locale across machine-install UAC use the correct component.
- Download failure, cancellation, retry and content-version cache reuse; locale is not committed before readiness.
- Standard-user operation for both installation modes, no runtime UAC/Program Files writes, and unchanged data/authorization/usage.
- Actual Japanese queries match the bundled baseline's tokens/order; no forced Core restart is needed for language activation.
- Genuine bridge-to-target update, seed/cache handling and health; RSA and Authenticode are reported separately.

Publisher/local results cannot prefill X1 PASS. Preserve old failures and write new target reports to a new directory.
