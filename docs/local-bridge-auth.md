# Local editor and browser bridge authentication

The Windows Host admits local editor processes and the browser native helper before issuing an in-memory, short-lived WebSocket bootstrap. No token needs to be entered by the user. Unauthenticated and older bridge connections fail closed; update Host, runtime and plugins together.

## Windows bootstrap

The Host publishes only discovery metadata at `%LOCALAPPDATA%/FastGoTo/BrowserBridge/Native/bridge-host-v2.json`:

```json
{"version":2,"pipe":"FastGoTo.Bridge.v2.<SID>.<Windows session>","pid":1234,"executable":"C:\\...\\FastGoTo.exe"}
```

This contains no credential. Clients reject reparse points and oversized/malformed metadata, connect only to the named local pipe, and verify its OS-reported server PID and canonical process image against this installation metadata on the same open pipe handle. The discovery metadata and installed Host/plugin files are trusted installation state; this does not defend against an attacker who can replace that state or inject into a trusted process.

The pipe is restricted to the current local user, denies network clients, bounds requests to 16 KiB and deadlines to five seconds. Requests and replies are strict UTF-8 JSON followed by LF. The Host obtains the real pipe-client PID from Windows, checks process/session/creation identity and executable publisher, and never trusts a claimed PID as admission authority. VS Code may use its hidden PowerShell child for the native pipe API; the Host verifies both that system PowerShell image and its actual signed Code extension-host parent.

Editor request: `{version:2,type:"connect",client:"idea"|"vscode"|"visualstudio",clientNonce:<64 lowercase hex>}`. Browser native helper uses `client:"browser:<32-character extension ID>"` and includes the OS-observed `nativePeerPid` owning both native stdio pipe servers; its actual helper image, signed browser ancestor and approved extension are checked. Chromium's direct launch and its system-cmd compatibility launch are supported, but a forged parent PID alone cannot replace the real stdio owner. Native registration is admitted only from the helper child of the currently admitted Node process and carries `{version:2,type:"registerBrowsers",application:<64 hex>,origins:["chrome-extension://<id>/",...]}`. Native registration/manifest files retain no keys.

Successful connection reply: `{version:2,ok:true,client,clientNonce,peerPid,ticket,key,expires,port}`. `ticket` is 32 random bytes in lowercase hex; `key` is 32 bytes in lowercase hex; `expires` is an integer Unix millisecond deadline at most 30 seconds away; `port` is the current admitted Node's actual editor port. No full Node credential is released. Using its current base64 credential capability as the HMAC key, Host and runtime derive the bootstrap key from UTF-8 compact JSON:

`["fast-local-bridge-v2",client,peerPid,ticket,expires]`

Revocation or replacement of the Node credential session invalidates bootstrap keys and closes established bridge sessions. Plugins obtain a fresh bootstrap for each reconnect, without persisting it. Browser policy/settings survive upgrades; stored legacy browser keys are no longer used.

## Availability and recovery

Discovery publication retries once per second after a transient failure instead of leaving admission disabled until Host restart. Descriptor readers in IDEA and VS Code allow atomic replacement while retaining their opened snapshot and the exact pipe-server PID/image checks; Visual Studio already supports replacement. IDEA's transport heartbeat also reconnects when either socket direction is closed, even before a close callback arrives. Browser initialization retries failed storage access without enabling saved-disabled policies, and native bootstrap has a bounded wait with helper disconnection before retry. These changes require the matching Host/plugin builds to be activated; source verification alone does not update running installations.

Host/Node admission and plugin transport reconnection continue while the peer is absent; ordinary absence is not a port-conflict error. Editor application liveness is a separate, on-demand `command.ping`: the initial request has a four-second maximum wait and returns as soon as the reply arrives, with successful results cached for five seconds. Failure or connection invalidation starts silent background recovery. Each retry has an 800 ms maximum wait; the next retry starts one second after completion during the first minute, then two seconds after completion indefinitely. An absent target uses only a timer, without sending a request.

Each target shares one pending probe and one recovery timer. A replacement target can start a fresh probe immediately; obsolete results and timer cleanup cannot change the replacement's state. Recovery also discovers replacement targets without requiring a new user action. These probes never grant authentication, bypass protected configuration readiness, or replay business commands. Retry attempts do not produce repeated logs.

Host background handshakes, liveness/browser-state requests and replaceable notifications treat temporary transport loss as unavailable state, without UI errors or command replay. A background clipboard notification must not rethrow a second user-facing error after the bus has already classified its failure. Commands, authentication failures and other server rejections keep their error reporting. Node/Python startup stdout is not an error channel; stderr and nonzero startup exits remain errors. Editor reconnect warnings and Python subscription transport warnings are recorded once per continuous outage and reset after a confirmed connection/message.

## WebSocket protocol 2

Editor sockets remain local WebSockets; browser sockets use `/ws1` and an exact extension Origin. Each native socket is bound to the admitted editor family; it cannot claim another editor or browser identity. Neither side releases application data before mutual proof succeeds.

1. Client sends `{type:"bridgeHello",protocol:2,client,peerPid,ticket,expires,clientNonce}`.
2. Server sends `{type:"bridgeChallenge",protocol:2,serverNonce,proof}`. Both nonces are independent 32-byte random lowercase hex values.
3. Client verifies the server proof and sends `{type:"bridgeProof",proof}`.
4. Server verifies the client proof and sends encrypted `{type:"bridgeReady"}`. Only then does the client send its existing `bridge.hello`, complete editor state, or browser page messages.

Proofs and directional AES-256-GCM keys are HMAC-SHA256 of the bootstrap key over UTF-8 compact JSON `[purpose,client,peerPid,ticket,expires,clientNonce,serverNonce]`, with purpose `server`, `client`, `serverToClient` or `clientToServer`. Proofs use lowercase hex. Every subsequent JSON application message is an authenticated frame `{type:"bridgeFrame",sequence,ciphertext}`. Sequence starts at one per direction and must increase by exactly one. The 12-byte IV has four zero bytes then the unsigned big-endian 64-bit sequence. AAD is UTF-8 compact JSON `["fast-local-bridge-v2",direction,sequence]`. `ciphertext` is canonical Base64 of ciphertext followed by the 16-byte GCM tag. Directional keys prevent nonce reuse across directions. Plaintext is bounded to 2 MiB, pending handshake/frame queues are bounded, and authentication has a five-second deadline.

Tickets are accepted only once per credential session, within their expiry. Sensitive editor data never appears in handshakes, errors or logs. Existing instance/project/document targeting and sharing/consent checks remain in force after transport authentication. Remote/non-Windows and legacy Bearer-only configurations do not bypass admission.
