# Open host and Core boundaries

This page describes the inspectable responsibilities between the Windows host and the closed Core. It is not a complete implementation inventory or proof that every migration task is finished. Detailed internal migration, authorization and publishing notes are maintained separately.

Documentation organization does not change code ownership, the runtime protocol, stored data or repository visibility. The repository's publication review remains a separate decision.

## Authorized boundary

- Open code acquires the screenshots, clipboard/file contents, database rows and window facts needed for a user-authorized feature. It retains credential custody, validates targets and performs the actual permitted OS effects.
- Core receives only the data needed for the operation initiated by the open side and returns a bounded result. It cannot request arbitrary private data, independently capture the desktop or turn a reply into a general file, SQL, command, credential or network proxy.
- An explicit OCR/image operation can require temporary image data in Core. Image acquisition and previews remain open. This is not permission for background collection of unrelated screen, file or clipboard contents.
- Ordinary search and command-editing input may be processed closed-side. Credential entry and storage remain in the trusted open layer.

## Necessary requests, storage and result checks

The open host necessarily sends typed requests, performs permitted networking, stores returned opaque values and checks replies before acting. Transactional writes, bounded retries and validation of request/result identity are normal host responsibilities, not by themselves disclosure of Core's internal protection design.

Interface documentation may explain the inputs a caller must supply, limits it must enforce, the result it may accept and how to handle a failed save safely. It need not describe the contents of private sealed state or the internal decisions that produce authorization, metering or anti-rollback results. Do not remove or weaken a required client-side check merely to hide its existence.

User-controlled local-content encryption is a separate feature with a documented portable format. Its open implementation, password handling and compatibility rules should remain inspectable; publishing a standard algorithm or data format does not disclose the user's actual password or key. See [the content format and recovery contract](local-content-encryption.md). This document change does not alter that format or move its implementation.

## Request direction

The open application chooses each concrete feature operation, acquires only its necessary authorized data and supplies it to Core. Core returns a typed result for that request. The open caller retains the original operation, destination and execution authority; a returned name, path or parameter must not silently grant a new action.

Missing inputs fail the operation instead of expanding acquisition. A feature-specific request that passes opaque data or stores a returned result must not become an unrestricted read, execute or decrypt callback. The host continues to perform required interface and persistence checks.

## Responsibility overview

| Component | Inspectable responsibility |
| --- | --- |
| Windows host and helper | Authorized data acquisition, user interaction, credential custody, storage and actual system effects. |
| Broker and Contracts | Bounded request/reply definitions, result validation, sandbox startup and lifecycle boundaries. |
| Core | Closed computations and decisions within the granted process capabilities and typed interface. |
| Script runtimes | Their own open implementations and the operations the user invokes through them. |

Some source ownership work remains unfinished. This overview is not a claim that every class has already reached its intended boundary, or that every installed version matches a source snapshot. Ordinary source, builds and verification must be reviewed against the version being used.

## Sandbox and display isolation

Sandbox startup and its privacy effects remain inspectable. Windows process settings, the actual Job and the target's window-station/desktop objects should be checked independently, not inferred from a name or a source constant.

AppContainer or Job membership alone is not a complete screenshot barrier. A separate desktop inside an interactive window station is not equivalent to a noninteractive station. The current design keeps the constrained Core separate from the open user-visible display host. Do not modify the production window station's ACL or close the application's handles to test this.

The open UI reads actual UI properties and applies validated results. Returned display content does not grant new resource destinations or execution authority. For practical, bounded checks, use [live-process inspection](privacy-ai-checks.md), the [controlled sandbox checklist](privacy-test-environments.md) and [returned-content cases](privacy-cases/host-output.md). These guides exclude product authorization and private ciphertext-protection implementation.

References: [Windows window stations](https://learn.microsoft.com/en-us/windows/win32/winstation/window-stations), [Job UI limits](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_basic_ui_restrictions).

## User-facing references

- [Privacy and isolation](../PRIVACY.en.md) / [中文](../PRIVACY.md)
- [Building and comparing files](build-and-audit.en.md) / [中文](build-and-audit.md)
- [Sign-in and subscription use](license-authorization.en.md) / [中文](license-authorization.md)

A guide or test result is evidence only for its stated scope. These documents do not certify the whole repository, its Git history, every Windows API or every possible indirect disclosure route.
