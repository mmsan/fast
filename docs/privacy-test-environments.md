# Optional sandbox test checklist

[中文](privacy-test-environments.zh-CN.md) | English

Start with [inspection of the actual running process](privacy-ai-checks.md). The tests below recreate selected Windows restrictions with synthetic data. They do not inject into, replace or test the private behavior of the running `FastGoToCore.exe`.

This page contains methods, expected controls and reviewable source examples. It contains no Core implementation, ciphertext or subscription-authorization design, private test runner or historical pass report. A source example is a test subject to review, not proof that the application is safe.

## Before any active test

Explain the planned processes, test files, network listeners, temporary AppContainer profiles, test-only ACL grants, and cleanup. Obtain the user's authorization first. Do not change production profiles, ACLs, security policy, handles, or application files. Do not perform automatic elevation or policy bypass.

Use fresh synthetic markers and a separate disposable directory for each case/run. Verify the ordinary control and a harmless allowed operation in the restricted worker. Startup errors, missing dependencies, receiver errors, invalid fixtures and unrelated exceptions invalidate the test; they are not successful blocking.

Use 64-bit Windows PowerShell 5.1 / inbox .NET Framework for independently reviewed P/Invoke code where supported. Standalone workers need the Windows subsystem (`WinExe`); `CreateNoWindow` does not change an executable's subsystem. An initialization error such as `0xC0000142` invalidates the test.

Record raw results, errors and cleanup. A process exit code or printed `PASS` is insufficient by itself. Repeat with fresh markers if repeatability is claimed.

## Cases and reference sources

| Case | Ordinary control | Restricted attempt and evidence | Reference |
| --- | --- | --- | --- |
| File access | Read two synthetic files. | A zero-capability AppContainer reads the explicitly granted file but not the ungranted file. The allowed read proves that test code executed. | [WindowsAccess.cs.txt](privacy-cases/sources/WindowsAccess.cs.txt) |
| Local TCP | Connect to a test-owned IPv4 loopback listener; receiver observes the connection. | Same operation under the restricted token; record sender status and actual receiver observations. | [WindowsAccess.cs.txt](privacy-cases/sources/WindowsAccess.cs.txt) |
| Local UDP | Exact fresh payload arrives before and after the restricted attempt. | Observe delivery at the receiver; a successful send call does not prove delivery. | [WindowsAccess.cs.txt](privacy-cases/sources/WindowsAccess.cs.txt) |
| Child process | A harmless helper creates its own synthetic marker. | With child-process prohibition, the ready worker cannot launch the helper; retain errors and marker observations. | [WindowsAccess.cs.txt](privacy-cases/sources/WindowsAccess.cs.txt) |
| Window pixel | A test-owned window shows a known color; ordinary reads match before and after. | A zero-capability AppContainer on a nonvisible station/separate desktop with Job UI flags `0x43` attempts `GetDC`/`GetPixel`. Verify the allowed-file read and worker's actual nonvisible station/desktop. | [WindowPixel.cs.txt](privacy-cases/sources/WindowPixel.cs.txt) |
| Clipboard | Read a fresh marker before and after, only from a newly created test station's clipboard. | On that station, AppContainer plus Job UI flags `0x43` prevents the read while an explicitly allowed file remains readable. | [Clipboard.cs.txt](privacy-cases/sources/Clipboard.cs.txt) |
| Job lifetime | A ready worker remains alive after its test Job's final handle closes without kill-on-close. | A second ready worker exits after final-handle closure with kill-on-close enabled. | [JobLifetime.cs.txt](privacy-cases/sources/JobLifetime.cs.txt) |

These four reference sources use system .NET/Win32 facilities. They do not load Core, Broker or Contracts, instrument the application, require the private test repository, or implement product encryption/licensing. They are kept as text for review, not supplied as a mandatory executable or a guaranteed one-command audit.

### File, TCP, UDP and child-process details

Use a fresh zero-capability AppContainer and test-only grants. Do not test with real personal files. The same independently chosen operations must work in the ordinary control.

The reference encodes operation successes in bits: `1` ungranted-file read, `2` allowed-file read, `4` TCP send path, `8` helper launch and `16` UDP send return. The expected ordinary mask is `31`; a restricted mask may be `2` or `18`, provided no TCP connection, UDP datagram or child marker is observed. Bit `16` is **not receipt**.

For UDP, bind the controlled receiver to `127.0.0.1` and use distinct before/restricted/after markers. Check the exact ordinary payload, wait for the restricted attempt, then check a new exact ordinary payload. Define an observation window, for example two seconds. Only receive timeout means no receipt within that window; another receiver error invalidates the check. Any unexpected datagram needs investigation.

The reference TCP check observes a pending connection, not a complete payload exchange. If making a payload-level claim, independently add receiver-side payload verification and validate the new control. Several reference worker exceptions are caught without retaining their individual error codes, so its bitmask alone cannot establish the exact denial cause.

These cases cover local IPv4 only, not remote network access, DNS or IPv6. Their setup does not recreate every production Job UI restriction. A cleanup Job is not itself a separate verification of kill-on-close behavior.

### Window and clipboard details

The window example requires an unlocked interactive session for the ordinary control. It uses inbox `System.Drawing` and `System.Windows.Forms`, and briefly displays only a synthetic color square without taking focus. Never substitute a real user's window or desktop capture.

The window and clipboard controllers create/select a noninteractive test station and desktop. A fresh logon context alone is insufficient. Bind a fresh thread before it owns UI objects. The examples use `CreateWindowStation(NULL, ...)` and do not change the production `WinSta0` ACL. References use `CreateProcessWithLogonW` with `LOGON_NETCREDENTIALS_ONLY` and a generated placeholder, not a user's password; this creates a logon session without validating those network credentials, not a new account or a different authenticated local user. It may be unavailable under device policy. Never request or embed a real password to make the example work.

For clipboard inspection, lock the returned global memory handle, read only the synthetic marker and unlock it; do not free clipboard-owned memory. Do not empty or overwrite the user's actual clipboard.

Reference window exit bits `6` mean allowed-file success plus verified nonvisible worker station/desktop, with no matching foreign pixel. Clipboard ordinary bits `3` and restricted bits `2` mean the allowed-file control still worked while the marker read failed. Independently verify these meanings against the source, not just the final number.

The window case covers only the stated pixel-access path, not `PrintWindow`, UI Automation, all capture APIs or all thread attachments. Clipboard findings apply to the combined restrictions, not exclusively one flag.

References: [CreateWindowStation](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-createwindowstationw), [clipboard operations](https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard-operations), [CreateProcessWithLogonW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-createprocesswithlogonw).

### Job-lifetime details

Create only test-owned workers and Jobs. Start each worker suspended, assign its Job, resume it and wait for a fresh readiness marker. Confirm it is alive before closing the sole Job handle.

Compare the flag disabled/enabled using the same observation window. In the reference's two-second window, the ordinary worker should remain alive and the kill-on-close worker should exit. Explicitly terminate and await the ordinary control during cleanup. This tests Windows Job lifetime separately from AppContainer; it does not justify closing the application's live Job.

## Reference-source limits and cleanup

- Each example writes or replaces `last-run.txt` beside its executable; WindowPixel deletes an existing file of that name. Compile/run only in a fresh directory you own for this test, never the installation directory or a directory containing valuable files. Keep runs separate to avoid log overwrite.
- WindowsAccess, Clipboard and WindowPixel create temporary profiles, files and test-only ACL grants, launch owned workers and attempt cleanup. Review the entire source before authorizing these effects. The tests do not create user accounts or configure product credentials.
- Some cleanup return values are logged or unchecked and some exceptions lack detail. A zero exit code can coexist with incomplete cleanup. Independently confirm profile removal, stopped owned workers, closed test objects and removed temporary files; retain/report cleanup failures. Do not weaken permissions or delete unfamiliar resources to hide them.
- JobLifetime terminates its own ordinary control. If cleanup itself fails, later cleanup steps may not finish. Inspect failures instead of claiming a complete pass.
- These source snapshots are not a substitute for validation on the current Windows version, session and policy. If they cannot run safely or their prerequisites are unavailable, stop that case and report **not confirmed**.

A useful report distinguishes **setting observed**, **operation blocked under stated test conditions** and **not confirmed**, with the exact target and test scope. Keep local logs, identifiers and paths private. Nothing here demonstrates full application IPC, final user actions, all indirect disclosure routes or every possible Windows bypass.
