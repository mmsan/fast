# FastGoTo inventory device protocol (FGI1)

The Host is the controller. A compatible ESP32 must implement this protocol in firmware. A stock ESP32, an anonymous USB serial adapter or an existing generic MQTT client will not automatically behave as an inventory device. No firmware, driver installer, broker daemon or credential provisioning service is bundled here.

## User workflow

1. Use a controller with a stable device key and a matching printed or displayed ID. For BLE, first pair with the peripheral in Windows.
2. Open the inventory manager. It requests discovery for 45 seconds. Check the displayed device ID against the physical label, enable local pairing on that unit and select the candidate in FastGoTo.
3. A bound controller owns its item codes. Store an object on the controller or request storage from the manager. Once an actual receipt arrives, assign a name and quantity to the pending item. Keep the hardware code when moving it inside the same cabinet.
4. A pick issues a steady light request. A temporary identification request flashes for three seconds without changing the pick or quantity. A successful physical action must be confirmed to affect local stock. Manual withdrawal is also possible offline. Disconnection discards any assertion that a lamp is still on.

## Routing

Each short transaction consists of a challenge followed by at most one authenticated command on that transport. Unpaired discovery stops after the challenge. For each device the Host uses the first available verified route in this order. An uncertain operation is **never replayed** on a fallback route.

| Order | Link | Firmware requirements |
| --- | --- | --- |
| 1 | USB CDC | Dedicated single-function CDC port with a valid Espressif VID 303A assignment, an appropriate assigned PID and USB serial string equal to the device ID. Windows must expose the corresponding single-function PnP instance and COM port. 115200 8N1, no flow control, no DTR requirement. UTF-8 JSON followed by LF, no banner or debug output on the control port. |
| 2 | Wi-Fi WebSocket | Fixed `ws://<peer>:38947/items/v1`. One JSON text message per frame of the application protocol. |
| 3 | Wi-Fi MQTT | Local MQTT 3.1.1 listener on that same peer at TCP 38948, clean sessions, no authentication negotiation, only the specific inventory topics described below. |
| 4 | Wi-Fi HTTP | JSON POST to `http://<peer>:38947/items/v1`, HTTP 200 and the exact response frame. Challenge valid across requests until spent or expired. |
| 5 | BLE | Windows-paired GATT peripheral, product-specific service and characteristics below. |

The manager and the command catalog receive the link class USB, Wi-Fi or BLE. There is no configurable host, COM path, URL, raw payload or arbitrary TCP command. A dedicated USB serial descriptor prevents scanning unrelated ports. Unmodified USB-to-UART bridge serial numbers and generic composite debug interfaces do not opt in.

LAN discovery sends a signed-response challenge to the subnet broadcast on UDP 38947 from an ephemeral IPv4 port on an active RFC 1918 Ethernet or Wi-Fi interface. Respond promptly by unicast from UDP 38947 to the requesting endpoint. The Host uses the observed source IP, never a device-provided URL. Each supported LAN protocol may send one signed reply. IP isolation or blocked broadcasts prevent LAN discovery. Enable only the desired transports on the device.

MQTT uses a fresh 23-character alphanumeric client ID per connection. The Host subscribes at QoS 0 to `fgi/1/<id>/replies/<clientId>` and publishes to `fgi/1/<id>/requests/<clientId>`. Each JSON message fits in one PUBLISH. Require QoS 0, DUP=0, RETAIN=0 and no cached replies. The device must correlate each request topic with the matching response suffix. No shared external broker, username, password, wildcard subscription by the Host, or independent broker discovery is used. See [MQTT 3.1.1](https://docs.oasis-open.org/mqtt/mqtt/v3.1.1/os/mqtt-v3.1.1-os.html).

BLE uses encrypted ATT access on the service `af477bf0-f744-4a99-a88b-3d8dcae40801`. The request characteristic ending in `0802` accepts a write with response. The reply characteristic ending in `0803` must return the corresponding complete current value on the next uncached read. Support long writes/reads or a negotiated MTU sufficient for these frames. The Host uses Windows' paired-service interface and does not prompt for or force OS pairing.

By default a known controller is checked about every 3.5 seconds. Unseen routes expire after 9.5 seconds or on a failed exchange. A new availability epoch is issued when all routes were lost. Host operations have a 1.9 second transport budget, with a two-second caller wait. Native driver calls can finish later. Query current state after an uncertain write instead of resubmitting it.

## Signed frames

Each frame is a JSON array of ASCII strings, maximum 512 UTF-8 bytes excluding serial LF. Each nonempty field consists of characters from ASCII 33 through 126. Use the exact strings below. Emit compact JSON. All base64 fields use standard padded base64 without line breaks.

- `K` and `H` are the controller's and Host's public P-256 keys, respectively, encoded as base64 of 32-byte big-endian X followed by 32-byte big-endian Y.
- `id` is uppercase `FGT-` followed by the first 24 lowercase hex characters of SHA-256 over the decoded K bytes. It is the same through all transports. Use a separate stable key per device.
- `R` and `N` are fresh random 16-byte values in lowercase hexadecimal. R is generated by the Host, N by the device. On the device, retain each live challenge for the current transport only, reject expired values, and atomically consume a challenge once before any side effect. Handle concurrent independent discovery/command exchanges.
- `name` is base64 of a 1–32 character UTF-8 device display name (letters, digits, spaces, dots, hyphens, underscores). `code` and `receipt` are opaque, case-sensitive strings of 1–64 ASCII letters, digits or `_.:-`, or empty when inapplicable.
- Each signature is ECDSA P-256 with SHA-256, base64 of the 64-byte IEEE P1363 form (32-byte r followed by 32-byte s). The input is UTF-8 of the unsigned array fields joined by single LF bytes with no trailing LF. The final response additionally appends LF and the exact base64 command signature before signing. Never sign serialized JSON or the quoted form of fields.

| Step | Frame |
| --- | --- |
| LAN discovery | `["FGI1","discover",R]` |
| Signed LAN advertisement | `["FGI1",transport,R,K,sourceIPv4,deviceSignature]` where transport is one of `ws`, `mqtt`, `http` |
| Fresh challenge | `["FGI1","hello",R]` |
| Signed peer proof | `["FGI1","hello",R,K,name,N,deviceSignature]` |
| Signed command | `["FGI1",action,R,N,id,H,code,duration,receipt,hostSignature]` |
| Signed success | `["FGI1","ok",R,code,receipt,deviceSignature]` |

For error or rejection, do not return a successful response. Any invalid shape or signature, rejection or timeout is unconfirmed. Never place a label, image, quantity, personal information, credential or private key inside a hardware code.

| Action | Command and receipt rules |
| --- | --- |
| `pair` | Require an explicit local button gesture or equivalent physical confirmation and verify the host signature before accepting the exact H. On repeat enrollment with the same H an acknowledgement can confirm the existing binding. Never silently replace a bound key. |
| `status` | Return an empty code and receipt, or the oldest unacknowledged durable pair of code and receipt. |
| `store` | Accept one physical storage request. The immediate success acknowledges acceptance only. Queue the eventual code and unique receipt for status delivery, just as with a physical store event. |
| `received` | Host acknowledges the exact code plus receipt after the inventory commit. Retire only that pair. Treat a duplicate acknowledgement as idempotent. |
| `locate` | Enable the steady light for this code, without extinguishing other selected codes. |
| `flash` | Temporarily identify this code for duration `"3000"` ms. Repeated clicks restart the timer. The controller owns expiry and restores the underlying steady state even without a connection. A later stop must override this timer. |
| `stop` | Clear only this code's steady and temporary light. |

The duration is the string `"0"` except for flash. Only locate, flash, stop and received send a code. Only received sends a receipt. Only status can return nonempty code and receipt fields. Verify all commands with the enrolled H and reject all operations other than pairing from an unknown host. Use safe hardware expiry on disconnect.

A lost response to received may lead to another status report of an already committed code. Registration is idempotent by device ID and code. Never reuse a code for a different item while an old receipt is pending. A lost pair acknowledgement leaves the same Host key reserved for an explicit retry. Protected pairing metadata and keys are local to the Host's current Windows user (DPAPI in the existing protected SQLite storage). Deleting an inventory record does not reset device trust.

The Host and controller sign commands and replies. LAN and USB traffic is **unencrypted** and includes the device display name, opaque item codes, identities and correlation data. Use a trusted local network or a direct cable. Keep these endpoints off the public Internet.

