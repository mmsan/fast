# Installer and package dependency rules

These rules supplement the repository-root AGENTS.md for FastGoTo installers and their offline/online packaging, feed generation and release workflows, including the related scripts under ../tools. Preserve the existing Host/Core sandbox boundary, protected installation layout, publication safeguards and separate repository ownership.

## Complete runtime dependencies

- An offline package must contain every necessary, legally redistributable runtime dependency for its declared supported Windows versions and architectures. It must install and run without downloading missing components. Detect required OS prerequisites; if one cannot legally or technically be bundled, state the prerequisite and block unsupported installation rather than claiming a complete offline package.
- An online installer must explicitly detect required dependencies and their compatible versions/architectures, obtain missing redistributables from official vendor sources, verify vendor signatures and pinned hashes or reviewed signed metadata, and verify successful provisioning before accepting installation. Explain download, verification or installation failures; do not silently continue with an incomplete product.
- Never depend silently on the developer's PATH, Visual Studio, Windows SDK, Conda, globally installed Node/Python, package caches or source checkouts. Use explicit, reviewed runtime paths and supported dependency versions. Do not download individual DLLs from unofficial DLL sites.
- Inventory dependencies for Host, Broker, Contracts, Core, FastBridge and other native libraries, plus bundled Node/Python services and their packages/native extensions. Optional services must have an explicit delivery scope and disabled behavior when excluded; never present an included but non-starting service as optional after failure.
- Inspect native PE machine types, direct and recursive imports, delay imports and dependencies reached through P/Invoke, LoadLibrary, plugins or feature-specific loading. Distinguish supported Windows system/API-set dependencies from redistributable files. Check the complete selected package, not only FastBridge's direct imports.

## Matching builds and release gates

- Deliver Host/Core/Contracts/native assets and Node/Python components from a reviewed, compatible source/build set. Record configuration, x64 architecture, wire protocol, ABI/export requirements, native toolset/runtime requirements and dependency versions. Do not mix cached DLLs from different builds or choose a replacement solely because its filename or architecture matches.
- Formal deliverables must not contain native binaries importing Debug CRT libraries, including MSVCP140D.dll, VCRUNTIME140D.dll, VCRUNTIME140_1D.dll or ucrtbased.dll. Do not fix a formal package by installing Debug CRT on the user's machine. Check imports rather than trusting a Release directory name.
- Changing CRT linkage must preserve or explicitly review business build macros, licensing enforcement, ABI and persisted-data compatibility. A Release FastBridge is not automatically a compatible drop-in for a Debug Core. Existing encryption recovery and authorization-state protections remain mandatory.
- Missing, incompatible, unverified or nonredistributable dependencies block package acceptance and publication. A local diagnostic build or synthetic fixture must remain clearly identified and cannot be promoted to an accepted formal package.

## Clean-machine acceptance

- Verify the actual final package on a supported clean Windows machine or VM without Visual Studio, SDK, Conda, global Node/Python or developer caches. Run the installed Host as a normal user with the existing security checks enabled.
- Verify offline delivery with network access unavailable, and online delivery with prerequisites initially absent, including official dependency acquisition, verification and failure handling. State any feature that inherently needs a network service instead of weakening its authorization or treating it as an offline capability.
- Exercise Core native calls, LicenseSession initialization under the declared licensing mode, settings save and read-back, and startup/handshake of every included Node/Python service. Also verify installed asset/scratch paths and ordinary-user permissions. Use isolated authorized data; never reset usage, delete authorization state, weaken ACLs or modify unrelated user configuration to pass.
- Matching hashes, a successful build, an installer exit code, or a visible main/settings window do not replace functional acceptance. Record the environment, package identity, scenarios, results and remaining blockers; do not mark an untested scenario as passed.

## Evidence and current implementation limits

- Retain the final manifest and SHA-256 inventory, dependency provenance/version/architecture, official download sources and signature checks, third-party licenses/notices, and acceptance evidence. Exclude private signing keys, credentials, tokens, personal configuration/data, developer environments and closed source/symbols from distribution and shared reports.
- These instructions are requirements, not evidence that automation exists. At the time these rules were added, the inspected pipeline checked signed inventories and file hashes but had no complete native dependency-closure/Debug-CRT gate or VC Runtime prerequisite provisioning. The proposed ProgramData scratch layout was also not implemented. Verify current code before reporting any of these as delivered; document and block unresolved gaps for the actual package.
- Documentation-only changes require document/diff verification, not a build, installation, runtime restart or ACL change. Implementing checks or changing package contents is a separate task and does not follow automatically from adding these rules.
