# Building and comparing files

[中文](build-and-audit.md) | [English](build-and-audit.en.md)

This page explains how to rebuild the host from its corresponding source and check whether files in a release or actual installation directory match that build. To get started with FastGoTo or write commands, visit [fastjs](https://github.com/mmsan/fastjs/blob/main/README.en.md). See [open host and Core boundaries](closed-default-migration.md) for component responsibilities. A successful build does not establish that the entire repository has completed publication review.

## Verify FastGoTo 1.0.0

Check out `V1.0.0` and run a Release x64 build from the repository root using the matching public inputs below. An independent build with MSBuild `18.9.1+a81b43525` and the pinned dependencies matched these four files in the signed 1.0.0 release. Set the comparison directory to the matching installation.

The SHA-256 of this release's `manifest.json` is `7f9a161d20425b8a5c8727634e9192b36a88daecfa45eb12a8177f7d7b6c8eb6`. Use it to identify this exact 1.0.0 release.

~~~powershell
$publicKey = (Resolve-Path .\docs\rebuild-v1.0.0\installer-public-key.xml).Path
$installerSources = (Resolve-Path .\docs\rebuild-v1.0.0\installer-sources.json).Path
$previousInstallerScope = $env:FastInstallerScope
try {
    $env:FastInstallerScope = 'IndexedWithAdministrator'
    .\build.ps1 -Configuration Release -Restore -Rebuild -InstallerPublicKeyPath $publicKey -InstallerSourceConfigurationPath $installerSources
} finally {
    $env:FastInstallerScope = $previousInstallerScope
}
.\compare-open.ps1 -Configuration Release -Directory 'C:\path\to\matching-product'
~~~

| File | SHA-256 |
| --- | --- |
| FastGoTo.exe | cbb838b539a614287df49025e487d0f437c118ceb753e8b38e1f90a2c464f566 |
| fastHelper.exe | a86fe069779966ce1878f1567139aa5db8543a54ef241fc9a8e9327312857780 |
| FastBroker.dll | aa7ebbb10d148e7213fc13c13b7dfa6c1f156ef18b5f31509d336fb7d2b0d9d3 |
| FastContracts.dll | bf4ba5cd9494109dea7dafd0cd8262d72f56291583cb83bad8dbd606047bb707 |


## Compiling the open components

You need Windows, the WPF tools for Visual Studio/MSBuild, and the .NET Framework 4.8 targeting pack. Toolchain records are in [build-toolchain.json](../build-toolchain.json); package versions are pinned in each project's `packages.config`, and NuGet package hash records are in [nuget-packages.sha256.json](../nuget-packages.sha256.json).

Run from the repository root:

```powershell
.\build.ps1 -Configuration Debug -Restore
```

You can omit `-Restore` when dependencies have already been restored into `packages/`. [build.ps1](../build.ps1) builds [fast-open.sln](../fast-open.sln) and generates a hash manifest for the open assemblies after success. It does not automatically run regression suites; the compatibility parameter `-SkipTests` does not change that. Record compilation, testing and runtime acceptance separately. This guide requires no internal test project or publishing tool.

The open solution includes the host application, FastHelper, FastBroker, FastContracts, FastInstaller and fast-tools. Compiling the four open host assemblies requires no private source, Core package or private native binary. The host's Debug x64 output is in `fast/bin/x64/Debug`; see [fast-tools](../fast-tools/README.md) for the standalone utility. `fast.sln` is a local solution aggregating multiple repositories and does not demonstrate an independent open-source build.

Running the complete application also requires a compatible Core binary package, runtime resources and configuration. Runtime inputs in `dependencies/core/` are not inputs to compilation of the open source. A source build is not a complete product installation package. See [Core deployment requirements](core-deployment.md) for runtime isolation.

FastInstaller outputs `FastInstaller/bin/x64/Debug/FastGoToSetup.exe`, and the host build also copies the updater. Producing executables does not mean they have been installed, published or accepted on a real Windows installation. This guide performs none of those actions and does not replace installed files.

## Rebuilding and comparing files

```powershell
.\build.ps1 -Configuration Debug -Rebuild
.\hash-open.ps1 -Configuration Debug
.\compare-open.ps1 -Configuration Debug -Directory 'C:\path\to\matching-product'
```

Replace the example path with the directory containing the same version and configuration to compare. `compare-open.ps1` reads hashes on both sides; it does not overwrite the target files.

The build generates a hash manifest; [hash-open.ps1](../hash-open.ps1) can separately record existing outputs again. The Debug manifest is `artifacts/open-Debug-sha256.json`. It records a local build, not an automatically trusted release manifest.

The comparison covers `FastGoTo.exe`, `fastHelper.exe`, `FastBroker.dll` and `FastContracts.dll`. Use the same source revision, build configuration, dependencies, compiler and non-secret build inputs, and confirm that packaging preserves the original open build outputs. If the release uses public build-configuration overrides such as `InstallerPublicKeyPath` or `InstallerSourceConfigurationPath`, obtain and use the matching inputs for the rebuild; no publishing private key is needed. See [Directory.Build.props](../Directory.Build.props) and `build.ps1` for defaults and parameters. A configuration-driven mismatch also needs explanation and is not by itself evidence of tampering. Do not compare Debug with Release and draw a security conclusion from the difference.

Fixed assembly versions, deterministic compilation, source path mapping and the byte-preservation rules in `.gitattributes` jointly support reproducible builds. `fast-tools` pins its Shell32 interop dependency to avoid random MVIDs from TlbImp, but it is outside this four-file manifest.

The application currently does not use code signing. These scripts compare the original files without code signatures; they do not strip signatures, ignore fields or normalize PE files. Packaging should preserve the original open assembly bytes without obfuscating or arbitrarily rewriting them. Release-manifest signing is separate: it does not mean the application binaries are code-signed and does not replace source-build comparison. Core and third-party runtime files have independent origins and are outside this four-file source-build comparison.

The 1.0.0 comparison covers this exact source baseline and toolchain on the verification workstation. Changes to source, resources, toolchain or dependencies require a new comparison. Report mismatches and unverified scope.

## Connecting the comparison to a release and a running host

1. Obtain the release's source commit, Debug/Release configuration and toolchain/dependency records from trusted release information. The repository's toolchain record does not automatically describe every past or future release. Report missing information rather than guessing the association.
2. Build that commit, set `compare-open.ps1`'s `-Configuration` to the matching configuration and `-Directory` to the extracted release or actual installation directory. Comparing another configuration or installation copy does not answer whether the current version matches.
3. To associate the check with a running host, first identify the target PID and full image path in Task Manager's Details view or Process Explorer, then compare the directory containing that image. Record each instance if several exist; do not choose by process name alone. Do not stop or replace the user's running application for this check.
4. When all four entries show `Match = True` and the script exits successfully, the four disk files have the same SHA-256 values as that source build. Retain the source commit, toolchain, build configuration, PID/path, time and results so the evidence identifies the checked version and installation. A differing or missing file produces an error and requires investigation; skipping it is not a pass.

This is a source-to-output comparison of four disk files. It does not inspect process memory, other loaded modules or whether disk files changed after the process started. It therefore cannot alone prove that every running byte, installed file or runtime behavior comes from that source. File and process-path comparison can provide evidence separately from the sandbox checks below.

## Release identity and sandbox inspection

Users can compare local files with a SHA-256 manifest for the same version from a trusted release channel. This only establishes that the files match the release contents; report a missing trusted manifest. Two matching local copies are not release provenance, and matching hashes do not prove safe runtime behavior.

Source-build comparison and Windows sandbox inspection are separate steps. See the [privacy and isolation guide](../PRIVACY.en.md), [live-process inspection](privacy-ai-checks.md) and [specialized test checklist](privacy-test-environments.md). Explain scope and effects and obtain authorization before active tests or builds. Do not read real private content or change the production sandbox to make a test pass.

## Interfaces and build modes

This repository maintains the FastContracts source. The host, Broker, Contracts and Core package must use compatible versions and matching contract bytes; do not replace the normal binary interface with cross-repository source dependencies. Sending necessary requests, saving returned opaque state and checking that replies match the original request are inspectable host responsibilities. Do not remove them merely because they involve authorization or storage.

Only Debug and Release are supported. This guide uses command-line Debug builds and does not initiate publication or deployment. Compilation does not replace tests, provenance checks or runtime acceptance; detailed internal testing and publishing procedures are maintained separately.
