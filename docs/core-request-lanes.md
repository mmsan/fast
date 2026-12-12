# Host/Core request lanes

Host and Core share one sandboxed process and the existing inherited request/reply pipes. Independent operations have separate bounded admission and Core workers. A slow computation on one lane does not reserve another lane's execution slot.

| Lane | Operations | Ordering retained |
| --- | --- | --- |
| Ordinary | Search, ordinary catalog/model/pinyin operations, protected data, license and script authorization, metered hotkey execution and script groups, Ping | Catalog state, replay and licensing transitions remain serialized. |
| Layout | WindowLayout | One layout calculation at a time. |
| Markdown | Markdown | One document calculation at a time, independent of layout. |
| OCR | Ocr | One request on its dedicated STA worker; large screen captures use up to four cached independent OCR engines within that request. |
| Image | ImageRecognition | Up to four matching requests on four dedicated STA workers; request-owned image handles. |
| Catalog build | CommandCatalog prepare/warm | One low-priority STA builder; existing revision, cancellation and publication checks. |
| Input | CommandConditions, ExecutionPreparation, TemplateSelection, InputPositions, InputSteps, hotkey registration (`Trigger < 0`) | Request-local decisions; actual hotkey execution remains on Ordinary. |

`FastContracts/ProtocolFrame.GetLane` defines routing for both `CoreSession` admission and the Core dispatcher. Image permits four in-flight requests; each other lane permits one, with ten total. Excess lane admission is a protocol failure, not an unbounded queue. Host image callers wait on a four-permit semaphore before creating shared sections; other Host callers serialize within their lane. The Host capture entry points also reserve one of four permits before allocating screen/template bitmaps. Request IDs retain wire order; replies may complete out of order and must match both ID and operation.

`CoreClient.CallIndependent` uses only a fully initialized, capability-checked session after startup. Startup/recovery still uses the ordinary gate. It rejects completion from a replaced or closed session, revokes image sections in `finally`, and closes only its captured failed session. Shutdown marks admission closed, drains all four image permits, and takes the other lane locks before releasing session resources. Concurrent shutdown calls serialize their image drain; request-owned sections are revoked and disposed before their permits return. Catalog construction no longer takes the OCR lock.

The capability handshake is `request-lanes/3`, with wire version 23 unchanged. Matching Host/Broker/Contracts/Core packages are required. Older lane implementations must fail startup rather than silently accepting incompatible concurrency.

OCR capture and file/PNG decoding use `CoreClient.ReserveOcr()` before allocating image pixels. The reservation uses the same reentrant gate as recognition and shutdown, so an occupied OCR lane holds no additional captured/decoded image from waiting callers. Reservations stay on the same synchronous thread and release on success, cancellation after admission, or acquisition failure; screen preview runs after release. Already received compressed PNG bytes and caller-owned bitmaps are outside this allocation guarantee. One OCR request may still use up to four internal slice engines.

## Channel design rule

Independent Host/Core work must not share a serialized execution slot merely to reuse a channel. Use bounded independent workers, and introduce separate authenticated physical channels when shared transport can cause head-of-line blocking that compromises required latency or throughput. Preserve request/session identity, operation authority, response validation, resource revocation and shutdown draining for every channel. Image pixels currently travel through request-scoped shared memory, so four image execution slots reuse only the descriptor/reply transport; this does not establish physical transport isolation.

## Scope and remaining waits

- These are logical execution channels, not additional OS pipes. Whole frames still serialize on each pipe, and reply/diagnostic writes retain their atomic output lock. A large frame or stalled pipe can delay transport for all lanes; timeout still invalidates the shared session.
- Ordinary searches, catalog changes and authorization retain their shared-state order. Splitting these without separating their state would risk stale catalogs or incorrect licensing transitions.
- Ordinary interactive search still invokes `SearchCoreInternal` synchronously on the WPF dispatcher after debounce. Its UI predicates and command mutations need a separate capture/compute/apply design before moving it off-thread. Lane isolation does not make that UI call asynchronous or guarantee zero UI latency.
- Concurrent OCR, image matching and indexing can contend for CPU/memory despite independent admission. No unbounded workers or additional Core processes are created.
- Screen captures provide the selected monitor's physical width/height. When both capture dimensions exceed a third of that monitor, Core uses `ceil(4 * captureArea / screenArea)` horizontal strips, clamped to 2-4. Each strip retains the full width; adjacent strips overlap by about a sixth of the nominal strip height. Crops come from one captured bitmap, inference uses a separate engine per strip, and spatial merging prefers boxes further from cut edges before confidence, then restores top-to-bottom order. File/clipboard OCR and smaller captures keep the single-engine path and existing bounded box-limit recovery. Engine instances are initialized lazily. The first engine initializes before strip workers to bootstrap the native library; missing extra engines initialize concurrently on their respective strip workers, which then recognize immediately. Only the first engine stays resident; extra engines are disposed after ten seconds without an OCR request in progress, measured from the last completed request (including failures). New requests postpone cleanup, and release shares the request lock. Parallel OCR after idle release must initialize those extra engines again; native allocators may retain some freed memory. No new acquisition or execution authority crosses the boundary.

## Verification

`../fast-core/tests/host/tools/check-core-request-lanes.ps1` compiles the actual extracted Core dispatcher and uses built Broker/Contracts assemblies. It checks lane isolation with held requests, duplicate admission, four simultaneously held image workers, fifth-image rejection at dispatcher and session boundaries, reversed same-operation replies, operation-error propagation, mismatched replies, timeout propagation, ordinary-gate bypass and replacement-session safety (including image calls). It is a deterministic synthetic concurrency check, not a deployed UI latency measurement.

Run the normal Debug build and private regression entry point as well. `check-core-error-display.ps1 -CoreRoot <matching Core output>` separately checks real sandbox startup, capability negotiation and error replies. Do not substitute historical application binaries or bypass stale test-overlay checks to claim full application acceptance.

Image matching optimization checks: `../fast-core/tests/host/tools/check-image-matching.ps1` compares the previous conversion/scanning path with the optimized path across modes and color settings. `../fast-core/tools/vision-core-probe/RunVisionCoreProbe.ps1 -Mode matching -FreshSession` checks eight concurrent callers against the real sandboxed Core, serial/concurrent result equality and unchanged input images, and reports batch timings. Synthetic timings are not a guarantee for desktop workloads.
