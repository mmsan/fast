# FastGoTo

[中文](README.md) | [English](README.en.md)

[FastGoTo website](https://fastgoto.com) · [Installation and quick start](https://github.com/mmsan/fastjs/blob/main/docs/foundation/setup.en.md)

This repository contains the source for the FastGoTo Windows host and installer. Fast Core source is excluded. Use FastGoTo to find files quickly, open apps, run commands with custom keyboard shortcuts, and automate desktop tasks with scripts. It also supports text processing, screenshots, OCR, image matching, and Markdown display.

**To get started and write your own commands, visit [fastjs](https://github.com/mmsan/fastjs/blob/main/README.en.md).** This repository describes the source scope, privacy boundaries, and review methods for the Windows host application.

**Source baseline: [V1.0.0](https://github.com/mmsan/fast/tree/V1.0.0).** Use this tag and the build guide when comparing hashes with the published installer payload.

## What source code is available here?

This repository contains the Windows host application, its helper, the installer, and standalone tools. It also contains the communication code and shared interfaces that connect the host to Core. The Windows host components handle files, the clipboard, the screen, networking, and system operations. You can inspect how they use those resources and what data they pass to other components.

The closed Core handles some business computations and UI decisions in a separate process restricted by Windows. The host initiates each concrete operation, supplies the data it requires, validates the returned result, and performs authorized effects. Core source and native cryptographic implementations are absent from this repository; Node.js and Python are maintained in their own repositories.

**This repository provides source code for components including the Windows host. It does not contain the Fast Core source.** See below for build and hash comparison instructions. The [host and Core boundary](docs/closed-default-migration.md) describes component responsibilities and the remaining migration work.

## Privacy and public review

Publishing the source makes privacy-related behavior inspectable; it is not a security guarantee in itself. Isolation of the closed process and validation of its replies by the host also need to be reviewed together.

- [Privacy and isolation guide](PRIVACY.en.md) / [中文](PRIVACY.md): which components access data, which restrictions apply to Core, and how to review them yourself or with trusted tools and AI.
- [Independent user verification](docs/privacy-verification-request.en.md): a copyable AI request, live Core inspection, synthetic sandbox controls and reference sources, without the private test project.
- [Building and comparing files](docs/build-and-audit.en.md): build the components in this repository from the matching source, compare application files, and understand the limits of existing verification.
- [Core deployment requirements](docs/core-deployment.md): isolation and runtime requirements for the complete product.

The components in this repository can be compiled independently from source, but running the complete application also requires a compatible Core binary package, runtime resources, and configuration. Matching published file hashes and matching a source build are two different checks; current records do not prove that every released version corresponds to its source.

## Development resources

- [Online installation and updates](docs/online-installation.md): installer, signed release workflow, and distribution verification that remains incomplete.
- [Sign-in and subscription guidance](docs/license-authorization.en.md): user actions, status messages and precautions.
- [Script package proposal](docs/script-packages.md): `.fast` export and static preview; installation and overwriting are not yet implemented or enabled.
- [Standalone tools](fast-tools/README.md): a Recycle Bin cleanup tool that runs only when explicitly invoked.
