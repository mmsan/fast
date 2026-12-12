# Python first-storage script identity

Source implementation and isolated Windows verification completed on 2026-10-11. This does not install the Debug build, restart a service, stamp production scripts, migrate a database, or synchronize configuration-web assets.

## Scope and admission

`fast.py` registers physical functional entries beneath the independently admitted Python project root: `cmd/**/*.py`, `api/**/*.py`, and `clipboard_cmd/**/*.py`. Registration is read-only, uses AST/token comment metadata, and never imports a script. The target is the actual managed entry; caller identity is diagnostic attribution only.

A missing ID may be assigned only on the first script storage call. Python uses the existing `/fastGrpc.Exe/emit` RPC with `RequestCommon.topic = pythonScriptIdentity`. The fixed Exe receiver receives the real `ServerCallContext` before generic reflective dispatch. Ordinary message-bus topics do not obtain this authority.

The Host requires the existing strong authorization header, the admitted credential/generation, a live OS-verified Python process/interpreter/entry, the configured physical root, and bounded request/RPC expiry (at most 10 seconds). No caller-provided root, plain topic name, source hash, path hash, or log metadata is authorization.

## Request and receipt

The JSON envelope contains exactly `version=1`, `operation`, `requestId`, `credential`, `generation`, `authorizationExpiresAt`, `target`, and `edit`. `requestId` is 32 lowercase hexadecimal characters. Operations are `assignMissingPythonScriptIdentity` and `verifyPythonScriptIdentity`. The internal authentication material is held in memory and must not be logged or copied to documentation.

`target` contains `relativePath`, `sourceSha256`, `sourceBase64`, and `sourceFileId`; source bytes are limited to 2 MiB and the JSON request to 4 MiB. Assignment supplies `edit = {offset,text,newId,newToken}`; verification supplies null. The Host independently computes the insertion plan using its embedded fixed stdlib-only Python AST/token probe (`-I -S -B`). The probe does not import project modules or evaluate script initializers.

Success is `{ok:true,version,requestId,generation,result:{committed:true,id,sourceId,relativePath,sourceSha256,sourceFileId}}`. Failure is `{ok:false,error:{code}}`, with sanitized errors. Python confirms matching request/session, physical original object, exact post-insertion bytes, canonical ID and unique functional inventory before opening a database path. A lost commit reply is retried as verification of the same planned ID; a later database failure does not remove a confirmed source ID.

## Protected source change

`PythonScriptIdentitySources` leases canonical root/ancestors and every functional inventory file with writes/deletes denied, checks inventory again before commit, and rejects reparse points, links, read-only/changed/replaced sources, invalid/nil/duplicate IDs and pending identity/trust repairs. Existing credential/configuration ownership checks read presence only; no stored values are returned.

`ConfigurationScriptCopySources.InsertIdentityBytes` is the shared existing bounded NTFS transaction primitive. JavaScript keeps its existing validation callback; Python provides its independently verified plan. The writer inserts on the same verified object under the original handle, preserves BOM/encoding/newlines/header and ACL, and reads back under the protected lease. Unsupported transaction APIs/filesystems fail closed. There is no rename/replacement, unprotected write, weaker sharing lease or fallback.

## Storage and attribution

JS/Python public script storage uses `script_store_records(script_id,name,type,value,expires_at,revision)` and `script_store_revisions(script_id,name,revision)`. Host `F.GetDbClient`/SQLite remain internal global storage; this checkout has no native script-facing C# `f.db` facade. This change does not invent one. Old global rows remain unchanged.

The first managed entry establishes target identity for import and invocation. A nested managed target changes ownership and returns to its caller. JS `runPy` adds an optional minimal `callerIdentity`, but Python uses target metadata; JS replies run the callback in its original captured caller context. Logs carry existing optional `scriptId`/`sourceId` and preserve UI body text. Missing-ID logs never invoke the writer.

Development JS/Python and Host normally use `%LOCALAPPDATA%/FastGoTo/FastGoTo.db`; packaged JS follows the supplied data root, and validated `FAST_DB_PATH` overrides take precedence for isolated runs.

Regression suites and their testing instructions are maintained in the private test workspace.

