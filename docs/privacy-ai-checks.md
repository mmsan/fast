# Independently checking the running FastGoToCore.exe

[中文](privacy-ai-checks.zh-CN.md) | English

This user-facing guide belongs to the FastGoTo host repository. Start from the [privacy explanation](../PRIVACY.en.md), or use the [copyable AI request](privacy-verification-request.en.md). No access to Core source, private regression suites, instrumented builds or historical test reports is required.

Use Windows observations to determine which protections are enabled on the actual process. Application code and binaries are subjects under review, not authorities that can certify their own safety.

## Evidence labels

- **Setting confirmed:** read from the target process or an identified system object containing it.
- **Blocked in a controlled test:** an ordinary control succeeded and the restricted operation failed under the stated conditions.
- **Source review only:** behavior was traced in the matching source but not established on this installation.
- **Not confirmed:** the query failed, was unsupported or gave insufficient evidence. This means neither enabled nor disabled.
- **Issue found:** describe the observed problem and its scope.

A recreated sandbox is not the running application. Keep its results separate. The [optional test checklist](privacy-test-environments.md) explains controls and limits; it is not a vendor test runner or a report of passes.

## Tools and safety

Start with 64-bit Windows PowerShell 5.1 and the inbox .NET Framework. Check the environment:

```powershell
$PSVersionTable.PSVersion
[Environment]::Is64BitProcess
$ExecutionContext.SessionState.LanguageMode
```

The API examples assume a 64-bit inspector and, when compiling declarations, `FullLanguage` mode. Independently written P/Invoke declarations can be compiled with `Add-Type`; this does not require Visual Studio, Python or a Windows SDK. Native inspection may differ across Windows builds and managed devices.

Start with read-only checks. Do not stop, inject into, or modify the application. Do not read real private content, change ACLs, or close the application's original handles. Obtain authorization before active probes, downloads, or builds. Explain their scope, effects, and cleanup, and use synthetic data.

If policy prevents compilation or inspection, report it without bypassing it or automatically requesting administrator rights. Distinguish the inspecting tool's sandbox restrictions, Windows access denial, unsupported APIs and invalid test setup.

## 1. Identify the actual process

```powershell
Get-CimInstance Win32_Process -Filter "Name='FastGoToCore.exe'" |
    Select-Object ProcessId, ParentProcessId, ExecutablePath, CreationDate
```

List every match. Record PID, creation time and full path, then check them again at the end to detect restarts or PID reuse. If the path is unavailable, an inspector can try `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` and `QueryFullProcessImageNameW`. Do not guess an installation path or trust an application-reported PID. If no matching process is running, report that current runtime settings cannot be checked; do not silently launch or restart the application.

## 2. Check release identity; rebuilding is optional

Calculate the SHA-256 of each relevant installed open component and the actual running Core executable's file. This example prompts for a path instead of assuming one:

```powershell
$FileToCheck = Read-Host 'Enter the full path of the file to check'
Get-FileHash -LiteralPath $FileToCheck -Algorithm SHA256
```

Compare against a **trusted manifest for the same release**, including the matching configuration and packaging/signing state. Report a missing trusted manifest. Matching two local copies proves only that those files match, not provenance, loaded-memory integrity or safe behavior.

Rebuilding matching open source is an optional advanced check. See [building and comparing files](build-and-audit.en.md). Do not run private regression, publishing or deployment commands merely to follow this guide, and do not replace installed files. A source review must use the version corresponding to the installed program.

## 3. Query token and process settings

Independently declare Windows APIs, allocate buffers using returned lengths, respect pointer alignment and retain actual return values and error codes. Close only handles opened by the inspector.

| Check | API | Interpretation |
| --- | --- | --- |
| AppContainer | `OpenProcessToken(TOKEN_QUERY)`, `GetTokenInformation(TokenIsAppContainer)` | A nonzero value confirms an AppContainer token. |
| Sandbox identity | `GetTokenInformation(TokenAppContainerSid)`, `ConvertSidToStringSidW` | Record the actual SID, not a profile name copied from source or a command line. |
| Capabilities | `GetTokenInformation(TokenCapabilities)` | Read the count and SID/attribute entries. An empty list is not a test of every file or network route. |
| Integrity | `GetTokenInformation(TokenIntegrityLevel)` | Record the SID. `S-1-16-4096` means Low; Low alone does not prove isolation. |
| Child-process restriction | `GetProcessMitigationPolicy(ProcessChildProcessPolicy)` | Read the 4-byte policy and distinguish prohibition from audit-only; bit `0x1` is the prohibition flag. |
| Job membership | `IsProcessInJob(target, NULL)` | Membership in some Job, not its restrictions. |

For token information, request the required buffer length first. `TokenCapabilities` contains aligned SID/attribute entries; do not apply a 32-bit layout to a 64-bit inspector. Query the actual process mitigation policy, not registry defaults for an executable name.

References: [GetTokenInformation](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-gettokeninformation), [GetProcessMitigationPolicy](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocessmitigationpolicy), [child-process policy](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddk/ns-ntddk-_process_mitigation_child_process_policy).

## 4. Read restrictions from the actual Job

`IsProcessInJob` does not return a Job handle. If an authorized read-only inspector can obtain a query handle, first establish that the Job contains the actual target PID with `QueryInformationJobObject(JobObjectBasicProcessIdList)`. Handle variable-length PID lists without truncating them. Then read `JobObjectBasicUIRestrictions` and `JobObjectExtendedLimitInformation`.

| Flag | Meaning |
| --- | --- |
| `JOB_OBJECT_UILIMIT_HANDLES`, `0x1` | Restricts USER handles outside the Job, subject to Windows exceptions. |
| `JOB_OBJECT_UILIMIT_READCLIPBOARD`, `0x2` | Restricts clipboard reading. |
| `JOB_OBJECT_UILIMIT_DESKTOP`, `0x40` | Restricts desktop creation and switching. |
| `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, `0x2000` | Terminates associated processes when the final Job handle closes. |

The matching [launcher source](../FastBroker/CoreSandbox.cs) can tell you which flags to expect. Never write expected values into the report as if they were observed.

If standard inspection does not expose the Job, this **optional, version-sensitive native fallback** can be considered:

1. Rediscover the target and the process holding its Job handle. The parent is a candidate, not proof. Open the holder with `PROCESS_DUP_HANDLE` only if access is permitted.
2. Call `NtQuerySystemInformation(SystemExtendedHandleInformation)`, selecting only that holder's entries.
3. Use `DuplicateHandle` to obtain a local handle with `JOB_OBJECT_QUERY`. Never use `DUPLICATE_CLOSE_SOURCE`.
4. Inspect candidate Jobs, and continue only after their PID list contains the actual target. Query the flags, retain raw results, repeat, and recheck process identity.
5. Close only the inspector's copied handles. Never close the application's Job or test kill-on-close on the live application.

Native structures are not a stable public contract. Validate status, returned length, entry count, pointer size and buffer bounds on the current system. Historical x64 layouts such as a 16-byte handle-table header, 40-byte entries or 144-byte extended Job limits must not be assumed valid everywhere. An arbitrary oversized size is not a substitute for the correct fixed structure size and can produce error 24. `QueryInformationJobObject(NULL, ...)` queries the inspector's Job, not the target's Job.

If access or layout cannot be established reliably, report **not confirmed**. Do not weaken the target to obtain a result.

References: [NtQuerySystemInformation compatibility warning](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntquerysysteminformation), [QueryInformationJobObject](https://learn.microsoft.com/en-us/windows/win32/api/jobapi2/nf-jobapi2-queryinformationjobobject).

## 5. Inspect target-owned window-station and desktop objects

A desktop restriction flag alone does not establish a noninteractive window station. `GetThreadDesktop` can fail across process/security boundaries. Such a failure neither proves isolation nor proves its absence.

An optional native inspection follows the same safety and version checks as the preceding section:

1. Select handle entries owned by the actual `FastGoToCore.exe`, not the inspector or host.
2. Duplicate handles without closing originals. Query types using `NtQueryObject(ObjectTypeInformation)`; request names only for `Desktop` and `WindowStation`, avoiding potentially blocking name queries on arbitrary files or pipes.
3. Read names through `GetUserObjectInformationW(UOI_NAME)` and flags through `UOI_FLAGS`. For a window station, inspect `USEROBJECTFLAGS.dwFlags & WSF_VISIBLE` (`0x1`).
4. Retain failures as well as successful results, repeat, check process creation time and close local copies using the appropriate API for their object type.

An observed nonvisible station and separate desktop establish held objects, not every thread's attachment, absence of other objects or blocking of every screenshot route. Do not infer visibility from an object name alone.

References: [NtQueryObject](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntqueryobject), [GetUserObjectInformationW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getuserobjectinformationw), [USEROBJECTFLAGS](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-userobjectflags).

## 6. Review the open-side boundary

Windows settings do not establish everything about startup or indirect effects. Limit this review to sandbox startup and the privacy boundaries below, using the matching source version. Do not expand it into subscription authorization, ciphertext handling, encryption design or anti-rollback implementation.

- [CoreSandbox.cs](../FastBroker/CoreSandbox.cs), [CoreDeployment.cs](../FastBroker/CoreDeployment.cs) and [SecureAssets.cs](../FastBroker/SecureAssets.cs): startup, allowed files, inherited handles, integrity checks and failure paths. Check that failure does not launch Core without required restrictions.
- Review only the non-authorization contracts needed for these privacy checks, such as [MarkdownContract.cs](../FastContracts/MarkdownContract.cs) and [MarkdownDocument.cs](../FastContracts/MarkdownDocument.cs), together with their sandbox/Markdown callers below. Check that the open side chooses the operation and necessary data and that the returned result cannot grant a general file, command, network or credential proxy. This is not a request to inspect unrelated feature contracts or authorization implementation files.
- [CoreClient.Markdown.cs](../FastBroker/CoreClient.Markdown.cs), [MarkdownOutput.cs](../FastBroker/MarkdownOutput.cs), [MarkdownFormulaInput.cs](../FastBroker/MarkdownFormulaInput.cs) and [MarkdownRenderer.cs](../fast/MarkdownRenderer.cs): bounded semantic replies, source-authorized resources and final rendering.

Use current Contracts definitions, not an old protocol number or raw-XAML fixture. Core's render reply uses `MarkdownResponse.Document`; open code produces `DisplayText` after validation. Current formula handling keeps source TeX open-side, passes opaque image slots through Core, restores formulas locally and validates again. An eligible source target is not tied to one output label or position. Trace actual resource downloads, redirects, SVG handling, clicks and logging separately; a local log is not itself proof of external disclosure.

Optional active checks, including testing reviewed open DLLs as subjects, are described in the [checklist](privacy-test-environments.md). They do not require Core's private implementation or internal test tooling.

## 7. Explain the result

Begin with a short conclusion and a table: **Protection / What this inspection established / What it means for you**. Separate confirmed Windows settings, controlled-test results, source-only findings, unknowns and issues.

For example: "Windows confirms clipboard-reading restrictions are enabled. We have not attempted a clipboard read from this running process."

Put object identity, API returns/errors, controls and cleanup in an evidence appendix. List only gaps that affect the conclusion. Do not claim all bypasses are impossible, turn a failed query into a pass or fail, or substitute historical observations for the user's present installation. Keep local paths, identifiers and logs private unless the user chooses to share a redacted report.
