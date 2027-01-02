# PS4 PS5 PKG Sender

> **Enhanced Fork** of upstream [Loopayeh/pkg-sender](https://github.com/Loopayeh/pkg-sender). Upstream attribution, license, and plain `.pkg` / PS5 behavior are preserved in full; see [What's New in This Enhanced Fork](#whats-new-in-this-enhanced-fork) for the additions below.

**PKG Sender** installs PlayStation games over LAN from your PC: pick games from loose `.pkg` files or directly from `.zip`, `.7z`, and `.rar` archives without extraction, and they queue up and install on the console. No USB juggling, no manual IP typing. PS5 **PKG** games install fine, no FPKG patching needed on your side. Disc images (`.exfat` / `.ffpfsc` / `.ffpkg`) copy straight to `/data/homebrew`.

## What's New in This Enhanced Fork

### 1. Zero-Extraction Archive Streaming

- **Supported formats:** Pure managed C# (`SharpCompress` in `LoopDPI.Core`) direct HTTP Range streaming of `.pkg` files inside `.zip` (Store & Deflate), `.7z`, and `.rar` (RAR4/RAR5) archives with **zero `%TEMP%` extraction** by default.
- **Zero-copy Store `.zip`:** Single-volume, unencrypted Store `.zip` entries stream directly from their raw file offset (`StoreZipRangeSource`) with full multi-piece Range support.
- **Bounded-RAM live streaming:** Compressed, solid, encrypted, and multi-volume archives use `StreamingArchiveRangeSource` (lazy-allocated 16 MiB pinned RAM prefix + 96 MiB bounded rolling RAM ring buffer with up to a 48 MiB retry/rollback history reserve, keeping total RAM bounded at ~112 MiB). Pausing freezes read-ahead eviction so resumed PS4 streams continue from RAM without reopening from byte 0, alongside generation-guarded reopen on backward seeks and bounded transient I/O retries.
- **Multi-volume & solid archives:** Automatic volume resolution and completeness checks (`ArchiveVolumeResolver`) for `.7z.001`+, `.part1.rar`+, legacy `.rar`/`.r00`+, `.zip.001`+, and `.z01`+`.zip`, bounded LRU handle pooling (`LazyFileHandlePool`, max 12 open handles), and sequential dictionary draining for solid RAR archives.
- **Multi-PKG picker & password dialogs:** Archives with multiple `.pkg` files open `ArchivePickerDialog` (showing title, platform/role/Title ID/version, entry path, and size). Entry-encrypted and header-encrypted archives open `ArchivePasswordDialog` with inline async validation and session-only in-memory storage (`ArchivePasswordStore` — passwords are never written to disk or logs).
- **Prefix-buffered scanning & lazy catalog:** Library scanning reads PKG headers/icons from forward-only archive streams via a fail-fast 16 MiB `PrefixBufferedSeekStream` (deferring deep solid entries >32 MiB until transfer warm-up). Shared console-browser `/catalog` archive entries use `LazyCatalogArchiveSource` (zero open handles until the console pulls `/pkg/{id}`, auto-releasing idle leases after 2 minutes, suppressing idle eviction while paused, and recovering cleanly when resuming past 1 GiB).
- **Optional temp extraction cache:** An opt-in **Extract compressed archives to temp folder** toggle and configurable temp directory live in **Settings** (off by default; available for PS5 16-segment pulls or unstable connections, with free-space checks and one-click cache clear).

### 2. Native PS4 nexHEN `:12800` & Pause/Resume Support

- **Drop-in compatibility:** Works automatically with **nexHEN's built-in `:12800` PKG installer** alongside classic **flatz Remote Package Installer** (`:12800`), **GoldHEN Payload Server** (`:9090`/`:9021`/`:9020`), and PS5 `pkg-receiver.elf` (`:12800`).
- **Online detection & LAN discovery:** The `GET /api` probe recognizes both flatz RPI (`"Unsupported method"`) and nexHEN (`HTTP 405 Method Not Allowed` with `"fail"` and `"must be a POST"`), and LAN discovery sweeps recognize PS4 `:12800` (nexHEN / flatz RPI) alongside GoldHEN (`:9090`).
- **`PS4 Console` auto-select:** Automatically ticks the **`PS4 Console`** sequential queue checkbox whenever a PS4 is recognized (via LAN sweep, saved-IP probe, console selection, or live probe). Manual overrides are respected per IP across background probes so unchecking it will not fight the user on the same console, and switching to a recognized PS5 automatically clears an auto-selected **`PS4 Console`** state.
- **Automatic raw-URL retry:** Sends percent-encoded URLs first (preserving flatz RPI and PS5 `pkg-receiver.elf` compatibility); if nexHEN replies with `HTTP 400` (`"Expected an absolute .pkg path or an http(s) link"`), retries once using raw-scheme `http(s)://` URLs (spaces encoded as `%20`).
- **Direct PS4 BGFT streaming:** Serves clean `.pkg` URLs (`/pkg/<id>.pkg`) directly to PS4 BGFT, including >4 GB single URLs without spawning `elfldr` or falling back to GoldHEN binloader injection.
- **Diagnostic logging:** Failed `:12800` push replies (`[rpi] ok=False ...`) are logged to `push-debug.log` (under `%AppData%\PkgSender\` on Windows / `ApplicationData/PkgSender/` on Linux) before automatically falling back to GoldHEN; remote pause/resume/cancel RPCs are also logged there as `[rpi-ctrl]`.
- **PS4 nexHEN `:12800` pause, resume & cancel:** Native remote Pause (`POST /pause?id=`), Resume (`POST /resume?id=`, with `/retry?id=` fallback if needed), and Cancel (`POST /cancel?id=`) resolved via `GET /state` — stops PS4 BGFT cleanly with zero PC HTTP traffic and without deleting the PS4 task, falling back to HTTP keepalive trickle if the remote RPC fails.
- **PS4 flatz RPI `:12800` pause & resume:** Captures `task_id` from `/api/install` and calls `/api/pause_task` / `/api/resume_task` (falling back to HTTP keepalive trickle if unavailable or if the RPC fails).
- **PS4 BinLoader (`:9090` / GoldHEN) pause & cancel:** Non-destructive PC-side HTTP keepalive trickle pause (1 byte every 5 s) keeps PS4 BGFT sockets alive across long pauses and resumes immediately at full LAN speed; Cancel (`✕`) immediately aborts active/paused sockets and revokes `/json/` manifests (`404`).
- **Queue, UI & archive safety:** The **`PS4 Console`** sequential queue checkbox (strictly one-by-one PS4 installs) holds the queue gate while a PS4 row is paused instead of auto-advancing. Pause/Resume works across `"queued"`, `"preparing"`, `"extracting"`, and `"sending"`, survives **Clear done**, suppresses the 10-minute stall watchdog and 30-minute timeout eviction while paused, uses coverage-aware completion (`IsTransferComplete`) after resumed plain `.pkg` pulls, and defaults the toolbar button to **`⏸ Pause all`** when the queue is empty or has no pausable rows (switching to **`▶ Resume all`** only when paused rows are waiting and none are running). Compressed-archive live streams use a 96 MiB ring buffer (`~112 MiB` total bounded RAM including the 16 MiB immutable prefix cache) and freeze read-ahead eviction while paused with up to a 48 MiB rollback reserve so resumed PS4 streams continue from RAM without reopening from byte 0; catalog archive pulls suppress idle eviction while paused and recover cleanly when resuming past 1 GiB.

### 3. Hardened Range Serving & Automated Test Suite

- **Hardened `RangeFileServer`:** HTTP/1.1 Keep-Alive pipelining, `HEAD` + `Range` (`206`/`416`), clean `.pkg` alias routing, non-destructive stream pause modes (`Trickle` 1 byte / 5 s keepalive, `Hold`, and `503`) with immediate active-socket cancellation and `/json/` manifest `404` revocation on `Revoke`, HTTP `503 Service Unavailable` with `Retry-After` on streaming backpressure (suppressing `FileRequested` noise on rejected probes), socket disconnect monitoring during slow reads, per-write stall timeouts, no keep-alive reuse after short/aborted bodies, and interval-based byte-coverage completion checks (`IsTransferComplete`) with bounded CNT alignment tail slack and short-body `SendBufferSize` trimming.
- **Automated tests (215 tests):** `CoreTests` covers archive discovery/multi-volume resolution, archive PKG header parsing, HTTP Range streaming and pause/revoke (`RangeFileServerTests.cs`), streaming/coverage hardening (`ArchiveHardeningTests.cs`), compressed/catalog archive pause & resume (`ArchivePauseResumeTests.cs`), `TransferManager` archive pipelines, loopback flatz and nexHEN `:12800` install and remote pause/resume/cancel RPC mocks (`Ps4InstallerRpiTests.cs`), `PS4 Console` auto-select state transitions (`Ps4ConsoleSelectionTests.cs`), `PkgInfo`, `NetDiscovery`, `ReceiverDeployer`, and `UpdateService`:

```sh
dotnet test tests/coretests/CoreTests.csproj
```

## Download

Get `PkgSender-Setup-X.Y.Z.exe` from [Releases](../../releases) — self-contained, no .NET needed, no admin needed.

On Linux: the `.deb` from the CI workflow installs to `/usr/lib/pkgsender` with a `pkgsender` menu entry; the portable `PkgSender-X.Y.Z-linux-x64.tar.gz` and `PkgSender-X.Y.Z-linux-x64.AppImage` run from anywhere. All are self-contained, no .NET needed:

```sh
tar -xzf PkgSender-X.Y.Z-linux-x64.tar.gz && ./PkgSender
```

On Arch Linux, install the community AUR package with your AUR helper of choice:

```sh
yay -S pkgsender-bin
```

> ⚠ **`pkg-receiver.elf` is PS5 ONLY.** PS4 does NOT need any ELF — it uses
> **nexHEN** (`:12800`), flatz **Remote Package Installer** (`:12800`), or
> **GoldHEN** (see [Tutorial — PS4](#tutorial--ps4)).
> Sending the ELF to a PS4 will not work.

| Console | What runs on the console | Shipped where |
| ------- | ------------------------ | ------------- |
| PS5 | `pkg-receiver.elf` (send once via WebKit, stays listening on `12800`) | built into the app and included in the PC install folder |
| PS4 | **nexHEN** built-in installer (port `12800`), **flatz Remote Package Installer** homebrew (port `12800`), **or** GoldHEN with Payload Server on (ports `9090`/`9021`/`9020`) — install/enable yourself | not shipped, get it from its own release |

On first launch the About window opens (support links live there).

---

## Screenshots

![PKG Sender compact view](docs/screenshot-compact.png)

![Sending ASTRO BOT to PS5](docs/screenshot-sending.png)

![Console browser — Images view](docs/screenshot-console-images.png)

---

## Tutorial — PS5

### 1. Start the receiver on the console

1. Jailbreak your PS5 and keep a loader running: **Payload Manager** (PLDMGR, port `8084`) or **elfldr** (port `9021`).
2. In PKG Sender press **Send receiver** — it finds your PS5 on the LAN itself (an already-running receiver on :12800, Payload Manager on :8084, or elfldr on :9021), switches to that console, and sends the receiver: upload + launch through Payload Manager (HTTP :8084, works on 0.5 and 0.6), otherwise raw ELF to elfldr (:9021); then it waits for the receiver to answer. No manual IP, no manual ELF copy into a payload manager, no separate file to send. Once connected, pick games and press **Send PKG**.
   - Prefer doing it by hand? `pkg-receiver.elf` still ships inside the PC install folder — send it through your payload manager like before.
3. Wait for the console toast *listening on port 12800*.
4. On first run the receiver also installs a **pkg remote installer** shortcut on the PS5 home screen (Media category, `PKGS12800`).

> **PS5 firmware 14.00–14.42:** use the ElNino chain with a 14.xx no-TF kstuff build (e.g. Fenix46's `kstuff-ng-14.xx` / ElKerninoStuff or a compatible fork). Wait for **FPKG patch installed successfully**, then send `pkg-receiver.elf` through elfldr on port 9021. No PC-side change is needed; the receiver detects the firmware, switches to the SYSTEM authid on FW 10+, and exposes diagnostics at `http://<PS5-IP>:12800/api/version`.

### 2. Connect PC and console

Put the console on the same network as this PC (Wi-Fi or LAN). The console itself needs no internet. See [LAN connection](#lan-connection) below for the direct-cable option.

Open PKG Sender — it finds the console by itself (receiver beacon first, LAN sweep as fallback). If the console got a new DHCP address, it asks: *switch to it?* The status dot next to **Send receiver** turns green by itself once the receiver answers.

### 3. Install a PKG game

1. Press **Scan drives…** (or **+ Add folder**, or just drag `.pkg` files, `.zip`/`.7z`/`.rar` archives, or folders onto the window), select games, press **Send PKG**.
2. Updates and DLCs stay glued to their base game (exact Title ID — regions stay separate). Click the 🔗 chip on a card to show only that family.
3. Watch the send queue: per-file progress, pause, reorder, retry. Tick **PS4 Console** only for PS4 targets (see below) — PS5 queues natively.

### 4. Install from the console browser (no PC walking)

1. In PKG Sender press **Share to console**. The status bar shows the catalog URL (`http://<pc-ip>:9898/catalog`).
2. On the PS5, open the **pkg remote installer** home-screen shortcut (or browse to `http://<console-ip>:12800/`).
3. **Games** tab: base games with covers; click one for details, install updates/DLCs individually or everything at once with **Install all**.
4. **Images** tab: disc images with a **Copy to homebrew** button each. Copy progress (percent + speed) shows above the list with **Pause** / **Cancel copy** — works even for copies started from the PC app.
5. The header shows `page X • receiver Y` — if they differ, resend the newest ELF.

### 5. Copy a disc image (PC side)

Select `.exfat` / `.ffpkg` / `.ffpfsc` rows and press **Copy images** — they land in `/data/homebrew`. Each copy gets a queue row with live progress; ⏸ pauses the receiver, ✕ cancels it for real (partial file stays for resume).

---

## Tutorial — PS4

> No ELF, no USB, no FTP. The PS4 only needs a jailbreak plus one installer
> service (below). PKG Sender pushes an install task to it; the PS4 then
> downloads the PKG from your PC over plain HTTP (port `9898`).

### 1. Prepare the console

Jailbreak the PS4 and start **one** of these (the app tries them in this order):

1. **nexHEN built-in `:12800` PKG installer or flatz Remote Package Installer (RPI)** — both serve their API on port `12800`. Easiest path, use this one. For classic RPI, get it from the author: <https://github.com/flatz/ps4_remote_pkg_installer> (Releases page).
2. **GoldHEN with Payload Server enabled** — enable it in GoldHEN settings (ports `9090` / `9021` / `9020`). PKG Sender falls back to injecting its installer payload automatically if `:12800` is unavailable or rejects the push; you install nothing extra.

### 1b. Install speed (measured, same gigabit LAN)

| Path | Typical speed | Why |
| ---- | ------------- | --- |
| `:12800` RPI / nexHEN (recommended) | ~75 MB/s *(measured on flatz RPI)* | flatz RPI's own downloader uses 2 parallel 16 MB streams; nexHEN streams directly via PS4 BGFT (including >4 GB single URLs without `elfldr`) |
| GoldHEN | ~50 MB/s | BGFT pulls the manifest pieces strictly one-by-one in 16 MB chunks — a console-side pipeline cap, not your network |

Reference points on the same setup: USB install ~100 MB/s, plain LAN file transfer ~100 MB/s, PKG Sender's own HTTP server benchmarks at 2000+ MB/s loopback. So if install speed matters, do not use the GoldHEN path — use `:12800` (nexHEN or flatz RPI). No PC-side tuning raises the GoldHEN path further.

### 2. Connect and test

Same network as the PC (see [LAN connection](#lan-connection)). Open PKG Sender — LAN discovery automatically finds PS4 `:12800` (nexHEN / flatz RPI) alongside GoldHEN (`:9090`), shows which mode it found (`RPI` or `GoldHEN`), and automatically ticks **PS4 Console** above the queue.

### 3. Install a PKG game

1. Drag & drop a `.pkg` file or `.zip`/`.7z`/`.rar` archive onto the window — it goes **straight to the send queue** (multi-PKG archives open a picker dialog; encrypted archives prompt for a session-only password). Or scan/add a folder and select games, then press **Send PKG**.
2. **PS4 Console** above the queue auto-selects when a PS4 is detected (via LAN sweep, saved-IP probe, console selection, or live probe) so PS4 installs run strictly one-by-one (a PS5 queues natively, a PS4 does not). You can still toggle it manually if needed — manual overrides are respected per IP across background probes, and switching to a recognized PS5 automatically clears an auto-selected **PS4 Console** state.
3. What happens per mode:
   - **`:12800` (flatz RPI / nexHEN)**: the PC posts a clean `.pkg` URL (`/pkg/<id>.pkg`) to `http://<ps4>:12800/api/install` — percent-encoded first for flatz RPI compatibility, with an automatic raw-scheme URL retry on nexHEN's HTTP `400` validation reply. nexHEN streams directly via PS4 BGFT (including >4 GB single URLs without spawning `elfldr`). Failed `:12800` replies are logged to `push-debug.log` before falling back to GoldHEN.
   - **GoldHEN**: payload injection over the binloader ports, then the PS4 pulls the PKG from your PC. If the console reports a BGFT error (`0x80990033`), it couldn't reach `http://<pc-ip>:9898` — check the firewall rule and that the PC IP in the app is your real LAN address.
4. The queue row stays live and tracks served bytes until the download finishes. Using **⏸ / ▶** or **✕** works safely across every PS4 transport:
   - **nexHEN `:12800`:** Resolves the task via `GET /state` and sends native remote `POST /pause?id=`, `POST /resume?id=` (falling back to `/retry?id=` if needed), and `POST /cancel?id=`, stopping BGFT cleanly with zero PC HTTP traffic and without deleting the PS4 task (falling back to HTTP keepalive trickle if the remote RPC fails).
   - **flatz RPI `:12800`:** Saves `task_id` from `/api/install` and controls the console via `/api/pause_task` and `/api/resume_task` (with HTTP keepalive trickle fallback).
   - **BinLoader (`:9090` / GoldHEN):** Pauses non-destructively with a PC-side HTTP keepalive trickle (1 byte every 5 s) so PS4 BGFT sockets stay alive across long pauses and resume immediately at full LAN speed; Cancel (`✕`) immediately aborts active or paused sockets and revokes `/json/` manifests (`404`).
   - **Queue & archive safety:** While a PS4 row is paused, **`PS4 Console`** sequential mode (strictly one-by-one PS4 installs) holds the queue gate instead of auto-advancing. Pause/Resume works across `"queued"`, `"preparing"`, `"extracting"`, and `"sending"`, survives **Clear done**, suppresses the 10-minute stall watchdog and 30-minute timeout eviction while paused, uses coverage-aware completion (`IsTransferComplete`) after resumed plain `.pkg` pulls, and defaults the toolbar button to **`⏸ Pause all`** when the queue is empty or has no pausable rows (switching to **`▶ Resume all`** only when paused rows are waiting and none are running). Compressed archive streams freeze read-ahead eviction (96 MiB ring, `~112 MiB` total bounded RAM including the 16 MiB immutable prefix cache, up to a 48 MiB rollback reserve) so resumed transfers continue from RAM without reopening from byte 0, and catalog archive pulls suppress idle eviction while paused and recover cleanly past 1 GiB.

No FTP is involved on either console — all transfers are plain HTTP from the PC's file server (port `9898`).

---

## LAN connection

### Method 1 — Through a router

The easiest option — connect both your PC and console to the same router.

```
PC ─────┐
        ├── Router
PS5/PS4 ┘
```

You don't need to configure IP addresses manually.

1. Connect your PC to the router using Ethernet or Wi-Fi.
2. Connect your PS5/PS4 to the same router.
3. Start the receiver (PS5) / nexHEN, RPI, or GoldHEN (PS4) on the console.
4. Open PKG Sender — it discovers the console on your local network automatically.

### Method 2 — Direct Ethernet connection

PC straight to PS5/PS4 with an Ethernet cable, no router.

```
PC ───────── Ethernet ───────── PS5/PS4
192.168.10.1                  192.168.10.2
```

Because there is no router providing DHCP, you must manually assign an IP address to both devices.

**1. Set the PC IP address.** On Windows: Settings → Network & Internet → Ethernet → IP assignment → Edit. Select Manual, enable IPv4, and enter (on Linux, use the IPv4 → Manual tab of your network settings, e.g. NetworkManager):

- IP address: `192.168.10.1`
- Subnet mask: `255.255.255.0`
- Gateway: leave empty
- DNS: leave empty

**2. Set the console IP address.** Configure the console's Ethernet connection with:

- IP address: `192.168.10.2`
- Subnet mask: `255.255.255.0`
- Gateway: leave empty
- DNS: leave empty

The important part is that both devices are on the same subnet (`255.255.255.0`).

**3. Start the receiver** on the console, then launch PKG Sender on your PC. In the app pick the PC address from the PC box, then press **Send receiver** — it finds the console on the LAN itself and starts the receiver.

> ⚠ Do NOT leave a direct cable on automatic IP assignment. Windows or the console may fall back to a `169.254.x.x` address when no DHCP server is available — PKG Sender ignores these automatic link-local addresses on purpose. If the cable is plugged in but nothing is found, this is almost always the cause.

---

## Features

- Zero-config networking: auto PC address, console auto-detect at startup with switch prompt, live status dot; **Send receiver** finds the console itself when the IP is unknown or stale
- **Send receiver**: one click — the app finds the console on the LAN itself when the IP box is empty or stale (sweeps :8084 PLDMGR, :9021 elfldr, :12800 receiver), switches to it, pushes the built-in `pkg-receiver.elf` through Payload Manager (:8084 HTTP upload + launch) or elfldr (:9021 raw ELF), and waits for it on :12800 — no manual IP typing, no manual ELF copy into a payload manager
- Right-click any game card or queue row: **Open file location** in Explorer, copy path / file name / Title ID, send PKG or copy images straight from the menu, and jump to the game's updates & DLC family
- PS5 updates (LIH delta packages) show up as UPDATE cards; if the PS5 refuses a package the queue row fails fast with the SCE error code and a hint (wrong base version, missing base, no space, …)
- Library: cover art, Title ID, version, size; filter PS5/PS4, sort name/size, search with in-bar clear (✕)
- **Zero-extraction archive streaming:** Stream `.pkg` files straight from `.zip` (Store & Deflate), `.7z`, and `.rar` (RAR4/RAR5) archives — including multi-volume, solid, and encrypted/header-encrypted sets — with zero `%TEMP%` extraction by default (`~112 MiB` total bounded RAM: 16 MiB immutable prefix cache + 96 MiB ring buffer with up to a 48 MiB rollback reserve on pause), multi-PKG picker and session-only password dialogs, pause-safe lazy console-browser `/catalog` sources (recovering cleanly past 1 GiB), and an optional temp extraction cache in **Settings**
- **PS4 nexHEN `:12800` & LAN discovery:** LAN discovery recognizes PS4 `:12800` (nexHEN / flatz RPI) alongside GoldHEN (`:9090`), recognizes nexHEN's HTTP `405` `/api` probe alongside flatz RPI, auto-retries with raw-scheme URLs on nexHEN HTTP `400`, streams >4 GB single URLs directly to PS4 BGFT without `elfldr`, and logs `:12800` failures to `push-debug.log` before falling back to GoldHEN
- **`PS4 Console` auto-select:** Automatically ticks **`PS4 Console`** when a PS4 is recognized (via LAN sweep, saved-IP probe, console selection, or live probe), respects manual overrides per IP across background probes, and automatically clears an auto-selected **`PS4 Console`** state when switching to a recognized PS5
- **PS4 pause, resume & cancel:** Native remote Pause/Resume/Cancel on nexHEN `:12800` (`POST /pause?id=`, `/resume?id=` with `/retry?id=` fallback, `/cancel?id=` via `GET /state`, falling back to trickle), `task_id` `/api/pause_task` / `/api/resume_task` on flatz RPI `:12800` (with trickle fallback), non-destructive HTTP keepalive trickle pause (1 byte / 5 s) + immediate Cancel (`✕`) socket abort and `/json/` manifest `404` revocation on BinLoader (`:9090` / GoldHEN), **`PS4 Console`** sequential queue-gate holding, **Clear done** / 10-minute stall / 30-minute timeout protection, coverage-aware completion (`IsTransferComplete`) after resumed plain `.pkg` pulls, and frozen archive read-ahead with up to a 48 MiB rollback reserve (96 MiB ring)
- Add games three ways: **Scan drives…**, **+ Add folder**, or **drag & drop** `.pkg` files, `.zip`/`.7z`/`.rar` archives, or folders onto the window
- Family linking: updates and DLCs stay glued to their base game (exact Title ID — regions stay separate); 🔗 chip shows the family, click to filter, click again to go back
- Section tabs **All / Games / Updates / DLC / Images**: the DLC tab shows one folder per game (cover, DLC count, size) and base-game cards link straight to their Updates and DLC sections
- Send queue with per-file progress, pause/resume across `"queued"`, `"preparing"`, `"extracting"`, and `"sending"`, **`"⏸ Pause all"`** / **`"▶ Resume all"`** (defaulting to **`"⏸ Pause all"`** when empty or no rows are pausable), reorder, retry, and **Clear done** (clears orphaned rows while keeping active and paused resumable transfers)
- Image copies with live progress, receiver-side pause, and real cancel (partial kept for resume)
- Console browser page (PS5): logo header, 5-column grid, platform badges, details modal, install-all queue, copy progress with pause/cancel
- Self-updating: silent check at startup, footer button lights up on new release (off switch in About for offline PCs)
- Guide window with setup + troubleshooting, first-run About

---

## Receiver API (PS5)

The receiver listens on `http://<console-ip>:12800`. File paths are jailed
under `/data/homebrew`. This API is not stable and may change between versions.

| Method | Path | Input | Reply |
| ------ | ---- | ----- | ----- |
| GET | `/api` | — | probe (online check, no action) |
| GET | `/api/status` | — | `{"busy":bool,"active":N,"pull":bool,"pullName","pullGot","pullWant","pullPaused":bool}` |
| GET | `/api/pc` | — | `{"pc":"1.2.3.4","age":N}` (last PC announce, `age` -1 = never) |
| GET | `/api/version` | — | `{"build":"..."}` (compare with the page header) |
| GET | `/api/space` | — | `{"free":N,"total":N}` (`/data` bytes) |
| GET | `/logo.png`, `/favicon.ico` | — | sender logo PNG |
| POST | `/api/install` | `{"packages":["<url>"],"name":"...","icon_url":"..."}` (`name`/`icon_url` optional) | `{"status":"success"}` or `{"status":"fail",...}` |
| GET | `/install?url=` | PKG URL as query arg (+`name`, `+icon`) | starts install, plain-text reply |
| GET | `/api/files/stat?path=` | remote path | `{"exists":bool,"size":N}` |
| POST | `/api/files/pull` | `{"url":"http://pc:9898/pkg/id","path":"/data/homebrew/f.pkg","mode":"overwrite"/"resume"}` | `{"ok":true,"started":true}` + console toast on finish |
| POST | `/api/pull/pause` | `{"paused":1/0}` | `{"ok":true,"paused":bool}` |
| POST | `/api/pull/cancel` | `{}` | `{"ok":true,"cancelled":true}` (partial stays for resume) |

File-explorer endpoints (`/api/fs/*`, Files tab) are temporarily disabled in the receiver.

Discovery: the receiver broadcasts `PKGSENDER v1` to UDP `255.255.255.255:12801`
every 3 seconds.

## Console library (pkg remote installer, PS5)

Browse and install the scanned PC library from the console's own browser —
no need to walk back to the PC:

1. In PKG Sender, scan your folders, then press **Share to console**. The status
   bar shows the catalog URL (`http://<pc-ip>:9898/catalog`). While shared,
   the PC also broadcasts `PKGSENDER-PC <pc-ip>:9898` to UDP `255.255.255.255:12802`
   every 3 seconds, so the console finds it automatically (no manual IP entry).
2. On first run the receiver installs a **pkg remote installer** shortcut on
   the PS5 home screen (Media category, `PKGS12800`). Open it — or browse to
   `http://<console-ip>:12800/` manually.
3. **Games tab**: base games only (alphabetical, with covers, sizes and IDs);
   click a base game for details and its updates/DLCs, each with its own Install
   button, or **Install all** for the whole family. Search filters by title or
   Title ID; chips filter PS5/PS4.
4. The **Images** tab shows disc images (exfat/ffpfsc/ffpkg) with a
   **Copy to homebrew** button each, plus live progress with Pause/Cancel.

Published endpoints on the PC file server (`:9898`, CORS-open):

| Method | Path | Reply |
| ------ | ---- | ----- |
| GET | `/catalog` | `[{"id","title","titleId","version","size","sizeText","role","familyKey","platform","format","file","hasIcon"}]` (`role` = Game/Patch/DLC/Image) |
| GET | `/icon/{id}` | cover PNG (`image/png`) |
| GET | `/pkg/{id}` | file bytes (range-capable, same as pushes use) |

---

## Credits

- [ps5-web-file-manager](https://github.com/owendswang/ps5-web-file-manager)
  (GPL-3.0) — the home-screen web-shortcut launcher idea; reimplemented here,
  no code copied.
- [seregonwar/zftpd](https://github.com/seregonwar/zftpd) (MIT) - pointed at
  PS5 TCP socket-buffer tuning as the fix for slow bulk transfers; our
  pull-downloader buffering was rewritten from scratch, no code copied.

## Contributors

- [Friauche](https://github.com/Friauche) - PS5 firmware 10+ / 14.x receiver
  hardening (BCD firmware detection, ucred/caps elevation, authid fallback),
  integrated into receiver `20261227-05`.
- [AfonsoNeto](https://github.com/AfonsoNeto) - Linux tar.gz / AppImage support
  and Arch AUR instructions.
- [AldySan](https://github.com/AldySan) - wired NIC preference, last-folder
  picker, backport/CNT parsing and the Retry failed button.

## Support

If you enjoy what I build and want to support my work, you can donate — every bit means a lot. 💙

<a href="https://coffeebede.com/loopayeh" target="_blank" rel="noopener"><img src="https://coffeebede.com/banner.svg?u=loopayeh" width="468" height="100" alt="برام یه قهوه بخر" /></a>

[☕ برام یه قهوه بخر — coffeebede.com/loopayeh](https://coffeebede.com/loopayeh)
*(🇮🇷 برای ایران — حمایت تومانی)*

- USDT (BEP-20) *(🌍 بین‌المللی)*: `0x839a30D52Ef7D2b53e818b9931efd7FE6F472e50`
  ([send via TrustWallet](https://link.trustwallet.com/send?coin=20000714&address=0x839a30D52Ef7D2b53e818b9931efd7FE6F472e50&token_id=0x55d398326f99059fF775485246999027B3197955))
- More: [loopayeh.github.io](https://loopayeh.github.io/)

## Troubleshooting

- **● Not connected (red)** — the receiver isn't answering. Press **Send receiver** (it stays blue while disconnected): it scans the LAN for the console (Payload Manager :8084, elfldr :9021 or a running receiver) and sends the receiver there itself. Once the dot is green, pick games and press **Send PKG**. On the console page, `page X • receiver Y` mismatch means the same thing.
- **○ No network (gray)** — this PC has no active LAN/Wi-Fi.
- **Push goes through but download never starts** — allow inbound TCP port 9898: on Windows in Windows Firewall (the installer adds this rule plus UDP 12801 for beacons); on Linux, e.g. `sudo ufw allow 9898/tcp` or `sudo firewall-cmd --permanent --add-port=9898/tcp`.
- **Console IP keeps changing (DHCP)** — just press **Send receiver**: it scans the LAN, switches to the console's new address and starts the receiver. Reopening the app also auto-detects a running receiver and offers the new address.
- **Image cards without covers** — the header bridge needs `pkgviewer.py` next to the installed app (ships since 1.2.5) plus a Python with `mkpfs`; rescan after installing.
- **PS4 `:12800` push falls back to GoldHEN or fails** — check `push-debug.log` under `%AppData%\PkgSender\` (Windows) or `ApplicationData/PkgSender/` (Linux) for the exact `[rpi] ok=False` reply returned by nexHEN or flatz RPI.
- **Split or encrypted archives fail to open** — keep all volumes (`.7z.001`+, `.part1.rar`+, `.rar`/`.r00`+, `.zip.001`+, `.z01`+`.zip`) in the same folder with matching filenames; passwords entered in the prompt are kept in memory for the current session only.

## Build from source

Needs .NET 8 SDK (+ Inno Setup 6 for the installer):

```bat
Build-Release.bat
```

This publishes a self-contained single-file build to `dist\`, copies in `pkg-receiver.elf` + `pkgviewer.py`, and, if `iscc` is available, produces `PkgSender-Setup-X.Y.Z.exe`. The PS5 receiver rebuilds with the ps5-payload-sdk toolchain:

```sh
cd payload && make PS5_PAYLOAD_SDK=/path/to/ps5-payload-sdk
```

On Linux the tar.gz and AppImage artifacts build with .NET 8 SDK only (`DOTNET=/path/to/dotnet ./Build-Release.sh` if the SDK is not on `PATH`):

```sh
./Build-Release.sh
```

This publishes linux-x64 to `dist/` and produces `PkgSender-X.Y.Z-linux-x64.tar.gz` and `.AppImage` there (the AppImage step downloads `appimagetool` when it is not installed). The `.deb` is built separately by the `Linux .deb` CI workflow.

Automated tests (215 tests covering archive discovery/multi-volume resolution, PKG header parsing, HTTP Range streaming and pause/revoke in `RangeFileServerTests.cs`, streaming and coverage hardening in `ArchiveHardeningTests.cs`, compressed & catalog archive pause/resume in `ArchivePauseResumeTests.cs`, `TransferManager` archive pipelines, loopback flatz & nexHEN `:12800` install and remote pause/resume/cancel RPC mocks in `Ps4InstallerRpiTests.cs`, `PS4 Console` auto-select state transitions in `Ps4ConsoleSelectionTests.cs`, `NetDiscovery`, `ReceiverDeployer`, and the updater version/asset/network/Linux tar.gz contracts) run with:

```sh
dotnet test tests/coretests/CoreTests.csproj
```

## How updates work

The app checks GitHub releases for a `PkgSender-Setup-*.exe` asset newer than its own version. **Download + Install** fetches it to a temp dir, launches it silent, and exits so Setup can overwrite the running app.

On Linux it looks for the `PkgSender-*-linux-x64.tar.gz` asset instead: a portable (tar.gz) install is swapped in place — the new binary lands next to the old one (kept as `PkgSender.old`, removed on next start) and the app restarts itself. The official `.deb` and AppImage installs skip the in-place swap and ask for the usual package/update path.
