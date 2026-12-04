# Ask AI to help verify privacy and sandboxing

[中文](privacy-verification-request.zh-CN.md) | English

Give a trusted AI the matching version of this host repository and the installed files, then copy the request below. The AI needs to be able to inspect source code and local system information. Start with read-only checks and authorize active tests separately. Private Core source, internal regression projects, and real private content are not required.

- [Live-process inspection](privacy-ai-checks.md)
- [Test checklist and reference sources](privacy-test-environments.md)
- [Returned-content validation cases](privacy-cases/host-output.md)

```text
Independently inspect the sandbox protections of the FastGoTo installation I am using. Explain the result in plain language.

First read docs/privacy-ai-checks.md and docs/privacy-test-environments.md in the matching host repository version.
Read linked cases and sources as needed. Report missing material instead of inventing steps.
These documents describe methods, not proof that my installation passed. Do not substitute project self-test PASS output or historical results for independent judgment.
No private Core source or internal test project is required. Do not investigate or publish product ciphertext handling, encryption or subscription-authorization design.

Start read-only. Do not stop or inject into the application, change permissions or its production sandbox, read real private content, replace/publish files or upload evidence.
Prefer 64-bit Windows PowerShell 5.1 and inbox .NET.
Before active tests, downloads or builds, explain scope, effects, files/processes/test profiles and cleanup, and obtain authorization.
Distinguish tool restrictions, Windows access denial, unsupported APIs and invalid tests. Do not automatically elevate or bypass policy.

1. Identify every actual running FastGoToCore.exe. Record full path, PID and creation time, and recheck at the end.
Compare actual files' SHA-256 values against a trusted manifest for the same release; report missing provenance.
Two matching local copies are not provenance. Rebuilding matching source is an optional advanced check, not a prerequisite for ordinary users.

2. Query the actual token and process: AppContainer, SID, capabilities, integrity and child-process policy.
Do not rely on a process name, source expectations or membership in an unspecified Job.
Identify a Job containing the target PID and read USER-handle, clipboard-read, desktop and kill-on-close flags.
If standard inspection is insufficient, consider the documented read-only native handle method only where permissions and Windows version allow it.
Close only the inspector's copies, never original application handles.
Inspect target-owned WindowStation/Desktop objects and visibility. Held objects do not establish every thread's binding or blocking of all capture methods.
If layout or access cannot be established reliably, report not confirmed. A failed query proves neither enabled nor disabled.

3. After authorization, independently choose synthetic inputs and expected outcomes, and review or write controlled tests.
Cover ungranted/allowed files, local IPv4 TCP/UDP, synthetic window pixels, a test-station clipboard, child processes and Job cleanup.
Prove the restricted worker started and reached the operation. Unrelated exceptions and missing dependencies do not count as blocking.
Check actual UDP receipt, not just send return. Retain before/after ordinary controls and distinct markers.
Never use the real desktop or clipboard. Label recreated-sandbox results separately from direct behavioral testing of the running Core.
Reference sources write last-run.txt and some cleanup is only logged. Use a fresh separate directory and independently check cleanup, not just exit status.

4. Limit source review to sandbox startup and the open-side authority boundary.
Review CoreSandbox.cs, CoreDeployment.cs and SecureAssets.cs for restrictions, inherited handles, allowed files and failure paths.
Core must not obtain a generic file, execution or network proxy through returned results; action and permission authority remain with the user and open side.
For Markdown results, follow docs/privacy-cases/host-output.md using current semantic nodes, not old raw-XAML positive controls.
Only with authorization, use reviewed open DLLs as test subjects; do not load private executables.
Do not click links, download resources or execute synthetic scripts. Validator success does not establish the entire production UI/IPC chain.

Start the final report with one or two sentences, not a blanket "safe" or "all passed".
Use a short table: Protection / What this inspection established / What it means for me.
Separate Windows settings confirmed, blocking in controlled tests, source-only findings, unknowns and issues.
State the limits of local networking, the selected pixel API and recreated environments.
List only consequential gaps, reasons and next steps. Put technical evidence and cleanup at the end.
Keep paths, identifiers and logs local by default; do not make me interpret long logs myself.
```
