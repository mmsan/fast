# Installation scope security review

Status: design review, not an accepted per-user release. X1 v1.0.1 remains FAIL;
its signed files installed successfully, but Node initialization failed. The
existing reports and preflight evidence must not be rewritten. X1 currently
retains user v1.0.3 after the failed v1.0.4 update and machine v1.0.4. The next
signed target must be newer than both; do not clear failed-version state to retry
user v1.0.4. New-candidate acceptance remains pending.

## Threat model

| Principal | All-machine installation | Current-user installation |
| --- | --- | --- |
| Other ordinary local users | Cannot modify protected application files. | Must not have write, delete-child, ACL or ownership rights on the application tree or necessary ancestors. |
| Core AppContainer and other low-integrity processes | Core retains its exact read/execute asset grants, separate writable scratch, restricted desktop, job and authenticated bounded IPC. | The same restrictions remain required. A writable grant to the owning user does not grant the AppContainer write access. Integrity labels must prevent low-integrity writes. |
| Another medium-integrity process belonging to the installing user | Cannot replace the administrator-owned installation without elevation. User data is still in that user's trust domain. | Can replace the application, verifier and embedded public key. This mode cannot provide administrator-protected anti-tamper guarantees against that user. Signature checks protect the operation of an authentic verifier, not the verifier against its owner. |
| Administrator or SYSTEM | Outside the application filesystem protection boundary. | Outside the application filesystem protection boundary. |

RSA release signatures and SHA-256 inventories establish publisher provenance
when checked by the authentic embedded-key verifier. They are not Windows
Authenticode. This publisher currently has no Authenticode certificate configured.
No public key from a downloaded manifest, source URL configuration or user setting
may replace the compiled trust root. Verified download/archive bytes do not prove
that every installed file remains unchanged later.

Windows treats unlabeled filesystem objects as medium integrity and normally
prevents low-integrity write-up. DACL permission checks alone do not establish
that property; explicit low labels and missing no-write-up protection require
review. See [Microsoft MIC documentation](https://learn.microsoft.com/en-us/windows/win32/secauthz/mandatory-integrity-control).

## Assumptions found before implementation

- `FastInstaller/InstallerEngine.cs`: installation, retained-backup recovery,
  rollback, completion and uninstall require an elevated token. Parent checks
  admit only SYSTEM, Administrators and TrustedInstaller owners/writers. This
  machine policy must remain the default and retain the v1.0.1 ancestor-only
  CreateDirectories exception. Target and necessary-parent mutation remains
  forbidden.
- `FastInstaller/UpdateManager.cs`: the parent requests `runas`; both worker
  stages require elevation, copy an administrator-owned executable beside the
  installation, and inspect static paths with no user owner permitted. User
  mode needs an explicit normal-token worker path, not an elevation fallback.
- `FastInstaller/ScriptPackageAssociation.cs` and installer registration use
  HKLM and the common Start Menu. User registrations require distinct HKCU
  ownership and shortcut names; uninstall must remove only its own scope.
- `FastBroker/SecureAssets.cs` already permits the current user SID as a writer
  while rejecting other writers and reparse components. This is an existing
  sandbox boundary, not evidence of administrator protection.
- `FastBroker/CoreDeployment.cs` checks the embedded asset allowlist and size,
  then leases the Core executable. It does not authenticate every DLL/resource
  byte against the signed release. Normal startup retains the installed root
  and its ancestors with scope policy and physical-identity checks, alongside
  these existing Core checks. Installation/update authenticates the complete
  signed inventory and archive bytes; explicit acceptance and data cleanup can
  still verify every installed file.
- `FastBroker/CoreSandbox.cs` creates a capability-free AppContainer, restricted
  child policy, private desktop/handles, bounded job, fixed working directory
  and explicit environment with System32 PATH. These controls must remain.
  Native loads must not gain current-directory, PATH or unreviewed environment
  search paths. [Microsoft DLL search policy](https://learn.microsoft.com/en-us/windows/win32/api/libloaderapi/nf-libloaderapi-setdefaultdlldirectories)
  describes process-local search restrictions.
- `fast/common/AppUpdates.cs` authenticates the updater inventory/bytes but
  currently does not authenticate the whole installed static package at ordinary
  startup. Its state directory and health/parent checks must agree with the
  install scope and verified root.
- `fast/App.xaml.cs` currently uses common per-user FastGoTo data and a named
  single-instance mutex. Mode selection must not create fresh licensing state,
  duplicate vaults or parallel writers. Existing portable/test deployments must
  not be overwritten or adopted as an installed tree.

## Intended scope contract

New current-user installations use `%USERPROFILE%/FastGoTo`. Setup pins and checks the profile using the current user's normal token. Known idle workspaces owned by the user can be reprotected in place or retained under a backup name and replaced at their original path. Update check state is retained in place only when the file is protected and its parent grants no outside identity the right to replace it. Live locks, saved update plans and pending promotion journals inhibit workspace replacement. Existing `%LOCALAPPDATA%/Programs/FastGoTo` and historical `<system-volume>/.fastgoto-install-<user-id>/FastGoTo` installations retain strict in-place handling. The historical `<user-id>` is the lowercase hex of the first 16 SHA-256 bytes of the UTF-8 account SID. Setup rejects conflicting locations. The current user can write this tree, so it does not protect the verifier from another medium-integrity process owned by that user. Machine
files remain `%ProgramFiles%/FastGoTo`. An explicit choice determines scope.
The application is separate from existing `%LOCALAPPDATA%/FastGoTo` data, logs,
cache and scratch. Changing scope or reinstalling must preserve the same legal
license/vault/data recovery mechanisms and must not reset usage.

Each scope owns only its installation, registration, shortcuts and update
transactions. The installer must reject an unmanaged existing target. It must
not silently overwrite or switch to the other scope, request elevation for user
mode, or register user-mode files in HKLM, machine PATH or system services.
Conflict/single-instance behavior must be explicit before either mode is called
supported. Data coexistence is not permission to run two owners of one database.

Staging, promotion and rollback must retain signed original/target identities,
exclusive transaction leases, exact process IDs and creation times, and the
retained-backup journal. Crashes before/after either rename must have a documented
recovery path. File rollback never restores old authorization or database state.
For a profile installation, the updater stores its worker copy and promotion
journal in the protected `%USERPROFILE%/.fastgoto-updates` directory. A validated
legacy sibling journal remains readable for recovery, but new writes use the
protected directory. The profile path is held during installation and updates.

## Acceptance gates

There is no pure-standard-user acceptance evidence yet. X1's measured Medium
token belongs to an Administrators-group account and is not that acceptance.
The current environment also has global developer runtimes. A clean standard
user/VM with no admin credentials and no VS/SDK/global Node/Python is required.

Do not mark the handoff READY until its actual candidate bytes, all public
handoff hashes, embedded-key RSA signature and anonymous version-pinned HTTPS
sources agree. READY means available for acceptance, not accepted. Real installed
Core/native/Free LicenseSession, Node hello/upper, settings restart, cancellation,
failure, distinct signed-version update/rollback, uninstall/reinstall recovery
and permission tests must retain their measured PASS/FAIL/BLOCKED states.
GitHub latest and Tencent stable must remain unchanged in this task.

## Implemented controls awaiting final-package acceptance

`InstallationScope` is shared by the installer, updater and Broker. Machine
effects retain their elevated-token and strict owner/writer rules. User effects
require the owning non-elevated Medium token and the exact fixed root; they add
only that user's SID to trusted owners/writers. Neither mode repairs existing
ACLs. New directories receive their scope's protected DACL. Explicit low or
unprotected integrity labels fail user checks.

Normal installed startup uses `InstalledPackageLease.LockRoot` to retain the
root and ancestor directory handles through Core shutdown. It checks physical
root/ancestor identity, reparse components, trusted ownership and ACLs, plus
mandatory integrity labels for user scope. It does not hash every installed
file, compare the exact installed tree or retain every static file at each Host
start. Existing `CoreDeployment`/`CoreSandbox` root, allowlist, executable-lease,
native-loading and sandbox/IPC checks remain required. Root handles prevent
directory replacement; they do not establish unchanged descendant bytes.

Installation/update verifies the signed manifest and each complete archive from
a locked handle, then checks exact entry paths, ownership, types and sizes without
hashing every expanded member again. Missing archive objects are fetched rather
than reconstructed from unverified installed members. Raw objects retain their
individual hashes. Rollback and opt-in user-data cleanup retain complete path,
type, size, ownership, ACL and reparse checks, with content hashes only for the
Host and updater maintenance entrypoints; they do not scan every expanded file's
hash. `InstalledPackageLease.Acquire` also retains the corresponding file handles
during cleanup. This distinction does not grant new trusted principals or change ACLs.
Same-user Medium replacement remains outside the user-mode guarantee. Runtime
data and Core scratch remain outside the static tree.

Scope-owned HKCU/HKLM registrations and distinct shortcuts can coexist. The
existing instance IPC verifies the executable root; a separate exclusive user
data lease prevents simultaneous installed or portable owners across sessions. Automatic
startup repair preserves another installation's existing entry. Switching
installation roots does not create new license, usage, vault or data stores.

Every installer mutation, including recovery, rollback and uninstall, uses the
same exclusive installation lease. The updater separates scope state directories
and user/machine worker tokens; user mode never requests UAC or reboot deletion.
The candidate Host starts suspended in an unnamed kill-on-close job, with job
membership assigned atomically at process creation and no breakaway grant. Its
descendants remain owned by that transaction if the updater crashes. Only the
exact authenticated candidate promoted from the verified signed payload, with
Core/catalog initialization and authenticated Node handshake/current-generation
configuration readiness, may acknowledge health within the existing 90-second
bound. A running process or pending configuration is not healthy. The completed
journal and authenticated health record let the parent commit and release that
job without termination. The candidate's Core still uses its own stricter sandbox
job and authenticated IPC. These new readiness gates await candidate acceptance.
Only the exact remembered bundled Node is retired for a package replacement;
custom services and ordinary Host-only restart semantics remain unchanged.

Uninstall preserves user data unless the normal initiating user selects cleanup.
The signed Host resets ordinary settings through the existing protected write
and licensing configuration-change transaction, retaining authorization, usage,
vault custody and content recovery. Fixed default data files are preflighted and
deleted by retained handles; the mixed database, script configuration/history,
projects, backups, publisher material and unknown children remain. Other scopes
or identified FastGoTo data writers block cleanup. Machine removal elevates only
the protected installed setup, then uses a protected sibling copy; user-data
cleanup never runs under a credentialed administrator's identity. Real installed
uninstall, UAC cancellation and reinstall behavior still require acceptance.

The publisher stamps the neutral starter identity before signing. Startup only
repairs the known unchanged legacy factory package, preserving user edits and
all script authorization requirements. Node initialization reports fixed bounded
stage/error codes; excluded unconfigured Python is disabled without a global
runtime fallback. These changes still require real hello/upper and settings
restart acceptance on X1, including a fresh pure standard account.
