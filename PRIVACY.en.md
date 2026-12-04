# How FastGoTo Protects Your Privacy

[中文](PRIVACY.md) | English

When using a tool, you may wonder: **Could it secretly read my files, monitor what I do, or send my content to a server?**

FastGoTo separates the application into two parts:

- **The components that need access to files, the clipboard, the screen, the network, and other privacy-sensitive resources have publicly available source code**, so you can inspect how they use those resources.
- **The closed-source computation process, `FastGoToCore.exe`, has its permissions restricted by Windows**, retaining only the capabilities needed for its work.

The repository also provides build and file-comparison instructions, helping users check whether the published source code corresponds to the program running on their computer, either independently or with assistance from trusted tools or AI.

## The parts that can access your private data are open to inspection

Reading files, accessing the clipboard, taking screenshots, monitoring events, performing operations, accessing the network, and sending data should all be traceable through the host components and their associated scripts.

You can inspect these yourself, or ask other developers or AI to help.

**Public source code does not in itself guarantee security.** Its value is that privacy-sensitive behavior does not have to rest solely on the developer's promises: you can inspect the code that actually performs these operations.

## How can you confirm that you installed the published release?

Think of a hash as a file's "fingerprint." There are two levels of verification, and most users do not need a development environment.

**For most users: compare file fingerprints against the published release.** Ask AI or a trusted tool to calculate the SHA-256 hashes of your local application files and compare them with the hash manifest for the same version from a trusted release channel. Matching hashes indicate that those files match the published files, helping identify replaced or corrupted files and files mixed across versions. If the publisher has not provided a trustworthy manifest for that release, explicitly report that this check cannot currently be completed. Comparing two local copies is not a substitute.

This check does not require Visual Studio or rebuilding the application. It answers "Are these the files that were published?" It does not, by itself, prove that the public source code can produce them.

**If you have a development environment, build from the public source code and compare the results.** Use the matching source version and the same build conditions, then compare the application files you built with the published files. This provides an additional check that the public code corresponds to the released application. This advanced check is optional for routine privacy verification.

The closed-source `FastGoToCore.exe` can also be checked against the hash of the corresponding file in a trusted release package. Copies in the runtime directory should also be checked individually against the published files. **Matching files do not prove that their internal behavior is safe**, which is why the isolation protections below also need to be checked. After an update, use the hash manifest for the new version.

## How is the closed-source component restricted?

`FastGoToCore.exe` primarily performs computations. Although the main application launches it, this does not automatically give it all of the main application's permissions.

| Your concern | How FastGoTo addresses it |
| --- | --- |
| Could it freely read private files? | It runs in a Windows AppContainer sandbox with predefined access to files and resources, limited to resources required for execution and explicitly authorized data. |
| Could it send content to a server on its own? | The closed-source process has no ordinary network access. Open owns login/licensing HTTPS through fixed configured routes; Core cannot initiate HTTP or return arbitrary endpoints or transport fields. |
| Could it view other windows or take screenshots? | It runs on a non-interactive desktop isolated from your normal working desktop. The user interface is handled by the host components. |
| Could it read the clipboard directly? | Additional Windows process restrictions limit clipboard access and operations involving windows and desktops. |
| Could it bypass these limits using resources the main application already has open? | Only explicitly required communication channels are passed at startup. Other open resources are not passed along. |
| Could it launch other programs to act on its behalf? | Child-process creation is restricted to prevent it from using other programs to bypass its own restrictions. |
| Could it keep running after exit? | A Windows Job manages the closed-source processes and terminates them when the sandbox session closes. |

These protections are configured before the closed-source process begins normal operation. If a required isolation setting fails, the application does not fall back to running the process without restrictions.

The files and resources accessible to the closed-source component are predefined. They primarily consist of fixed resources needed to run the program and data explicitly supplied by the host components for processing. Beyond this permitted content, it does not receive the broad access to other files that an ordinary desktop application would have.

The closed-source component only receives data explicitly supplied by the host components for the current feature. It cannot independently obtain additional files, screen content, or clipboard data.

## Could the closed-source component get the host components to perform dangerous operations for it?

Even if the closed-source component cannot directly access the network, files, or desktop, it could still bypass these restrictions if it could freely instruct the host components to act on its behalf.

For this reason, data returned by the closed-source component is not directly executed as commands. The host components also check how those results may ultimately be used.

For example:

- **When executing a user-initiated command**, the user and the host components determine what will actually run. The closed-source component may only perform the necessary computations and return results. It cannot initiate new commands or replace the original action with different scripts, programs, or operation targets.
- **When you choose to sign in or view a subscription**, the open side handles necessary networking. This does not grant Core a general network proxy. See [sign-in and subscription guidance](docs/license-authorization.en.md) for user actions and status information.
- **When loading Markdown images or formulas**, Open requires an eligible resource token in the original request. A token found only in typed code blocks, inline backticks, `!!literal!!`, a link destination or tooltip, or standalone URL text does not authorize implicit loading. Existing Core rendering behavior stays intact; this check does not add formula rendering to untyped backtick fences. An eligible source target may still be reused at another output position, because output labels and positions are not bound to a particular source occurrence.
- **When clicking based on recognition results**, the target window is checked again before the click, reducing the risk of stale coordinates causing an unintended action in another application.

In simple terms:

**Windows restricts what the closed-source component can do on its own; the host components restrict what its returned results can be used to do.**

Together, these two layers reduce the risk of the closed-source component reading private data, performing operations, or sending private data without authorization.

For implicit Markdown loading, an address appearing somewhere in the original text is not sufficient by itself. Only source tokens that are active under the existing renderer rules authorize the load; tokens located only in typed code, inline backticks, `!!literal!!`, link destinations/tooltips, or standalone URL text are excluded. Formula loading uses normalized LaTeX derived from eligible original source text and accepts no new Core-authored formula text. Open downloads remote raster images without following HTTP redirects. The existing Open MathJax path rejects SVG with external references. The current validation binds eligible target values, not the output label or position, so Core may reuse a valid target elsewhere in its display.

## Do these restrictions mean FastGoTo cannot access files or the network at all?

No.

These sandbox restrictions primarily apply to the closed-source process, `FastGoToCore.exe`.

The FastGoTo main application and scripts explicitly run by the user still need to perform many normal functions, such as reading files, using the clipboard, taking screenshots, accessing the network, launching programs, and automating other applications.

The distinction is:

**Code that genuinely needs these permissions is kept in the host components wherever possible, so its behavior can be inspected. The closed-source computation component is kept from receiving permissions it does not need wherever possible.**

These measures reduce the closed-source component's direct access to private data, but they cannot guarantee the absence of all software vulnerabilities, operating-system vulnerabilities, or indirect data-leakage paths.

FastGoTo does not claim to be "absolutely secure." Instead, it aims to provide security boundaries that **can be inspected, verified, and challenged**.

## How can I check this myself or with AI?

Start with the [user verification request](docs/privacy-verification-request.en.md), or read [live-process inspection](docs/privacy-ai-checks.md) and the [specialized test checklist](docs/privacy-test-environments.md).

This host repository maintains the user-facing guides, cases and applicable synthetic sandbox reference sources. They do not require private Core source or the internal test project. Inspect the current process first, and authorize active controlled tests separately; a recreated environment does not establish the state of the running Core.

Internal regression runners, instrumentation, test-environment construction and historical acceptance reports remain in the private test project. These user verification materials do not include product ciphertext handling, encryption or subscription-authorization design.
