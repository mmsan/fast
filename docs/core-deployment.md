# Core startup by build configuration

- `Debug` stages the reviewed Core package under `%LOCALAPPDATA%\FastGoTo\Core`. Normal Debug startup selects this workspace directly. Isolated Broker tests can supply their own staging directory. Only Visual Studio Debug builds emit fast.debug-ready, consumed with fresh manual hotkey intent for local publication.
- `Release` defines `RELEASE` in the host and runs `<application directory>\core\FastGoToCore.exe` directly. It emits fast.release-ready for the formal obfuscation and staged integration publisher. No installation-path heuristic is used.
- Both paths share manifest validation and the same AppContainer, desktop, Job, child-process and IPC restrictions. Unsafe directories fail closed; there is no unrestricted or automatic staging fallback in Release.

The normal Host retains the shared database lease even when another identity can write to an AppData ancestor. It checks the opened path and lock file. Debug Core staging pins the local profile directory chain and validates the protected Core directory before copying. Core session state and the exclusive staging lock use the protected sibling CoreRuntimeState directory. The database stays at its existing location. Release validates and loads its installed Core binaries in place.

## Bounded startup diagnostics

Normal Host logs are always written to `%LOCALAPPDATA%\FastGoTo\Logs`, including portable copies. A portable application's writable command directory does not select its log directory. `STARTUP-TIMING` includes the per-process `runId` (32 lowercase hexadecimal characters), fixed `phase`, `status`, `code` and `pathSource`, plus nonnegative `elapsedMs` and `sinceStartMs`. The identifier only correlates diagnostics and carries no session authority. Select one startup's records by this identifier and its actual process start time; do not attribute historical log entries to a new run.

`core-runtime-root` reports `CORE_DEPLOYMENT_OWNED`, `CORE_DIRECTORY_MISSING`, `CORE_DIRECTORY_REPARSE` or `CORE_DIRECTORY_ACL_REJECTED` for their concrete rejection branches. `pathSource` distinguishes the requested root, an ancestor directory, a volume root, a Core file/directory or the development user staging root; it never contains the path or an ACL principal. `ancestorDepth` is zero for the requested directory, increases toward the volume root, and is -1 when unavailable. `principalType` is a fixed category, `rightsMask` contains only the security check's intersected dangerous rights (not the complete ACE), and `inherited` is 0 or 1. Other failures retain `STARTUP_PHASE_FAILED` and the bounded exception type. `core-configure` failures stop owned Core resources and leave a Host recovery window open with the reason, repair guidance and diagnostic code. The search window and normal services start only after Core is ready. These records do not assert Core readiness, configuration readiness or successful search.

Build with `./build.ps1 -Configuration Release -Restore` (Visual Studio: `fast-open.sln`, `Release`, `x64`). This builds the open binaries, not an installer or a complete closed package. Supply the reviewed closed package and native dependencies separately. Use the same configuration and recorded toolchain when comparing published hashes.

## Installer requirements

The installer must provision the dedicated `core` tree and all its files with read/execute access for the exact AppContainer SID derived from `FastGoTo.Core`, never ALL APPLICATION PACKAGES. The tree and its ancestors must pass `SecureAssets.ValidateRoot`; ordinary users must not receive broad write access. Installers running as administrator own updates, not the sandbox. Stop the application before replacing the package.

Runtime reuses existing exact-SID grants without writing their ACLs, and preserves those grants on shutdown. Grants created by the current Broker are tracked and revoked on shutdown. Temporary OCR/runtime files still use the separately validated writable scratch directory; do not grant Core write access to installed binaries. Ensure the chosen scratch parent is writable by the host and passes validation; a read-only installation cannot serve as a writable fallback.

Release must be accepted under a normal non-administrator account after installing: confirm the Core image path is the installed `core` path, startup succeeds without ACL writes, shutdown preserves installer grants, and the Windows isolation checks still pass. These runtime checks have not been performed as part of the configuration edit.
