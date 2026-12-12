# Hexo content-source recovery

The production entry is **Settings → Folders → Restore legacy Hexo**. It is a
native Host action with confirmation, not a Node/browser RPC operation. First
disable the private provider using its ordinary configuration form and wait for
withdrawal. Leave its configuration row and overrides in place.

The Host binds the action to the current general-settings revision, the
provider's configuration revision, its protected identity/root, and the protected
configuration digest. The fixed Hexo identity must be disabled in the registered
private application. Active sources, pending builders, identity repair, stale
revisions or unavailable protected settings reject recovery. A temporary fence
denies new Hexo source work; it does not grant execution or change sandbox rights.

Recovery clears only the adoption flag and increments the settings revision. The
retained legacy folder/URLs and every unrelated current setting are preserved;
private provider overrides and credentials are not rewritten. The settings change
and pending recovery receipt commit in one SQLite transaction. Then the Host
reloads the legacy notes and persists/read-verifies completion. Settings edits are
disabled in that editor while the action is running.

On interruption, keep the provider disabled and press the same recovery button
again. A fresh confirmation can resume the persisted operation without rewriting
the already committed settings. Concurrent edits require a fresh plan and are
preserved. Replaying the completed operation does not increment the revision or
repeat its effects. Do not edit SQLite, restore the entire database, delete old
keys, or use a test endpoint as a recovery workaround.

For binary rollback, finish recovery under the new Host first, then stop the
approved Host/Node/watch instances and restore the paired Host/Broker/Contracts/
Core/runtime file set. File rollback alone is not data recovery.

## Persistent receipt contract

`settings:hexo-rollback:v1` is an additional `store_strings` protected BLOB. It uses
Windows DPAPI `CurrentUser` with UTF-8 entropy
`Fast.Hexo.Rollback.Journal.v1`. Its bounded JSON version 1 records the operation
ID, before/committed/completed revisions, a SHA-256 hash of the three retained
values at commit, and completion state. It contains no plaintext paths or keys.
Only the latest operation is retained; older stale requests fail revision checks.

This record is separate from the existing settings envelope. Existing settings,
authorization, vault, password KDF and content-encryption formats are unchanged.
Preserve this version's read path and entropy; future changes need a new version
and recovery path. DPAPI failure or an invalid receipt fails closed without
discarding it. Backups must respect its account/machine recovery requirements.

## Bounded initial registration recovery

Content-source startup retries only a versioned metadata publication, never its
provider callback or an open/edit item action. A publication keeps the same
script/source/version/items payload and has at most three attempts, with 250 ms
and 750 ms backoff. Retry requires a fixed temporary registration code:
`CONTENT_CATALOG_CHANGED`, `CONTENT_REGISTRATION_NOT_READY`,
`CONTENT_REGISTRATION_TIMEOUT`, `CONTENT_REGISTRATION_UNAVAILABLE`, or
`CONTENT_REGISTRATION_TRANSPORT_UNAVAILABLE`.

Every attempt and acknowledgement revalidates the authenticated session,
configuration generation, admitted source snapshot/hash, current source ownership
and job cancellation. An old Host session cannot be borrowed by a new attempt.
Cancellation or disable stops backoff; a late acknowledgement remains subject to
normal ownership checks and versioned cleanup. The job remains in loading state
while its first snapshot is recovering, so the scanner is not prematurely closed.

Unknown failures, invalid metadata, Core validation failures, authorization,
protected-state errors and unknown commit outcomes are not retried. Cleanup and
withdrawal do not use the publication retry budget. Exhausting the finite budget
still fails closed; it does not create polling, resurrect a disabled source or
silently register an empty fallback. Existing lifecycle invalidation performs a
fresh admitted start after a Host/session replacement.

The Host logs `registerContentItems` with fixed phases `content-admission`,
`content-build`, `content-publish`, or `content-ack`. Error categories distinguish
catalog churn, not-ready, timeout, unavailable, cancellation, Core failure,
invalid metadata, I/O failure and other internal failure. No exception message,
request payload, target path, configuration value or capability is logged. Node
preserves these fixed codes/phases only for registration responses.

This change addresses recovery after classified transient failures. The original
20:54:47 bridge exception was mapped to a generic code before these diagnostics
existed; its internal cause remains unproven. Nothing here changes settings,
authorization, credential storage, encryption formats or the Core process boundary.


## Full normal Node entry isolation evidence (2026-10-16)

The final candidate passed all 19 Windows Debug regression checks and a separate
100-item actual Host/Node/Core RPC suite. The normal Node fast.js entry body,
configuration lifecycle, admitted provider loading and readiness subscriptions
were exercised with 145 synthetic Markdown files, one retained Node process,
four actual isolated Host processes and three Host replacements. No manual
feature refresh, provider main call or readiness setter drove this test.

Each round retained 145 content catalog members and bindings. A fixed synthetic
query matched exactly once both before and after adding an ordinary command and
rebuilding indexes. Two rounds injected respectively one and two classified
catalog-change failures in the guarded test path; publication recovered within
the three-attempt limit without duplicate items or item actions.

The Host uses the existing protected ContentAcceptance harness. A separate
explicit runtimeLifecycleAcceptance flag admits only the three lifecycle bus
topics and narrowly validated Node lifecycle notifications; other RPC effects
remain denied. Test-only foreground context is a pure synthetic DTO, not an
acquisition of the actual desktop. Per-Host synthetic SQLite state is copied
using online backup into new protected test roots; no real database is read.
These facts limit coverage: this is normal Node startup with an isolated Host
harness, not full real desktop startup or a real blog acceptance test.

Diagnostics contain fixed event/code/phase values, bounded numeric counts and
at most eight trusted method metadata frames. They omit exception messages,
article paths, query strings, configuration values and credentials. An initial
query fixture failed because it lacked a foreground context; fixing that
fixture restored both pre-refresh and post-refresh matches. No production
query filter, sorting implementation or private Core source was changed.

The original generic HOST_BRIDGE_UNAVAILABLE exception remains unexplained.
Controlled catalog-change injection proves recovery only for its classified
temporary failure category. This isolated candidate has not been merged or
deployed; it requires a coordinated Host plus six-runtime-file activation plan.

## 2026-10-17 host-init 实现与本机激活

内容源移至 host-init，按已认证 Host 会话创建与清理。普通 node-init 的未变注册在重新验证后恢复，不再靠重跑 main 来恢复。完整语义和未部署边界见 [host-init](host-init.md)。有限元数据发布重试仍保留；旧会话不得借新会话重试。


## 本机激活状态（2026-10-17）

Host、配套 runtime 与私有 Hexo 路径移动已在本机完成，真实注册、代表笔记搜索/打开/F2、索引刷新及同 Node 的 Host 重启恢复验证通过。此前隔离候选段落属于历史记录，不表示本机仍未安装。仅抽验一个真实动作目标；其他个人流程与通用发行包仍有各自验收边界。官网由云端任务维护，本机激活不表示官网已发布；旧泛化桥接异常根因仍未查明。
