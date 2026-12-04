# On-demand formula renderer

The Host handles formula presentation. Core's Markdown parsing, sandbox, matching, and ranking remain unchanged. MathJax-node 2.1.1, jsdom 11.12.0 and MathJax 2.7.9 form a single optional Formula component, delivered via two signed ZIP files, `formula-runtime-1.zip` and `formula-runtime-2.zip`.

## Packaging and trust

`tools/build-node-payload.ps1` derives the exact dependency closure from the existing production lock. The reviewed closure contains 100 package instances: 75 are formula-only and leave `js-dependencies.zip`; 25 also serve other features and remain in the base package. The isolated extension includes those shared instances as well, preserving Node's normal nearest-package resolution without changing global `NODE_PATH` or installing npm packages on the client. Versions, nested dependency paths, jsdom/cssstyle behavior, MathJax Safe.js, Gyre-Termes and the existing packed-resource substitutions stay intact.

The schema-5 release contains a separate `formulaRuntime` descriptor with `version`, the ordered two-element `archives` array, `cacheKey`, and `files`. Each archive signs `path`, `asset`, `assetVersion`, `size`, and `sha256`; the two paths are fixed in the order above. Each member signs its unchanged `node_modules/...` path, size and exact owning archive, without a `source` alias. Both ZIPs restore into one Formula root. They remain outside the six mandatory archives and `InstallManifest.DownloadFiles`. A new install, normal update, startup and update-health check do not download or expand them. The publisher retains complete provenance hashes; the public member inventory carries only six fixed package/load entry hashes. Clients authenticate both transports and selectively rehash those entries, without an expanded-file hash sweep. The descriptor rejects binaries, traversal, duplicate or conflicting paths, unused parts and oversized inventories. The combined compressed bound is 64 MiB; the combined expanded bound is 256 MiB and 10,000 files, with at most 32 MiB per member.

The builder sorts all full Formula member paths with `StringComparer.Ordinal`; zero-based even indexes belong to part 1 and odd indexes to part 2. Splitting changes transport ownership only: normal nearest-module paths, contents and licenses stay intact. The Node inventory contains three mandatory ZIPs plus these two optional ZIPs, and its archive-member lists retain the publisher-relative `formula-runtime/node_modules/...` paths.

`cacheKey` is the lowercase SHA-256 of these ASCII bytes, using real LF separators and no final LF:

```text
formula-runtime-split-v1
formula-runtime-1.zip:<part-1-sha256>
formula-runtime-2.zip:<part-2-sha256>
```

The new Host continues to read the legacy `{version, archive, files}` descriptor and its existing archive-hash cache/seed layout. The new form requires both `archives` and `cacheKey`, and forbids an `archive` property; its cache key must match recomputation. Legacy member rows retain their original shape. Older clients reject the new descriptor, so split releases require a matching Host/bootstrap. The first split creates new transport assets; later releases retain each part's previous `assetVersion` only when that exact part's bytes match.

The existing embedded RSA public key authenticates raw metadata before any descriptor is consumed. An invalid or incomplete signed installation/diagnostic marker cannot switch to an arbitrary local renderer. RSA release signatures and Windows Authenticode remain separate.

The reviewed recipe replaces pn 1.1.0's four deprecated `fs.*_OK` property reads with the identical `fs.constants.*_OK` values, bound to the original wrapper hash. This prevents its Node 24 deprecation stack from appearing as an application error; runtime warnings and errors remain enabled.

## First use and cache

`MarkdownRenderer` returns the Markdown body immediately with the existing `loading_dots` animation at each formula position. `F.handleDocment` binds those slots to the actual `FlowDocument`; only a loaded formula document starts background cache verification or signed download/preparation. There is no component popup, modal wait or nested dispatcher frame. Concurrent documents share preparation. When ready, the Host renders through the existing Node request and replaces the same document's loading slots with validated images, without rerunning its command, reparsing unrelated content or restarting Node.

Loading slots use a zero-padding standard `Label` with the existing three-dot template and a localized fixed accessibility name. UI automation can distinguish a current document's preparation labels from its final images; retained historical previews must not be counted as the current document. The label contains no formula payload.

An unloaded/replaced document cancels its wait and cannot receive a late result; preparation is canceled when no waiting document remains. A new document may retry only after canceled work finishes cleanup. Failures keep the source formula and offer an inline retry, with no automatic retry loop. The existing three-second Markdown budget and five-second Node-response window remain finite; download/preparation is outside both. Popup/result sizing is refreshed after slot replacement, preserving the owning view and other document content.

The fixed cache is `%LOCALAPPDATA%/FastGoTo/RuntimeComponents/Formula/<cacheKey>`, with the legacy archive hash retained as the legacy key. The Host retains no-follow directory and regular single-link file handles, checks ownership/ACLs, exact inventory and sizes, and authenticates every archive and the critical entries. Retained newly written members use `FileShare.Read`: Node must be able to read them while the Host holds the lease; `FileShare.None` causes `EBUSY` during module loading. Write/delete sharing stays disabled. Readiness is written after both parts finish extraction; interrupted download/receipt state is recoverable only within that exact signed component. Unknown entries are rejected and preserved. Ordinary user operation needs neither UAC nor writes to Program Files. This user-owned cache does not claim protection against replacement by the same owning user or an administrator.

After preparation, the Host supplies `data.runtimeRoot` through its existing authenticated `mathjax` request. The Node handler lazily loads only the fixed cache's `mathjax-node` entry and never falls back to a global/system renderer for an explicit root. Developer complete runtimes without signed deployment markers retain their local library route. A legacy signed bundled installation is accepted only when its authenticated inventory explicitly declares the six fixed MathJax/jsdom entry points under the installation root; those entries retain the existing scope, size, optional legacy hash and no-follow checks. A split installation without its descriptor cannot take that route. Missing components and rendering failures fall back to source text with bounded operational diagnostics; they do not block startup or reset configuration, identity, authorization or usage.

## Offline diagnostics and release checks

