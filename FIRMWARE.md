# ESP32 firmware contract — claude-status

This document is self-contained context for building the ESP32 firmware half
of the `claude-status` system. It is intended to be read in a fresh Claude
Code session on a development machine that has ESP-IDF v6.0 installed.

> **If you are a future Claude session reading this:** you do not need
> access to the original design conversation. Everything the firmware needs
> to know is captured below. The authoritative spec is the **Serial wire
> contract** section; other sections are context and suggestions.

---

## 1. System overview

```
 Claude Code  (Linux / macOS / Windows / WSL)
    │
    ▼ lifecycle hooks (stdin JSON)
 emit.py  ─────►  broker.py                (localhost TCP, NDJSON, PUB/SUB)
                        │
                        ▼ SUB subscription
                   ClaudeStatusBridge      (cross-platform tray app,
                                            C# / .NET 10)
                        │
                        ▼ NDJSON over USB-Serial-JTAG @ 115200
                   ESP32-S3               ◄── YOU ARE HERE
                        │
                        ▼ HUB75
                   WaveShare RGB-Matrix-P2.5-64x32
```

The firmware's only job is to:

1. Read NDJSON lines from its USB-Serial-JTAG interface.
2. Maintain a "current state" in memory.
3. Render something visually meaningful on the 64×32 HUB75 matrix based on
   state (and any auxiliary fields, if desired).

The firmware **does not** need to speak back to the host. This is a
unidirectional feed for v1. If logging is needed, emit it on UART0 (the
dev-board's on-chip UART) rather than USB-CDC, so it doesn't interfere with
the incoming data channel.

---

## 2. Hardware assumptions

| Component      | Value                                                 |
|----------------|-------------------------------------------------------|
| MCU            | ESP32-S3 (native USB, USB-Serial-JTAG peripheral)     |
| Panel          | WaveShare RGB-Matrix-P2.5-64x32 (standard HUB75 IDC)  |
| Host transport | USB cable to Windows PC; shows up as a `COM` port     |
| Baud rate      | 115200 (cosmetic for USB-CDC; use it anyway for       |
|                | consistency with the bridge's configured value)       |

HUB75 pinout (standard 16-pin IDC):

```
R1 G1 B1 GND   R2 G2 B2 E
A  B  C  D     CLK LAT OE GND
```

Assign ESP32-S3 GPIOs to these signals per whatever HUB75 library is chosen
(see §6). The E pin is unused on a 32-row panel (1/16 scan) but must still
be connected to a safe GPIO.

### USB-CDC line state and host disconnects

The bridge **does not assert DTR or RTS** on the CDC port. Firmware MUST
NOT depend on these lines being driven — treat them as "don't care."

The bridge also closes its end of the CDC connection when stopped or
restarted (every `bridge restart`, `bridge stop`, install/upgrade cycle,
device unplug, etc.). The firmware MUST be resilient to host
disconnects: a CDC connection close should not wedge the render loop or
brick rendering until a manual device reset.

Recommended firmware behavior on host disconnect:

- Keep rendering the last received frame (default — least surprising
  for quick bridge restarts during dev).
- Optionally, after N seconds of host silence, dim the panel or show a
  small "host gone" glyph in a corner so users can tell stale state
  apart from current state.
- A reconnect (host re-opens the CDC port and starts sending lines
  again) MUST resume normal rendering without requiring a device
  reboot.

---

## 3. Serial wire contract (authoritative)

Each message from host to device is **one UTF-8 JSON object**, terminated
by a single `\n` (0x0A).

Example (as bytes sent on the wire):

```
{"client":"1a","state":"working","event":"UserPromptSubmit","ts":1713648012.14}\n
```

### Fields

| Field             | Type    | Req? | Notes                                           |
|-------------------|---------|------|-------------------------------------------------|
| `state`           | string  | yes  | Lexicon in §4.                                  |
| `client`          | string  | no   | Target client slot (§3.1). Omitting defaults    |
|                   |         |      | to the firmware's lowest-ID full-panel slot,    |
|                   |         |      | which preserves single-panel v1 behavior.       |
| `subagent_count`  | integer | yes  | Number of concurrently-running subagents        |
|                   |         |      | (Agent tool calls) in the pinned session.       |
|                   |         |      | 0 means no subagents.                           |
| `tasks_active`    | integer | yes  | Open tasks (pending + in_progress) in the       |
|                   |         |      | session's plan/todo list. 0 if none tracked.    |
| `tasks_completed` | integer | yes  | Tasks marked completed this session.            |
|                   |         |      | For a "N done of M total" display, compute      |
|                   |         |      | total = active + completed.                     |
| `event`           | string  | no   | Original Claude Code hook event name, or        |
|                   |         |      | `"thinking-heuristic"` for bridge-derived       |
|                   |         |      | state. Informational.                           |
| `ts`              | number  | no   | Unix timestamp (seconds, float). Useful for     |
|                   |         |      | animations keyed on "time since last change."   |

The bridge emits a fresh snapshot whenever *any* of `state`,
`subagent_count`, `tasks_active`, or `tasks_completed` changes — so
firmware should re-render on every received line, not only when
`state` itself changes.

**Forward compatibility:** the firmware MUST ignore unknown fields. Treat
each line independently; do not accumulate state across lines based on
"was this field present last time?"

**Malformed lines:** if a line fails to parse as JSON or lacks a valid
`state`, drop it silently. Do not crash, do not block subsequent lines.

**Rate:** expect bursts of a few lines per second during active Claude
sessions, with long idle periods in between. Buffer input to accommodate.

---

## 3.1 Addressing and multi-panel operation

A single firmware instance may drive one or more chained HUB75 panels as
a single logical framebuffer (e.g., two 64×32 panels chained → 128×32).
Each physical panel can render a **full-panel client** or be split
vertically into **two half-panel clients**.

### Client slot IDs

Client slot IDs are strings with the form `<N>[a|b]`:

- `N` (decimal integer, 1-indexed) — physical panel index. For a single
  firmware instance, panels are indexed from `first_id` to
  `first_id + panel_count - 1`, left-to-right in the chain.
- `a` / `b` suffix (optional) — half-panel selector. `a` is the left half
  (columns `0..31` within that panel), `b` is the right half (`32..63`).
- No suffix — the entire 64×32 panel.

Examples: `"1"`, `"1a"`, `"1b"`, `"2"`, `"2a"`, `"2b"`.

### Conflict rules (mutual exclusion per region)

Full-panel and half-panel slots on the same panel are **mutually
exclusive**, last-activity-wins per region:

- A line targeting `"1"` wipes any pinned `"1a"` and `"1b"` state; the
  full 64×32 area is redrawn from the `"1"` snapshot.
- A line targeting `"1a"` wipes any pinned `"1"` state; `"1a"` renders
  into its 32×32 half. If `"1b"` had no prior snapshot it renders as a
  dim "unpinned" placeholder (a single "·" glyph), so the user sees that
  the half is free to claim.
- A well-behaved bridge never mixes `"1"` and `"1a"`/`"1b"` streams in
  practice, but the firmware MUST tolerate the switch without crashing.

### Legacy / unaddressed lines

A line with no `client` field is interpreted as targeting the firmware's
lowest-ID full-panel slot — i.e., on a single-panel firmware with
`first_id = 1`, a bare `{"state":"working"}` behaves identically to
`{"client":"1","state":"working"}`. This preserves compatibility with
earlier single-panel scripts and test recipes.

### Unknown or out-of-range clients

Lines whose `client` references a slot this firmware doesn't own (e.g.,
`"3a"` when `panel_count=1`, `first_id=1`) are dropped silently. This
lets a single serial bus theoretically address multiple ESPs in the
future without each one crashing on foreign traffic — though v1.2
firmware is still 1-ESP-per-COM-port.

### Default slot policy (v1.3)

The bridge guarantees one of the following holds for every state line
it emits:

- The line carries an explicit `client` field whose slot this firmware
  owns, OR
- The line has no `client` field at all, in which case the firmware
  MUST render it on its lowest-ID full-panel slot (i.e., `first_id`,
  typically `"1"`).

This formalizes the existing legacy-line behavior in §3 above. It's
load-bearing for the new "no route = default slot 1" policy on the
host: a brand-new user with the plugin installed and the bridge
running but no `/claude-status:show` invoked yet will still see their
session light up the first panel.

### Multi-session traffic

Starting with bridge v0.2.0, the host fans out **multiple Claude Code
sessions** to multiple client slots **simultaneously**. The firmware
already supports this via §3.1 (each client slot has independent state
and rendering); the new contract is that the bridge will be sending
interleaved state lines for several `client` values within the same
serial stream. The firmware's per-client mutex / dispatcher logic
already covers this — no changes needed beyond what §3.1 demands.

### Panel layout

Multi-panel setups use a compile-time default of `panel_count=1`,
`first_id=1`. The bridge can reconfigure these at runtime via the
`configure` command (§8), which is cached in NVS so reboots don't blank
the panel while waiting for the bridge to reconnect.

---

## 4. State lexicon (v1.3)

| `state` value  | Meaning                                                 |
|----------------|---------------------------------------------------------|
| `"working"`    | Claude received a prompt and is actively processing    |
|                | (typically tool calls in flight).                       |
| `"thinking"`   | Claude is in a working session but no tool activity    |
|                | has occurred for N seconds (bridge heuristic).          |
|                | Suggest same color family as `working`, different text  |
|                | or glyph (e.g. a meditation icon).                      |
| `"idle"`       | Claude has finished its turn; waiting for next prompt.  |
| `"blocked"`    | Claude is blocked on user input (permission prompt,     |
|                | notification requiring acknowledgment).                 |
| `"compacting"` | Claude Code is compressing the conversation context.    |
|                | Usually a 10–60s pause; worth a distinctive visual      |
|                | (e.g. a slow horizontal sweep) so the user doesn't      |
|                | think the system is frozen.                             |
| `"error"`      | A tool call returned an error. Warrants the loudest     |
|                | visual in your palette (bright red, flashing, etc.).    |

On startup, before any line is received, the firmware should render an
**implicit "unknown"** state (e.g. dim white, a "..." icon, or a connection
glyph) so the user knows the device is alive but not yet connected. Once
the first valid line arrives, switch to the reported state.

### State transition notes

- `thinking` is the bridge's best-guess derived state; it flips back to
  `working` the moment a tool call fires. Don't treat it as a terminal
  state — it's a decoration on top of `working`.
- `compacting` is always bracketed by `PreCompact` / `PostCompact` on
  the bridge side; after compaction the bridge restores whatever state
  was active beforehand (most often `working`).
- `error` is entered by a tool failure but is **not sticky** — the next
  lifecycle event (Stop, UserPromptSubmit, etc.) will transition out of
  it normally. Consider a brief "flash then hold" rendering so the error
  remains visible for a few seconds even if the host moves on quickly.

---

## 5. Suggested firmware structure (ESP-IDF v6.0)

Three FreeRTOS tasks, communicating through a shared state table
protected by a single mutex (contention is negligible at a few
lines/sec, so a single mutex for all client slots is fine).

```c
typedef enum {
    STATUS_UNKNOWN = 0,
    STATUS_IDLE,
    STATUS_WORKING,
    STATUS_THINKING,
    STATUS_BLOCKED,
    STATUS_COMPACTING,
    STATUS_ERROR,
} status_state_t;

typedef struct {
    status_state_t state;
    int64_t        changed_at_us;   // esp_timer_get_time() at last change
    int            subagent_count;  // 0..N concurrent subagents (Agent tool calls)
    int            tasks_active;    // pending + in_progress
    int            tasks_completed; // completed (total = active + completed)
    char           event[32];       // optional: last event name
    bool           pinned;          // false = slot unused / placeholder
} client_snapshot_t;

// Sized for panel_count * 3 slots: per panel, one full + two halves.
// MAX_PANELS is a compile-time cap (4 is generous for v1.2).
client_snapshot_t g_clients[MAX_PANELS * 3];
```

### Task 1 — Serial reader

- Install the USB-Serial-JTAG driver
  (`usb_serial_jtag_driver_install` / ESP-IDF's console component).
- In a loop: read bytes into a line buffer until `\n`, then parse.
- On parse success, update the shared snapshot and notify the render task
  (e.g. via an event group or simply by writing to the shared struct).

### Task 2 — Matrix render

- Drives the HUB75 panel at ~60–120 Hz refresh.
- Reads the shared snapshot each frame.
- Renders state-specific visuals. Suggestions (non-prescriptive):
  - `UNKNOWN`:  slow blue breathing, small "?" glyph
  - `IDLE`:     dim green dot, maybe a clock
  - `WORKING`:  yellow pulse, intensity keyed to `(now - changed_at)`
  - `BLOCKED`:  red with attention icon, maybe a slow blink
- Use `changed_at_us` to drive animations keyed to time-since-state-change
  rather than absolute time, so transitions feel responsive.

### Task 3 (optional) — Diagnostics

- Log to UART0 (the dev-board's non-USB serial) at some useful cadence,
  e.g. state changes or connection events. Never log to USB-CDC, as that
  channel is reserved for incoming host data.

---

## 6. HUB75 driver options for ESP-IDF

As of this writing, the most battle-tested HUB75 driver on ESP32-S3 is
**`mrfaptastic/ESP32-HUB75-MatrixPanel-DMA`**. It's primarily Arduino but
has ESP-IDF-compatible forks / components. Relevant considerations:

- Uses the S3's LCD_CAM peripheral (or I2S parallel on older chips) with
  DMA — frees the CPU for the render task.
- Configure panel dimensions: 64 width × 32 height, 1/16 scan.
- Color depth: typically 8-bit per channel after BCM, good enough for
  smooth animations on a 2.5mm panel.

Other paths a firmware author might explore (unverified, research
independently before committing):

- ESP-IDF native components: search the component registry at
  <https://components.espressif.com/> for "hub75" or "matrix".
- Pure ESP-IDF ports of `mrfaptastic` — several exist on GitHub; quality
  varies, inspect commit history.
- Rolling a custom driver on top of the `esp_lcd` peripheral: possible but
  significant effort; HUB75's row-select / OE latching is not a native
  LCD panel pattern.

Pin assignments should be captured in menuconfig or a `matrix_config.h`
header, not hard-coded, so they can be adjusted to match the physical
wiring.

---

## 7. Testing the firmware without Claude

You do not need to run Claude Code to exercise the firmware. You can
send lines directly into the COM port:

### From a Windows PowerShell (with the device on COM4):

```powershell
$p = [System.IO.Ports.SerialPort]::new('COM4', 115200, 'None', 8, 'One')
$p.NewLine = "`n"
$p.Open()
$p.WriteLine('{"state":"working","event":"test","ts":0}')
Start-Sleep -Seconds 2
$p.WriteLine('{"state":"blocked","event":"test","ts":0}')
Start-Sleep -Seconds 2
$p.WriteLine('{"state":"idle","event":"test","ts":0}')
$p.Close()
```

### From Linux (after the device enumerates as `/dev/ttyACM0` or similar):

```bash
stty -F /dev/ttyACM0 115200 cs8 -cstopb -parenb raw
# v1.2-addressed (explicit client) — full progression with subagents + tasks
echo '{"client":"1","state":"working","subagent_count":0,"tasks_active":0,"tasks_completed":0}' > /dev/ttyACM0
sleep 2
echo '{"client":"1","state":"working","subagent_count":3,"tasks_active":5,"tasks_completed":0}' > /dev/ttyACM0
sleep 2
echo '{"client":"1","state":"working","subagent_count":3,"tasks_active":3,"tasks_completed":2}' > /dev/ttyACM0
sleep 2
echo '{"client":"1","state":"blocked","subagent_count":3,"tasks_active":3,"tasks_completed":2}' > /dev/ttyACM0
sleep 2
echo '{"client":"1","state":"idle","subagent_count":0,"tasks_active":0,"tasks_completed":5}'    > /dev/ttyACM0

# Split-panel demo — two clients on halves of panel 1
echo '{"client":"1a","state":"working","subagent_count":2}' > /dev/ttyACM0
echo '{"client":"1b","state":"thinking","subagent_count":0}' > /dev/ttyACM0
```

### Soak test — random state + count transitions, one client:

```bash
while true; do
  s=$(shuf -n1 -e idle working thinking blocked compacting error)
  c=$(shuf -n1 -e 0 0 0 1 2 3 5)   # weighted toward 0
  echo "{\"client\":\"1\",\"state\":\"$s\",\"subagent_count\":$c,\"ts\":$(date +%s.%N)}" \
    > /dev/ttyACM0
  sleep 1
done
```

### Soak test — two-client split, independent transitions:

```bash
while true; do
  for slot in 1a 1b; do
    s=$(shuf -n1 -e idle working thinking blocked compacting error)
    c=$(shuf -n1 -e 0 0 0 1 2 3 5)
    echo "{\"client\":\"$slot\",\"state\":\"$s\",\"subagent_count\":$c}" > /dev/ttyACM0
  done
  sleep 1
done
```

These are the fastest iteration loops for firmware work: no Claude, no
bridge, no broker — just hand-crafted NDJSON into the serial port. The
single-client soak covers all six states and a plausible range of
subagent counts; the split-panel soak additionally shakes out per-half
rendering, mutex contention, and the "both halves active at once"
layout.

---

## 8. Bidirectional protocol extension (v1.3 – v1.5)

The v1.0 contract (§3) was unidirectional host→device. v1.1 added
PING/PONG and RESYNC for liveness observability. v1.2 added runtime
panel configuration and a user-facing identify command, and generalized
the PONG shape to report multiple client slots. v1.3 adds the `hint`
command for transient cross-session UX overlays. v1.4 adds the **remote
link**: the device can hold an SSH session to a server of the user's
choosing and accept bridges through it, and the bridge provisions that
link over USB (`provision`, `keygen`, `pin_hostkey`, `tunnel_status`).
See "Remote link over SSH (v1.4)" at the end of this section. v1.5 adds
a second remote transport, **MQTT**: device and bridges all dial out to
a broker the user controls, so neither side needs a network path to the
other (`provision` gains an `"mqtt"` object; new `mqtt_status`). See
"Remote link over MQTT (v1.5)".

All of this is **additive** — a v1.0 firmware that ignores unknown
fields remains functional, it just won't answer pings, can't be
reconfigured, and only addresses the default single-panel slot.

### Dispatch rule (device side)

On every incoming line, parse JSON then dispatch by `type`:

| `type` value        | Action                                                    |
|---------------------|-----------------------------------------------------------|
| `"state"`           | Treat `state` / `client` / `event` / `ts` / etc. as a    |
|                     | state update for the addressed client (§3 + §3.1).        |
| `"ping"`            | Respond with a `pong` (see below).                        |
| `"resync"`          | Respond with a spontaneous state for every pinned client. |
| `"identify"`        | Briefly render this ESP's panel IDs and resume (see       |
|                     | below).                                                   |
| `"configure"`       | Apply new panel layout at runtime, ack with `configured`. |
| `"hint"`            | Render a transient overlay on the named client slot       |
|                     | (see "Hints" below). v1.3.                                |
| `"provision"`       | Store Wi-Fi / SSH / MQTT settings for the remote link,    |
|                     | ack with `provisioned`. **USB only.** v1.4; `"mqtt"`      |
|                     | object v1.5.                                              |
| `"keygen"`          | Ensure the device has an SSH identity (create on first    |
|                     | call), reply with `pubkey`. **USB only.** v1.4.           |
| `"pin_hostkey"`     | Record (or clear) the server host-key fingerprint the     |
|                     | device must see, ack with `provisioned`. **USB only.** v1.4. |
| `"tunnel_status"`   | Report Wi-Fi + SSH link state, reply with `tunnel_status`.|
|                     | Any transport. v1.4.                                      |
| `"mqtt_status"`     | Report Wi-Fi + MQTT link state, reply with `mqtt_status`. |
|                     | Any transport. v1.5.                                      |
| *(missing)*         | Legacy fallback: if a `state` field is present, treat as  |
|                     | a v1 state update targeting the default client. Otherwise |
|                     | ignore the line.                                          |
| *(anything else)*   | Ignore. Forward-compat for future types.                  |

### Host → device messages

**PING** — periodic liveness probe, sent by bridge:

```json
{"type":"ping","seq":1234,"ts":1713648012.14}
```

Bridge sends pings every N seconds (default 5s). Each ping carries a
monotonically increasing `seq` so host can pair responses.

**RESYNC** — host asks device to report its current rendering state:

```json
{"type":"resync"}
```

Useful on bridge startup to detect if the device is already displaying
something that differs from the host's view of "current state."

> **Status (v0.3.0):** the bridge does **not** currently emit `resync`.
> The shape is reserved and firmware MAY support it, but doing so isn't
> required for any released bridge version. A device that drops
> `resync` lines silently is fully spec-compliant.

**IDENTIFY** — host asks each ESP to briefly render its panel IDs
large and centered, so the user can verify which physical display is
which after rearranging cables:

```json
{"type":"identify","duration_ms":5000}
```

- `duration_ms` — how long to show the ID. Optional; defaults to `5000`.
  Firmware MUST clamp to `[500, 30000]` so a typo can't wedge the
  display.
- During the identify window the firmware suspends normal state
  rendering and paints each owned panel's ID (e.g., `"1"`, or `"1 2"`
  for a chain) in large glyphs. State updates received during the
  window are applied to the snapshot but not rendered until identify
  ends.
- Bridge typically emits identify only on explicit user request.

**HINT** — host annotates a client slot with a transient warning
overlay. Used for cross-session UX hints that the firmware can render
without affecting the underlying client's normal state rendering.

```json
{"type":"hint","client":"1","kind":"collision","sessions":2}
```

Required fields: `type`, `client`, `kind`. `kind` values defined in v1.3:

| `kind`        | Semantics                                                       |
|---------------|-----------------------------------------------------------------|
| `"collision"` | More than one Claude session is currently routed to this slot. |
|               | Includes a `sessions` integer: how many sessions are active     |
|               | here. Suggested rendering: a small "⚠ N" badge in a corner of   |
|               | the slot, or a barber-pole stripe along one edge — anything     |
|               | visually unambiguous as "this slot is contested, please         |
|               | route one of them away."                                        |
| *(other)*     | Reserved. Firmware MUST ignore unknown `kind` values rather     |
|               | than crash.                                                     |

The bridge re-emits the same `hint` periodically (every few seconds)
while the condition persists, so a missed line during a reboot or
buffer overrun is self-healing. When the underlying condition resolves
(e.g., a session is routed away or goes idle), the bridge stops
emitting hints; the firmware should clear the overlay after roughly
twice the bridge's emit interval if no fresh hint arrives — i.e., on
the order of 5–10 seconds of silence. Underlying state rendering
continues unaffected throughout.

**CONFIGURE** — host reconfigures the panel layout at runtime:

```json
{"type":"configure","panel_count":1,"panel_width":64,"panel_height":32,
 "layout":"horizontal","first_id":1}
```

- `panel_count` (1..4) — chained panels driven by this ESP.
- `panel_width` — must be in the allow-list `{32, 64}`.
- `panel_height` — must be in the allow-list `{16, 32, 64}`.
- `layout` — one of `"horizontal"`, `"vertical"`, `"serpentine"`. Only
  `"horizontal"` is fully exercised in v1.2.
- `first_id` (1..99) — the lowest client ID this ESP owns; the others
  are `first_id..first_id+panel_count-1`.
- **Validation is strict**: any missing / out-of-range / wrong-type
  field causes the entire command to be dropped silently. The firmware
  never partially applies a configure.
- **No-op short-circuit**: if the new config is byte-identical to the
  current config, firmware skips the driver teardown/rebuild entirely
  to avoid DMA churn. A `configured` ack is still emitted.
- **NVS-backed**: the last successfully-applied configure is cached in
  NVS so reboots restore it, preventing a blank panel while waiting for
  the bridge to reconnect.
- **Pins are NOT configurable**: GPIO assignments are physical wiring
  and live in firmware. The bridge never specifies pins.

### Device → host messages

**PONG** — response to a ping. Reports a summary of every currently-
pinned client slot:

```json
{
  "type":"pong","seq":1234,
  "panel_count":1,"first_id":1,
  "clients":{
    "1a":{"state":"working","subagent_count":2,"uptime_ms_at_change":121000},
    "1b":{"state":"idle","subagent_count":0,"uptime_ms_at_change":98500}
  },
  "uptime_ms":123456
}
```

- `seq` MUST echo the ping's `seq` verbatim.
- `clients` — map of client-ID → per-slot snapshot. Only slots that
  have ever received a state update appear here; unpinned slots are
  omitted.
- `panel_count` / `first_id` — echo the current layout for bridge
  sanity-checking.
- `uptime_ms` — device's `esp_timer_get_time() / 1000`, useful for
  detecting device reboots across pings.
- `uptime_ms_at_change` — value of `uptime_ms` when that slot's state
  last changed, for the bridge's "time since last change" display.

**Spontaneous state** (response to `resync`, or proactive notification):

```json
{"type":"state","client":"1a","state":"working","subagent_count":2,
 "uptime_ms":123456}
```

- One message per pinned client. On `resync`, firmware emits N of these
  back-to-back (one per populated slot).
- Also sent when the device's rendering state changes for reasons other
  than a direct host instruction (e.g., a local reboot, or transitioning
  a slot to "unknown" after N seconds without contact for that slot).

**CONFIGURED** — ack for a successful configure:

```json
{"type":"configured","panel_count":1,"panel_width":64,"panel_height":32,
 "layout":"horizontal","first_id":1,"changed":true,"uptime_ms":123456}
```

- Echoes the applied config verbatim (including the no-op case, where
  `changed:false` signals "already this way, nothing to do").
- Bridge should not assume a configure succeeded until it sees the
  matching `configured` ack; silent drops (validation failures) produce
  no response.

### Bridge behavior

- Send PING every `PingIntervalMs` (default: 5000).
- If no PONG within `PingTimeoutMs` (default: 2000) after the most
  recent PING, log `[bridge] device unresponsive (N missed pongs)` and
  continue. Do NOT stop forwarding state updates when pongs are
  missing — USB-CDC writes still happen. PING/PONG is informational.
- **Configure on mismatch (v1.4 rule, replaces "configure on every
  connect").** The bridge sends `configure` only when the most recent
  `pong` reports a `panel_count` / `first_id` different from its own
  `panel_layout.json`, or when the user explicitly asks ("Resend panel
  config"). Two bridges driving one device therefore never fight when
  they agree, and make the panel flip visibly when they don't — the
  right failure. (Earlier drafts called for a follow-up `resync`; the
  current bridge omits that — see RESYNC status note above.)
- On connect / reconnect over **any** transport, the bridge re-emits a
  snapshot for every session it is subscribed to, so a device that
  rebooted while the bridge was away catches up.
- Bridge MAY publish device status to the broker later (as a separate
  metric) if we decide to surface device-offline state inside Claude.

### Firmware test recipe for bidirectional traffic

```bash
# Watch the device's responses on the same serial port:
stty -F /dev/ttyACM0 115200 cs8 -cstopb -parenb raw
# Terminal A:
cat /dev/ttyACM0
# Terminal B:
echo '{"type":"ping","seq":1}'                                 > /dev/ttyACM0
# Expect: {"type":"pong","seq":1,"panel_count":...,"clients":{...}}

echo '{"type":"identify"}'                                     > /dev/ttyACM0
# Expect: 5s of large-glyph panel IDs on the display, then resume.

echo '{"type":"configure","panel_count":2,"panel_width":64,"panel_height":32,"layout":"horizontal","first_id":1}' > /dev/ttyACM0
# Expect: {"type":"configured","panel_count":2,...,"changed":true,...}

echo '{"type":"configure","panel_count":9999}'                 > /dev/ttyACM0
# Expect: no response (validation drop); display unchanged.
```

### Remote link over SSH (v1.4)

#### Why and what

Bridges and the device may have no direct network path (different
VLANs, different sites). v1.4 lets the device dial **out** to an SSH
server the user controls and request a *remote port forward*; each
bridge dials **out** to the same server and connects to that forwarded
port. Every bridge connection arrives at the device as its own SSH
channel. Nothing is exposed on the server's public interface, and the
only server-side requirement is an SSH account that permits forwarding.

```
 bridge A  ──ssh -L <local>:localhost:7777──▶ ┐
                                              │ sshd  localhost:7777 ◀── remote forward ── device
 bridge B  ──ssh -L <local>:localhost:7777──▶ ┘       (ONE listener)      (ONE session,
                                                                            N channels)
```

**Transport equivalence.** A line arriving on an SSH channel is parsed
and dispatched exactly as a line arriving over USB-Serial-JTAG, with
these differences:

- Replies (`pong`, `configured`, resync `state`, `tunnel_status`) go
  back on the channel the request arrived on, never to another bridge.
- `provision`, `keygen` and `pin_hostkey` are honoured **only over
  USB**. Over an SSH channel they are answered with
  `{"type":"provisioned","ok":false,"error":"usb_only"}` and otherwise
  ignored. Rationale: these carry the Wi-Fi PSK and decide which server
  the device trusts; physical access is the credential for changing them.
- Unsolicited device→host events (`hostkey_seen`, spontaneous `state`)
  are written to USB only. (Broadcasting to channels is a future candidate.)
- The device sends nothing on an SSH channel except replies.

Only the device ever requests the remote forward. Bridges are clients of
it. A second *device* needs its own port.

#### Persistent state (device side)

Stored in NVS namespace `tunnel`, survives reboots, cleared only by
`provision` / `keygen` / `pin_hostkey` or a flash erase:

| Key | Set by | Notes |
|---|---|---|
| `wifi_ssid`, `wifi_psk` | `provision.wifi` | PSK never echoed back. |
| `ssh_host`, `ssh_port`, `ssh_user`, `listen_port` | `provision.ssh` | |
| `enabled` | `provision.enabled` | Default false. The link runs only when enabled **and** all of the above plus a key exist. |
| `id_key` | `keygen` | ECDSA P-256 private key, PEM. Never leaves the device. |
| `hostkey_fp` | `pin_hostkey` | `SHA256:<base64>` of the server host key the device must see. Absent = trust on first use (log + `hostkey_seen` only). |

The device identity is ECDSA P-256 because that is the one key type the
device's SSH library can both authenticate with and read in every
on-the-wire format; RSA and ed25519 are not options here.

#### Host → device messages (v1.4)

**PROVISION** — set any subset of the link settings. Omitted objects and
fields are left unchanged, so the bridge can update Wi-Fi without
re-sending SSH settings and vice versa.

```json
{"type":"provision",
 "wifi":{"ssid":"SEP-IoT","psk":"…"},
 "ssh":{"host":"vm.example.net","port":22,"user":"claudepanel","listen_port":7777},
 "enabled":true}
```

Validation (the whole message is rejected if any present field fails):
`ssid` 1–32 bytes; `psk` empty (open network) or 8–63 bytes; `host`
1–253 bytes; `port` and `listen_port` 1–65535; `user` 1–32 bytes;
`enabled` boolean. Unlike `configure`, a rejected `provision` is **not**
silent — the bridge UI needs to know — see `provisioned` below.

Effect: settings are written to NVS, then applied immediately: if the
Wi-Fi settings changed the station reconnects; if any SSH setting
changed, or `enabled` changed, any live SSH session is dropped and the
link state machine restarts with the new settings (or stops).

**KEYGEN** — ensure the device has an identity and report its public half.

```json
{"type":"keygen"}
{"type":"keygen","replace":true}
```

Without `replace`, an existing key is returned as-is; with it, a fresh
key is generated and the old one discarded (the server's
`authorized_keys` must then be updated — the reply says so via
`"generated":true`). Generation takes well under a second on an
ESP32-S3.

**PIN_HOSTKEY** — record the server host-key fingerprint the device must
see on every connect, or clear it.

```json
{"type":"pin_hostkey","fingerprint":"SHA256:1pB7…"}
{"type":"pin_hostkey","fingerprint":null}
```

Accepted forms: `SHA256:` + unpadded base64 (as `ssh-keygen -lf` prints),
or the bare base64. With a pin set, a mismatching server causes the
device to disconnect **before authenticating** and report
`hostkey_seen` with `"match":false`; it retries on the normal schedule
in case the mismatch is transient (e.g. a DNS name pointing somewhere
new during migration).

**TUNNEL_STATUS** — query. No fields.

```json
{"type":"tunnel_status"}
```

#### Device → host messages (v1.4)

**PROVISIONED** — ack for `provision` and `pin_hostkey` (and the
refusal shape for USB-only commands received over SSH).

```json
{"type":"provisioned","ok":true,
 "wifi":{"ssid":"SEP-IoT"},
 "ssh":{"host":"vm.example.net","port":22,"user":"claudepanel","listen_port":7777},
 "enabled":true,"has_key":true,"hostkey_pinned":true,
 "uptime_ms":123456}
```

On rejection: `{"type":"provisioned","ok":false,"error":"<reason>",
"uptime_ms":…}` where `<reason>` is one of `usb_only`, `bad_ssid`,
`bad_psk`, `bad_host`, `bad_port`, `bad_user`, `bad_listen_port`,
`bad_fingerprint`, `nvs_write_failed`.

**PUBKEY** — reply to `keygen`.

```json
{"type":"pubkey",
 "key":"ecdsa-sha2-nistp256 AAAAE2Vj… claudepanel-1cdbd493d258",
 "fingerprint":"SHA256:…",
 "authorized_keys_line":"restrict,port-forwarding,permitlisten=\"7777\" ecdsa-sha2-nistp256 AAAAE2Vj… claudepanel-1cdbd493d258",
 "generated":false,
 "uptime_ms":123456}
```

`authorized_keys_line` is what the user pastes on the server: forwarding
only, no shell, and the device may bind only its own `listen_port`. The
comment is `claudepanel-<sta mac, no colons>` so several devices stay
distinguishable in one file. If `listen_port` is not yet provisioned,
the line omits `permitlisten` and the reply carries
`"warning":"listen_port not provisioned yet"`; the bridge runs
`provision` before `keygen`, or re-runs `keygen` afterwards.

**HOSTKEY_SEEN** — emitted on USB every time the device completes an SSH
key exchange, pinned or not.

```json
{"type":"hostkey_seen","fingerprint":"SHA256:…","keytype":"ecdsa-sha2-nistp256",
 "pinned":true,"match":true,"uptime_ms":123456}
```

`match` is `null` when no pin is set. The bridge's provisioning UI uses
the first of these after `provision` to show the fingerprint and offer
"Pin this host key"; the user compares it with `ssh-keygen -lf` on the
server.

**TUNNEL_STATUS** — reply to `tunnel_status`.

```json
{"type":"tunnel_status",
 "enabled":true,"provisioned":true,"has_key":true,"hostkey_pinned":true,
 "wifi":{"state":"up","ssid":"SEP-IoT","ip":"10.64.0.31","rssi":-61,
         "mac":"1c:db:d4:93:d2:58"},
 "ssh":{"state":"listening","host":"vm.example.net","port":22,
        "user":"claudepanel","listen_port":7777,"clients":2,
        "last_error":null},
 "uptime_ms":123456}
```

`wifi.state` ∈ `off` (link disabled) · `down` · `associated` (no IP yet,
usually DHCP in progress) · `up`. `ssh.state` ∈ `off` · `waiting_wifi` ·
`connecting` · `hostkey_mismatch` · `auth_failed` · `forward_refused`
(port already held by another session; see "Server requirements") ·
`listening` · `down` (unexpected drop, retrying). `last_error` is the
library's last message, for humans.

**PONG (extended).** `pong` gains an optional compact summary so a bridge
that only pings learns link health for free:

```json
"tunnel":{"wifi":"up","ssh":"listening","clients":2}
```

Absent on firmware without the remote link; bridges MUST tolerate its
absence.

#### Bridge behaviour (v1.4)

- **Transport selection** is a bridge setting (`Bridge.Transport`:
  `serial` | `ssh`). With `ssh`, the bridge runs the platform's OpenSSH
  client headless:

  ```
  ssh -N -p <port>
      -o BatchMode=yes -o ExitOnForwardFailure=yes
      -o ServerAliveInterval=15 -o ServerAliveCountMax=3
      -o StrictHostKeyChecking=accept-new
      -L <local>:localhost:<listen_port>  <user>@<host>
  ```

  then connects TCP to `127.0.0.1:<local>` and treats that stream as it
  treats the serial port: NDJSON both ways, PING/PONG, re-emit on
  (re)connect. If `ssh` exits, the bridge restarts it with backoff
  (1 s doubling to 30 s). The user's own keys, agent and `~/.ssh/config`
  apply; the bridge adds nothing to them.
- **Provisioning flow** (USB attached): `keygen` → show
  `authorized_keys_line` with a copy button → user pastes it on the
  server → `provision` (with `enabled:true`) → wait for `hostkey_seen` →
  show fingerprint, offer to pin → `pin_hostkey` → `tunnel_status` to
  confirm `listening`. Then the bridge may switch its own transport to
  `ssh` and the USB cable can go.
- **Configure on mismatch** — see "Bridge behavior" above.
- **Several bridges, one device**: supported by construction (one channel
  each). Slot assignment is still per bridge via its own `routes.json`;
  two bridges claiming the same slot is a known v1.4 gap (the firmware
  cannot yet report it — future candidate: a device-originated `hint` when
  two channels drive one slot).

#### Server requirements

- An SSH account the device and every bridge can reach; no shell needed.
- `AllowTcpForwarding yes` (OpenSSH default). `GatewayPorts` stays `no`.
- **`ClientAliveInterval 10` and `ClientAliveCountMax 3`, not optional.**
  A device that drops off Wi-Fi or resets leaves its session — and the
  forwarded port — alive until the server decides the client is gone;
  without ClientAlive that is until TCP gives up, which can be hours, and
  every reconnect in between gets `forward_refused`. With these values the
  port frees in ~30 s (the device retries every 5 s and recovers on its
  own). `sshd -T | grep -i clientalive` shows what the running daemon
  actually uses. To see who holds a port: `ss -ltnp | grep 7777` (Linux)
  or `sockstat -4 -l | grep 7777` (FreeBSD).
- `authorized_keys`: the device's line from `pubkey`; for each laptop
  `restrict,port-forwarding,permitopen="localhost:7777" <laptop key>`.

#### Security notes

- Wi-Fi PSK and server settings cross only the USB cable, and only
  changes made there are honoured. The device never echoes the PSK.
- The private key is generated on the device and stored in NVS (v1.4);
  NVS encryption / a PSA persistent key are follow-ups. Anyone with the
  flash contents has the key; `restrict,permitlisten` on the server
  limits what it is good for to binding one loopback port.
- Host key pinning prevents a redirected DNS name from capturing the
  device's session. Until pinned, first contact is trust-on-first-use,
  surfaced to the user via `hostkey_seen`.
- Any laptop key the server permits can drive the display. That is the
  intended trust boundary: the server account *is* the display's ACL.

#### Test recipe (USB, no bridge changes needed)

```bash
echo '{"type":"keygen"}'                                                          > /dev/ttyACM0
# Expect: {"type":"pubkey","key":"ecdsa-sha2-nistp256 …","authorized_keys_line":"…","generated":true,…}
echo '{"type":"provision","wifi":{"ssid":"…","psk":"…"},"ssh":{"host":"vm","port":22,"user":"claudepanel","listen_port":7777},"enabled":true}' > /dev/ttyACM0
# Expect: {"type":"provisioned","ok":true,…} then, within ~30 s: {"type":"hostkey_seen",…,"pinned":false,"match":null}
echo '{"type":"pin_hostkey","fingerprint":"SHA256:…"}'                           > /dev/ttyACM0
# Expect: {"type":"provisioned","ok":true,…,"hostkey_pinned":true}
echo '{"type":"tunnel_status"}'                                                   > /dev/ttyACM0
# Expect: …"ssh":{"state":"listening",…}
# From a laptop:
ssh -N -L 7777:localhost:7777 claudepanel@vm &
printf '{"type":"ping","seq":1}\n' | nc -q 2 localhost 7777
# Expect: a pong, with "tunnel":{"wifi":"up","ssh":"listening","clients":1}
```

### Remote link over MQTT (v1.5)

#### Why and what

The SSH link (v1.4) still needs an SSH account both sides can reach and
a device-side SSH stack. v1.5 adds the simpler shape for the same
network problem: an MQTT broker the user controls, mutually reachable
from both networks. Device and bridges all dial **out** to it over TLS;
nobody needs a path to anybody. The broker's ACL is the display's ACL.

```
 bridge A ──mqtts──▶ ┐
                     │ broker  csb/<device>/h2d/<bridge>  ──▶ device (subscribed
 bridge B ──mqtts──▶ ┘         csb/<device>/d2h/<bridge>  ◀──   to h2d/+, mqtts)
```

**Topic scheme.** One namespace per device, one sub-topic pair per
bridge — the suffix plays the role of an SSH channel:

| Topic | Direction | Payload |
|---|---|---|
| `csb/<device>/h2d/<bridge>` | bridge → device | One wire-protocol JSON line per message (no trailing newline needed; the device tolerates one). |
| `csb/<device>/d2h/<bridge>` | device → bridge | Replies to lines that arrived on the matching `h2d/<bridge>`, same shapes as USB/SSH. |
| `csb/<device>/presence` | device → all | Retained. `{"type":"presence","online":true,"boot_id":"<8 hex>","uptime_ms":…}` published on every (re)connect; the broker-held last-will is `{"type":"presence","online":false}` (retained), so bridges see an ungraceful death without pinging. `boot_id` is random per boot. |

`<device>` is a provisioned slug (1–32 of `a-z 0-9 -`). `<bridge>` MUST
be the bridge's MQTT username: that makes "reply to the channel the
request came from" enforceable in the broker's ACL, not just a
convention. All h2d/d2h traffic is QoS 1, not retained.

**Transport equivalence.** A payload arriving on `h2d/<bridge>` is
parsed and dispatched exactly like a line from USB or an SSH channel,
with the same carve-outs as SSH: replies go to `d2h/<that bridge>`
only; `provision`, `keygen` and `pin_hostkey` are refused with
`{"type":"provisioned","ok":false,"error":"usb_only"}`; unsolicited
events other than `presence` go to USB only. The device tracks up to 4
distinct bridge suffixes at a time (an LRU of reply targets, aged out
after 10 minutes of silence — purely bookkeeping; a fifth bridge's
lines are still processed, it just evicts the stalest entry).

#### Persistent state (device side)

Alongside the v1.4 keys in NVS namespace `tunnel`:

| Key | Set by | Notes |
|---|---|---|
| `mq_host`, `mq_port` | `provision.mqtt` | Broker address; port defaults to 8883. |
| `mq_user`, `mq_pass` | `provision.mqtt` | Per-device credentials. The password is never echoed back. |
| `mq_dev` | `provision.mqtt` | The device's topic slug `<device>`. |
| `mq_ca` | `provision.mqtt` | PEM of the private CA that signed the broker's server certificate. The device verifies the broker against exactly this CA (no public bundle). |
| `mq_en` | `provision.mqtt` | Default false. The MQTT link runs only when enabled **and** host, user, pass, device and CA are all present. |

Wi-Fi settings (`wifi_ssid`, `wifi_psk`) are shared with the SSH link;
the station is up whenever **either** link is enabled and Wi-Fi is
provisioned. Both links may run at once (distinct ingresses, like USB +
SSH today).

#### Host → device messages (v1.5)

**PROVISION (extended).** `provision` gains an optional `"mqtt"` object
with the same merge semantics as `"wifi"` / `"ssh"`: omitted fields are
left unchanged, any present-but-invalid field rejects the whole message.

```json
{"type":"provision",
 "wifi":{"ssid":"PanelNet","psk":"…"},
 "mqtt":{"host":"203.0.113.7","port":8883,"user":"dev-panel1","pass":"…",
         "device":"panel1","ca":"-----BEGIN CERTIFICATE-----\n…\n-----END CERTIFICATE-----\n",
         "enabled":true}}
```

Validation: `host` 1–253 bytes; `port` 1–65535; `user` 1–64 bytes;
`pass` 1–128 bytes; `device` 1–32 bytes of `a-z 0-9 -`; `ca` a PEM
certificate of at most 2048 bytes (must contain `BEGIN CERTIFICATE`);
`enabled` boolean (inside the `mqtt` object — the top-level `enabled`
still means the SSH link). Error reasons: `bad_mqtt_host`,
`bad_mqtt_port`, `bad_mqtt_user`, `bad_mqtt_pass`, `bad_mqtt_device`,
`bad_mqtt_ca`, `bad_mqtt_enabled`. A provision line carrying a CA runs
~1.5 KB; the USB ingress accepts lines up to 4096 bytes (v1.5 — the
SSH/MQTT ingresses keep the 512-byte line cap, which provisioning
never crosses because it is USB-only).

Effect: written to NVS, then applied immediately — the MQTT client
restarts (or stops) with the new settings, and Wi-Fi joins if it wasn't
up and either link now wants it.

**MQTT_STATUS** — query. No fields; answered on any transport.

```json
{"type":"mqtt_status"}
```

#### Device → host messages (v1.5)

**PROVISIONED (extended).** The `ok:true` ack gains an `"mqtt"` summary
when MQTT settings exist (password never included):

```json
"mqtt":{"host":"203.0.113.7","port":8883,"user":"dev-panel1",
        "device":"panel1","has_ca":true,"enabled":true}
```

**MQTT_STATUS** — reply to `mqtt_status`.

```json
{"type":"mqtt_status",
 "enabled":true,"provisioned":true,
 "wifi":{"state":"up","ssid":"PanelNet","ip":"10.0.0.31","rssi":-58,
         "mac":"1c:db:d4:93:d2:58"},
 "mqtt":{"state":"connected","host":"203.0.113.7","port":8883,
         "user":"dev-panel1","device":"panel1","has_ca":true,
         "clients":1,"last_error":null},
 "uptime_ms":123456}
```

`mqtt.state` ∈ `off` (disabled or not compiled in) · `waiting_wifi` ·
`connecting` (TCP/TLS/CONNECT in progress, or backing off between
attempts) · `connected` (subscribed, presence published) · `down`
(dropped or refused; `last_error` says why — a TLS verification
failure against the stored CA lands here). `clients` is the count of
live bridge suffixes (see LRU above).

**PONG (extended).** Alongside the v1.4 `tunnel` fragment, `pong` gains:

```json
"mqtt":{"state":"connected","clients":1}
```

Absent on firmware without the MQTT link; bridges MUST tolerate its
absence.

#### Bridge behaviour (v1.5)

- **Transport selection**: `Bridge.Transport` gains `mqtt`
  (`serial` | `ssh` | `mqtt`). Settings under `Bridge.Mqtt`: `Host`,
  `Port` (8883), `Username`, `Password` (or `PasswordFile`, which wins
  when both are set), `CaFile` (PEM path of the instance CA),
  `DeviceId`. The MQTT client id is the username; the broker enforces
  one live session per username, which is one per bridge by
  construction.
- The bridge validates the broker's certificate **only** against
  `CaFile` (private CA; the OS trust store is not consulted) and
  requires a hostname/IP match against the certificate's SANs.
- Publish wire lines to `csb/<DeviceId>/h2d/<Username>`, subscribe to
  `csb/<DeviceId>/d2h/<Username>` and `csb/<DeviceId>/presence`, all
  QoS 1. "Link open" means "connected to the broker" — a dark device
  shows up as missed pongs and a retained offline presence, not as a
  closed link.
- On a presence message whose `boot_id` differs from the last one seen
  while the link is open, the bridge closes and reopens the link so the
  normal reconnect path re-sends `configure` (on mismatch) and re-emits
  every session snapshot — a rebooted or power-cycled device catches up
  within one poll interval.
- Reconnects use the same backoff discipline as the SSH transport
  (rate-limited by the monitor's poll; the link's own retry is capped
  at once per 2 s).

#### Broker requirements

Any MQTT 3.1.1+ broker with TLS, per-user passwords and per-topic ACLs
works. The reference deployment is Mosquitto 2.x in Docker, generated
per instance by [`tools/broker`](tools/broker/README.md) — a private
CA, an EC P-256 server certificate, per-identity credentials and this
ACL shape (no pattern rules; every grant explicit):

```
user dev-<device>
topic read  csb/<device>/h2d/+
topic write csb/<device>/d2h/+
topic write csb/<device>/presence

user <bridge username>
topic write csb/<device>/h2d/<bridge username>
topic read  csb/<device>/d2h/<bridge username>
topic read  csb/<device>/presence
```

`allow_anonymous false`, TLS 1.2+, and the server certificate pinned to
the instance CA on every client. A compromised bridge credential can
drive the display and read replies addressed to that bridge — nothing
else; a compromised device credential can impersonate only its own
device.

#### Security notes

- MQTT credentials, the CA and the Wi-Fi PSK cross only the USB cable
  (`provision` stays USB-only). The device never echoes `pass` or `psk`.
- The CA in NVS plays the role the SSH host-key pin plays in v1.4:
  provisioning it **is** the trust decision, so there is no
  trust-on-first-use window and no equivalent of `hostkey_seen`.
- State payloads cross the broker in clear (inside TLS). Keep session
  labels and cwd-derived strings non-sensitive, or keep the broker
  private to the instance — the reference deployment does both.

#### Test recipe

```bash
# Provision over USB (led-panel repo: tools/usb_send.py — the generator
# in tools/broker emits this line as device-<id>.ndjson):
python tools/usb_send.py /dev/cu.usbmodem101 "$(cat device-panel1.ndjson)" --wait 10
# Expect: {"type":"provisioned","ok":true,…,"mqtt":{…,"enabled":true}}
python tools/usb_send.py /dev/cu.usbmodem101 '{"type":"mqtt_status"}'
# Expect: …"mqtt":{"state":"connected",…}

# From a laptop with the instance bundle (any MQTT client; mosquitto shown):
mosquitto_sub --cafile ca.crt -h 203.0.113.7 -p 8883 -u br-laptop -P '<pass>' \
              -t 'csb/panel1/d2h/br-laptop' -t 'csb/panel1/presence' -v &
mosquitto_pub --cafile ca.crt -h 203.0.113.7 -p 8883 -u br-laptop -P '<pass>' \
              -t 'csb/panel1/h2d/br-laptop' -m '{"type":"ping","seq":1}'
# Expect: a pong on d2h/br-laptop, with "mqtt":{"state":"connected","clients":1}
```

---

## 9. Known extension points (for later)

When adding firmware support for future fields the bridge may emit,
prefer a data-driven approach over hard-coding. Likely future fields:

- `tool_name` (string) — currently-executing tool. Rendering: small text
  banner, or a themed icon.
- `progress` (object) — when Claude has emitted a multi-step plan, the
  bridge may include `{"current":2,"total":7}` so the firmware can draw
  a progress bar along the top border.
- `elapsed_ms` (int) — time since current state started. The firmware
  can already compute this locally from `ts` + `esp_timer_get_time`, so
  this field is only useful if the host has more precise info.

Likely future `type`-dispatched commands:

- `"brightness"` — adjust panel brightness at runtime without flashing
  new firmware. Shape: `{"type":"brightness","level":0..255}`.
- `"set_first_id"` — reassign this ESP's `first_id` without touching
  the rest of the configure payload. Convenience alias when the bridge
  just wants to renumber.

---

## 10. Getting unstuck

- **Device not enumerating as a COM port on Windows:** check that the
  ESP32-S3 is in normal run mode (not bootloader); the native USB CDC
  should auto-install on Windows 10+.
- **Seeing garbled bytes on the serial channel:** confirm UART logging is
  routed to UART0, not USB-CDC; check `CONFIG_ESP_CONSOLE_USB_SERIAL_JTAG`
  vs `CONFIG_ESP_CONSOLE_UART_DEFAULT` in menuconfig.
- **Lines appearing truncated:** increase the input buffer on the serial
  reader task; bursts from the bridge can be multiple lines deep.
- **Matrix flickers:** the HUB75 render task must have CPU headroom. If
  the serial reader is busy-looping or doing heavy JSON work, starvation
  can cause visual tearing. Keep the reader's per-loop work minimal.

---

## 11. Pointers to the other halves

- **Plugin** (Claude Code hooks + broker, Python):
  <https://github.com/sep/cc-status-plugin>. This is the umbrella project
  for the whole claude-status system; start here for the system-level
  overview. The relevant source files are `bin/broker.py` (TCP NDJSON
  broker) and `bin/emit.py` (hook publisher).
- **Bridge** (cross-platform tray app, C# / .NET): Windows / macOS /
  Linux. <https://github.com/sep/cc-status-bridge>. See
  `SerialOutput.cs` and `StateMapper.cs` for what the bridge emits onto
  the serial port — this is the authoritative upstream for the wire
  contract in §3.
- **Display firmware** (ESP32-S3, ESP-IDF v6.0):
  <https://github.com/sep/cc-status-display>. Reads NDJSON from the
  bridge on USB-Serial-JTAG and renders to a HUB75 panel.
- The bridge mirrors broker discovery state to a per-OS user directory
  (`%USERPROFILE%\.claude-status\sessions\<id>\broker.json` on Windows,
  `~/.claude-status/sessions/<id>/broker.json` on macOS / Linux), so
  the bridge can find live sessions without crossing filesystem
  boundaries (notably WSL → Windows). Firmware does not need to know
  about this — it only sees the serial output.
