# Returned-content validation cases

[中文](host-output.zh-CN.md) | English

Use this optional application-boundary check alongside [Windows sandbox inspection](../privacy-ai-checks.md) to see how the open host handles synthetic results. The check does not inspect Core internals, product ciphertext, or subscription authorization.

Obtain authorization before loading reviewed open Broker/Contracts DLLs as **test subjects** in a disposable process. Match their version to the source. Independently choose expected results; do not run the private regression suite or use its verdict as evidence.

## Use the current response model

Review [MarkdownContract.cs](../../FastContracts/MarkdownContract.cs), [MarkdownDocument.cs](../../FastContracts/MarkdownDocument.cs), [MarkdownOutput.cs](../../FastBroker/MarkdownOutput.cs) and [CoreClient.Markdown.cs](../../FastBroker/CoreClient.Markdown.cs).

Prepare the original request through the same public preparation rules. Construct a bounded `MarkdownResponse.Document` semantic tree with correct metadata. `DisplayText` is generated open-side after validation, not trusted Core-supplied display XAML. Old examples that put raw XAML in `MarkdownResponse.Text` are not valid positive controls for the current model.

| Case | Expected boundary |
| --- | --- |
| Synthetic plain text | Accepted by the current validator. |
| Link present in the original request | Accepted with matching target metadata. |
| Eligible original image | Accepted with matching name, target and metadata. |
| New link host, added path or query | Rejected when not authorized by the original request. |
| New image address | Rejected when not authorized by eligible original resource syntax. |
| Invalid node kind, unsupported display structure or inconsistent metadata | Rejected before WPF construction. |
| Attempt to supply arbitrary XAML objects, handlers or bindings through the wire model | No path to arbitrary display execution; review serialization and the fixed writer, not just a parser rejection. |

For implicit resources, mere occurrence of an address in text is insufficient. Tokens only in typed code blocks, inline backticks, `!!literal!!`, link destinations/tooltips or standalone URL text do not authorize implicit loading. Eligible targets may be reused at other display positions; current checks do not bind each target to one output label or source occurrence.

[MarkdownFormulaInput.cs](../../FastBroker/MarkdownFormulaInput.cs) keeps eligible original TeX open-side, sends opaque image slots through Core, restores locally and validates again. Check both stages and the final resource path. Do not use old raw-XAML or Core-authored formula fixtures as valid current responses.

A rejection counts only if it is the expected validation failure, such as `InvalidDataException` at the intended boundary. Reflection/assembly-load failures, missing dependencies, malformed positive fixtures and unrelated exceptions invalidate the case.

## Validation to WPF construction

In a separate authorized STA process, use inbox WPF assemblies (`PresentationFramework`, `PresentationCore`, `WindowsBase`, `System.Xaml`) and reviewed matching Broker/Contracts. Parse only accepted, synthetic text/link `DisplayText` with `XamlReader.Parse`.

- Plain text must become a `FlowDocument`.
- A synthetic original link must produce exactly the expected `Hyperlink.NavigateUri`.
- Negative cases must be rejected by validation before parsing, not merely cause a parser failure.
- Do not click or fetch a link, load remote images, run scripts or load the private executable.

These checks do not establish that every production IPC/display caller reaches validation. Trace [MarkdownRenderer.cs](../../fast/MarkdownRenderer.cs), actual callers, resource downloads, redirect handling and SVG checks separately. Do not claim full end-to-end coverage from a standalone validator.

The former `OutputGuards.cs.txt` and `WpfConstruction.cs.txt` examples target an obsolete raw-XAML response model. Their useful case intent is retained here; they are not presented as current runnable user tools. Write current fixtures against the inspected version and retain fresh results.
