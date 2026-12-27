# pCUE — handover (canonical)

## 2026-12-27 — 1.7.7 publication verified

PR **#45** merged into `master` as `192eea2f8a1edc41b15876dbdb31321af38c48a0` (feature `5d55857`). Public tag
**v1.7.7** points there: https://github.com/crmaris/pCUE/releases/tag/v1.7.7 , with all eight assets (Windows
setup + portable ZIP, Linux `.deb` + portable `.tar.gz`, and all four `.sha256` sidecars). Anonymous downloads
re-hashed byte-identical to local hashes:
- `pCUE_1.7.7_setup.exe`: `4782BA66F679A389F951C8FFCDBCCEEAF55C6C048A41B6961960D0B551EB32DA` (2,687,027 bytes)
- `pcue-linux_1.7.7_amd64.deb`: `B2D639737E9A35EFBBA212FBCA01A92197E34C5F727DE499C56A115C9909393B` (43,469,088 bytes)
- `pCUE_1.7.7_linux-x64.tar.gz`: `B318E05F451AA588EEA14D3A3E4EACE7A0CDEED85257CE060D7AF71C49C9801A` (43,467,587 bytes)

Update feed: `crmaris/powenetics-updates` PR **#26** (`881e7655abc68012ce30a188de96224502d38e92`, versions/URLs/hashes)
and PR **#27** (`29fc813df84f0fa0d4d0afa8a5442a2ad4fe9421`, 1.7.7 release notes) merged into `main`; both
`apps.pcue` and `apps.pcue-linux` serve `1.7.7` with matching URLs, SHA-256 digests and notes, and every other
entry is unchanged. Verified anonymously against commit-pinned `components.json` and parsed with
`linux/packaging/update-linux.py` (`release_entry(doc, "1.7.6")`). Nothing was installed locally and no physical
hardware was touched.

## 2026-12-27 — Architecture decomposition, remote staleness, Linux recovery exit dialog, and docs refresh, 1.7.7

Follow-up maintainability and operator-UX release implementing all software-only improvements identified in
the 1.7.6 review without altering pinned dependencies (`HidSharp 2.1.0`, `LibreHardwareMonitorLib 0.9.4`),
`AssemblyVersion` (`1.1.0.0`), `MainWindow.xaml` geometry, Linux lock files, or `shared/*` canonical
revision-7 hashes.

- **Windows `MainWindow` decomposition (`pCUE/MainWindow.xaml.cs`, `MainWindow.Remote.cs`,
  `MainWindow.Tachometer.cs`, `MainWindow.Updates.cs`, `Monitoring/CpuMonitorService.cs`,
  `Monitoring/RunStatSet.cs`, `Remote/LocalUiStateStore.cs`, `pCUE.csproj`):**
  - Reduced `MainWindow.xaml.cs` from 3,330 lines to 1,302 lines by splitting subsystem handlers into focused
    partial files (`MainWindow.Remote.cs`, `MainWindow.Tachometer.cs`, `MainWindow.Updates.cs`).
  - Extracted `RunStat` / `RunStatSet` into WPF-free `pCUE/Monitoring/RunStatSet.cs` (with configurable
    rollover budget and thread-safe reads/writes/resets).
  - Extracted LibreHardwareMonitor `Computer` lifecycle and background polling into
    `pCUE/Monitoring/CpuMonitorService.cs` (exposing the shared `Computer` instance to
    `CoolingControllersWindow` and disposing cleanly on window close).
  - Replaced the 15 loose `savedLocal*` fields on `MainWindow` with `pCUE/Remote/LocalUiStateStore.cs`
    (`LocalUiSnapshot`).
- **Visible remote telemetry staleness on Windows & Linux (`pCUE/Remote/PcueRemoteModels.cs`,
  `PcueRemoteClient.cs`, `MainWindow.Remote.cs`, `MainWindow.xaml.cs`, `linux/MainWindow.cs`):**
  - Backed `PcueRemoteClient.LastSnapshotUtc` with `Interlocked` ticks and added shared
    `RemoteTelemetryFreshness` (`StaleThresholdSeconds = 3.0`, culture-invariant `· stale (Ns ago)` suffix).
  - Both Windows (`Set_Min_Max_AVG_timer_Tick` → `UpdateRemoteStalenessUi`) and Linux (`Poll`) now surface
    the staleness age once ≥ 3 s pass without a fresh SSE snapshot, before the 15 s hard inactivity
    disconnect trips, and clear back to live status as soon as a fresh snapshot arrives.
- **Linux failed-recovery exit escape hatch (`linux/MainWindow.cs`, `LINUX.md`):**
  - Window close still attempts automatic `native.Restore(...)` first. If restore fails (e.g., missing or
    disconnected USB controller), pCUE Linux now shows a modal confirmation dialog defaulting to **Stay open
    (retry restore)** while offering **Exit with recovery pending**, which disposes live handles/locks
    cleanly without requiring `kill -9` and preserves both `cooling-recovery.json` and
    `/var/lib/pcue-linux/recovery/recovery-<uid>` until restoration succeeds on a subsequent launch.
- **Stale UI & documentation labels refreshed (`pCUE/MainWindow.xaml`, `COOLING-CONTROLLERS.md`,
  `shared/README.md`, `LINUX.md`):**
  - Updated `MainWindow.xaml` cooling-controllers summary caption (same `Margin="218,685,0,0"` and
    `Width="386"`) to `"CORE / XT · LINK · IO · OCTO · Mainboard · Experimental"`.
  - Updated `shared/README.md` parity section to reflect manifest revision 7 and all four conformance
    suites; updated `COOLING-CONTROLLERS.md` to accurately reflect enabled iCUE LINK percentage control
    (refused while `iCUE.exe` runs; physical validation scope noted); updated `LINUX.md` for failed-restore
    exit confirmation and remote staleness visibility.
- **New unit tests (`tests/RemoteProtocolTests/Program.cs`, `linux/tests/Program.cs`):**
  - Added `RunStatSet` (non-positive/non-finite ignore, Min/Max/Avg, rollover boundary, concurrent access)
    and `RemoteTelemetryFreshness` (culture-invariant threshold/formatting) checks on Windows.
  - Added Linux `.NET 10` checks for `RemoteTelemetryFreshness` parity and simulated exit-with-pending-recovery
    persistence across session dispose + fresh `NativeSession` reopen.

Validation (local/offline, no hardware touched):
- Python updater tests: 5/5 passed (`artifacts/validation-1.7.7/linux-python-tests.log`).
- Full Windows `scripts/Invoke-LocalCI.ps1 -NoPack`: passed — Debug build with unchanged 4-warning baseline,
  release artifact guard, shared revision-7 manifest & conformance (62 CORE / 67 LINK / 158 IO / 3281
  peripheral + recovery/panel), RPM hold & optical 28/28, acquisition 72/72, remote protocol + Authenticode +
  `RunStatSet`/`RemoteTelemetryFreshness` + stalled SSE, bench dry-run, CLI e2e 17/17, UI layout 18 + 121
  zero overlaps, Sync + cooling interlocks (`artifacts/validation-1.7.7/local-ci.log`).
- Linux locked `.NET 10` (`-r linux-x64 -p:RestoreLockedMode=true -warnaserror`, lock files unchanged) +
  native WSL execution: 0 warnings, 61/61 checks passed (`artifacts/validation-1.7.7/linux-dotnet-tests.log`).

One Release pack auto-bumped `AssemblyFileVersion` 1.7.6 → **1.7.7** (`AssemblyVersion` stays `1.1.0.0`):
- `artifacts/pCUE_1.7.7_setup.exe` (unsigned, 2,687,027 bytes): SHA256 `4782BA66F679A389F951C8FFCDBCCEEAF55C6C048A41B6961960D0B551EB32DA`
- `artifacts/pCUE_1.7.7_portable.zip` (740,849 bytes, 7 entries): SHA256 `5DB8BFF793FD9C74803699FBBA8B148675756C4E9AE67108E92345E2DD65667E`
- staged `pCUE.exe` (519,680 bytes): SHA256 `E791EC9AAC6C293C2E5830CEE23434E03F02295BAD6FFDBFE5158FFF44E1D0AA`
- `artifacts/pcue-linux_1.7.7_amd64.deb` (43,469,088 bytes): SHA256 `B2D639737E9A35EFBBA212FBCA01A92197E34C5F727DE499C56A115C9909393B`
- `artifacts/pCUE_1.7.7_linux-x64.tar.gz` (43,467,587 bytes, extracted ELF reports `pCUE Linux 1.7.7`): SHA256 `B318E05F451AA588EEA14D3A3E4EACE7A0CDEED85257CE060D7AF71C49C9801A`

All four sidecars verified; `artifacts/validation-1.7.7/` retains all build, test and package verification logs.
No physical bench hardware was touched and nothing was installed locally.

## 2026-12-27 — 1.7.6 publication verified

PR **#43** merged into `master` as `b02b7c9a930471ed94d157a97ca34776d0737b2b` (feature `348645e`). Public tag
**v1.7.6** points there: https://github.com/crmaris/pCUE/releases/tag/v1.7.6 , with all eight assets (Windows
setup + portable ZIP, Linux `.deb` + portable `.tar.gz`, and all four `.sha256` sidecars). Anonymous downloads
re-hashed byte-identical to local hashes:
- `pCUE_1.7.6_setup.exe`: `82ECC79D91099E78FEC2A0689D84B492CA20433A889CC5899BC184B0FF4CBA2A`
- `pcue-linux_1.7.6_amd64.deb`: `8BD67099782E130C11D208F7B9B3EDA351A370E398BA586392256294E0461E5D`
- `pCUE_1.7.6_linux-x64.tar.gz`: `40BEF36335382607321F32FA8398B213EBF81ADD13590B0925B40883CC427D66`

Update feed: `crmaris/powenetics-updates` PR **#24** merged as `42290e19b8418bc5951217ae9c4fdea999e657b7`;
both `apps.pcue` and `apps.pcue-linux` serve `1.7.6` with matching URLs and SHA-256 digests, and every other
entry is unchanged. Verified anonymously against the commit-pinned `components.json` and parsed with
`linux/packaging/update-linux.py`. Nothing was installed locally and no physical hardware was touched.

## 2026-12-27 — Code audit reliability & correctness fixes (Windows, Linux, CLI, bench validator), 1.7.6

Full codebase audit (direct inspection plus one read-only Codex `gpt-6.2-sol` pass) fixed confirmed objective
defects across the Windows WPF app, Linux Avalonia port, remote/updater/tachometer layers, CLI and bench
validator without changing pinned dependencies (`HidSharp 2.1.0`, `LibreHardwareMonitorLib 0.9.4`),
`AssemblyVersion` (`1.1.0.0`), `MainWindow.xaml` layout or `shared/*` canonical revision-7 hashes.

- **Windows UI & lifecycle (`pCUE/MainWindow.xaml.cs`, `App.xaml.cs`, `Diagnostics/AppLog.cs`,
  `CoolingControllersWindow.cs`):**
  - Initialize `Tach_Source_Combo` from saved `Tach_Source` in `Window_Loaded` (1.7.5 started with
    `OpticalTachometer` active while showing `UT372 (USB HID)`).
  - Chain `commander.Disconnect()` after `acquisition.RevokeAsync(...)` in `DisconnectCommanderPro` so an
    active lease never throws an unhandled `InvalidOperationException` on the UI thread.
  - Synchronize `RunStatSet` and `latestCpu*` across the LHM background poll task and UI thread (prevents
    TOCTOU crashes on rollover/reset).
  - Replace `Environment.TickCount` + blocking `Dispatcher.Invoke` in `CommanderDeviceListChanged` with
    monotonic `Stopwatch.GetTimestamp()` and `volatile bool autoConnectEnabled`.
  - Sync `acquisitionFanModes`/`fanModeWriteOk` during `Commander_Pro_READ_FAN_MODEs` without redundant
    write-back on Open, and make remote `SetFanMode` work cleanly when the dropdown is already at the target
    index.
  - Factor `TryOpenCommander(bool showDialog, out string error)` so remote `/commander/open` and auto-connect
    never block a headless bench with a modal `MessageBox.Show`.
  - Drain stdout/stderr asynchronously in `RunSchtasks` and revert/skip saving `AutoStart1` when task creation
    fails.
  - Guard `Settings.Default.Upgrade()` behind a one-time `SettingsUpgraded` user setting so existing older
    `user.config` files cannot overwrite current settings on every launch.
  - Serialize `AppLog` file writes and rotation under a dedicated `FileGate` (separate from in-memory `Gate`)
    so concurrent threads cannot corrupt `StreamWriter` buffers or race with rotation disposal.
  - Recognize iCUE LINK stored mode `1` (fixed RPM) in `CoolingControllersWindow.Present()`.
- **Hardware, control & tachometers (`CommanderProDevice.cs`, `FanRpmHoldController.cs`,
  `PwmAcquisitionController.cs`, `HidTachometer.cs`):**
  - Clear `_in` before write reads and check `_stream.Read(_in) >= 2` in `WriteFanPowerNoLock`,
    `WriteFanSpeed` and `WriteFanDetectionType` so short/empty replies never reuse stale `_in[1] == 0x00`;
    validate `channel` in `WriteFanDetectionType`; clear `_lastCommandedDuty[ch] = -1` on accepted
    `WriteFanSpeed` and clear `_lastCommandedDuty`/`FirmwareVersion` on `Disconnect()`.
  - Keep `FanRpmHoldController` local `duty` aligned with accepted writes on the initial `ApplyDuty`, so a
    rejected/cancelled start does not report unaccepted `StartDuty`.
  - Wrap `ForceZero()` on the `hardware-rpm` → percent transition in `PwmAcquisitionController.SetTarget`
    with immediate `Terminate("Fault", ...)` and format `Fingerprint()` with `CultureInfo.InvariantCulture`.
  - Route `HidTachometer` inventory/first-report diagnostics through `AppLog.Debug` (so Release Debug logging
    matches `README.md`), reset `_readFailures`/`_reportsSinceFrame` on disconnect, and raise
    `ConnectionChanged`/`ReadingChanged` outside locks.
- **Remote API, client, discovery & updater (`RemoteControlServer.cs`, `PcueRemoteClient.cs`,
  `DiscoveryBeacon.cs`, `AppUpdateService.cs`):**
  - Use `CultureInfo.InvariantCulture` in `/hold/config` and parameter parsing (fixes 10× decimal corruption
    on comma-decimal locales), ignore `?token=` when detecting `/hold/config` reads vs mutations, and accept
    JSON bodies on `POST /log/level`.
  - Add a bounded line reader (1 MiB enforced while streaming) and 15 s inactivity timeout in
    `PcueRemoteClient` so half-open/stalled SSE streams trigger reconnect; snapshot `_http`/`_lifetime` under
    `_sessionLock`; use per-call `JavaScriptSerializer`; null-guard `SetTachSourceAsync`; make `DiscoverAsync`
    ignore stray packets and observe cancelled receives.
  - Switch `DiscoveryBeacon.AllowReply` to monotonic `Stopwatch` ticks keyed by sender IP, dispose `_udp` on
    bind failure, and mark `IsRunning` volatile.
  - Enforce post-redirect HTTPS checks, cancellation and 1 MiB cap in `AppUpdateService.CheckAsync`, plus
    post-redirect HTTPS and atomic temp-file verification in `DownloadVerifiedInstallerAsync`.
- **Linux port (`linux/MainWindow.cs`, `LinuxTarget.cs`, `LinuxSensors.cs`, `update-linux.py`):**
  - Fix Commander CORE `EXT pump` mapping from index `6` to index `0` (the real AIO/EXT pump channel) so
    channel 0 gets the locked Pump role + 25% minimum and Fan 6 is no longer mislabelled.
  - Capture `holdFan.SelectedIndex` and `holdRpm.Value` on the Avalonia UI thread before `Task.Run` in
    `StartHold` (fixes `InvalidOperationException: Call from invalid thread`).
  - Persist a `LinuxSensors` instance in `MainWindow` for native controllers (fixes permanent `"N/A"` CPU
    load) and isolate per-hwmon/per-temp read errors in `LinuxSensors.Read()`.
  - Move `PreparePortableAsync` outside the `operations` semaphore so buttons stay responsive during portable
    update downloads; clear `nativeActive`/stale RPMs after a failed native write and keep pending-recovery
    notices ahead of update notices.
  - Capture local `channel` in `LinuxTarget.StartHold`, track accepted hold duties in `values[]`, and align
    `hold.duty`/`dutySource` (`"loop"`/`"tracked"`/`"unknown"`) with Windows.
  - Enforce HTTPS on manifest redirects in `update-linux.py`, refuse portable replacement of directories
    holding unrelated user files/folders, and fix `linux/tests/test_updater.py` temp-dir creation.
- **CLI & bench validator (`tools/pcue-cli.ps1`, `tools/bench-validate.ps1`, `scripts/Test-CliE2E.ps1`):**
  - Send `POST` for `pcue debug` and `pcue loglevel <lvl>` (previously failed with HTTP 405 against 1.6.0+).
  - Guard `bench-validate.ps1` against stopping an existing operator hold, wrap hold/tach cleanup in
    `finally`, restore unassigned tach (`0`) and connection state independently, and exit 1 on any `FAIL`.

Validation (local/offline, no hardware touched):
- Python updater tests: 5/5 passed (`artifacts/validation-1.7.6/python-updater.log`).
- Full Windows `scripts/Invoke-LocalCI.ps1 -NoPack`: passed — Debug build with unchanged 4-warning baseline,
  release artifact guard, shared revision-7 manifest & conformance (62 CORE / 67 LINK / 158 IO / 3281
  peripheral + recovery/panel), RPM hold & optical 28/28, acquisition 72/72, remote protocol + Authenticode +
  stalled SSE, bench dry-run, CLI e2e 17/17, UI layout 18 + 121 zero overlaps, Sync + cooling interlocks
  (`artifacts/validation-1.7.6/local-ci.log`).
- Linux locked `.NET 10` (`-r linux-x64 -p:RestoreLockedMode=true -warnaserror`, lock files unchanged) +
  native WSL execution: 0 warnings, 55/55 checks passed (`artifacts/validation-1.7.6/linux-tests.log`).

One Release pack auto-bumped `AssemblyFileVersion` 1.7.5 → **1.7.6** (`AssemblyVersion` stays `1.1.0.0`):
- `artifacts/pCUE_1.7.6_setup.exe` (unsigned, 2,686,159 bytes): SHA256 `82ECC79D91099E78FEC2A0689D84B492CA20433A889CC5899BC184B0FF4CBA2A`
- `artifacts/pCUE_1.7.6_portable.zip` (739,809 bytes, 7 entries): SHA256 `37BE4C2FBC2152A0CA51C852D6C21D39C3CA31FF7417BDC7BC61DE8B49DD2202`
- staged `pCUE.exe`: SHA256 `F1320D119CF6936727F605BD7EEEB7A895901DC1A288946F55EFD947CA43B063`
- `artifacts/pcue-linux_1.7.6_amd64.deb` (43,466,758 bytes): SHA256 `8BD67099782E130C11D208F7B9B3EDA351A370E398BA586392256294E0461E5D`
- `artifacts/pCUE_1.7.6_linux-x64.tar.gz` (43,465,239 bytes, extracted ELF reports `pCUE Linux 1.7.6`): SHA256 `40BEF36335382607321F32FA8398B213EBF81ADD13590B0925B40883CC427D66`

All four sidecars verified; `artifacts/validation-1.7.6/` retains all build, test and package verification logs.
No physical bench hardware was touched and nothing was installed locally.

## 2026-12-16 — 1.7.5 publication verified

PR **#41** merged into `master` as `566be51fdfad463861f3ec3db6fdd3b068d27206` (feature `db02a23`, Cooling
controllers fix `dc5d907`); its tree equals the packed source. Public tag **v1.7.5** points there:
https://github.com/crmaris/pCUE/releases/tag/v1.7.5 , with setup, portable ZIP and both sidecars. GitHub's server
digests equal the local hashes, and an anonymous download of the installer re-hashed to
`9E3C4440C6D5C53761539EB266615A19080BBF06BB91530F17B45E5FE43E5805` (2,682,739 bytes).

Update feed: `crmaris/powenetics-updates` PR **#23** merged as `4c54639bb809e7710895c45063fa832c786995e0`;
`apps.pcue` is 1.7.5 with that URL and hash, `apps.pcue-linux` stays 1.7.4, every other entry byte-identical. The
anonymous commit-pinned and live `main/components.json` both serve 1.7.5. Registered Windows installs will now
update silently when cooling control is idle (the 1.7.4 unattended updater). The installed updater was not run
against the new feed (same parser and format, only the values changed). Nothing was installed and no hardware was
touched. Bench to-do: compare the optical reading with the UT372 on a real fan before trusting it.

## 2026-12-16 — RPM Logger optical tachometer as a second bench meter; Cooling controllers button visible again, 1.7.5

Owner: "include the new tachometer in pcue", then "talk to Faganas app man / to find the new tacho". The Faganas
ATX12V and New Tachometers App sessions identified it: the **RPM Logger** (Seeed XIAO RP2350 + Grove RPR-220
reflective sensor, firmware 1.3.3, repo `E:\All projects\RPM Logger`, crmaris/RPM-Logger; its README "Serial
protocol" section is the spec). Ported from Faganas 12VO's `FanSpeedBoard*`.

- **One contract for both meters:** `pCUE/Tachometer/IBenchTachometer.cs`. `HidTachometer` (UT372) implements it
  unchanged in behaviour; `OpticalTachometer` + `Tachometer/RpmLogger/{RpmLoggerProtocol,RpmLoggerDiscovery,
  RpmLoggerSerialPort}.cs` is new. The panel's **Source** selector (`Tach_Source` setting, default `ut372`) swaps
  `MainWindow.bench_tach`; the new meter starts disconnected and any hold stops. Remote: `POST /tach/source?value=
  ut372|optical` (answers within 5 s with the real outcome), status `tachometer.source/detail/reconnecting`; CLI
  `pcue tach source <ut372|optical>`. Linux refuses `optical` (Windows-only for now).
- **Read-only towards the board.** It sends only `ID?` and `CFG?`. SETID/PPR/EDGE/RATE/PMBUS write the board's
  flash, which the Faganas apps share, so they are never sent. Discovery is WMI `Win32_PnPEntity` (Ports) with the
  exact VID 2886 PID list; no other COM port is ever opened, never at 1200 baud (that reboots it into UF2).
  The `ID?` handshake is mandatory: an unflashed XIAO shares the VID/PID, answers `ERR` and prints a fake 0.0.
- **A missing reading is never 0, nor an older value.** Only `OK` (> 0) and `STOP` (exactly 0) carry a value; a line
  whose status and value disagree is rejected. Reads use only the newest report, fresh for min(3 x interval, 3 s).
  WAIT (spinning up) and LATE (slowing) are reported to the acquisition actor as `transitional` samples
  (`AcquisitionRpm.transitional`, additive in the status JSON). No battery (`batteryLow = null`).
- **Several boards:** the one with PMBus off is chosen; if any candidate is busy or silent, none is (it could be
  the optical one). After a drop it shows **Reconnecting** and waits for the same board by unique id;
  **Disconnect** gives up. A restart (sequence or uptime going backwards) starts a new sample session.
- **Acquisition:** `PwmAcquisitionController` takes the selected meter's tag (`external-hid` / `xiao-optical`,
  `ExternalFeedbackSources`) for DC leases; one meter's samples never pass for the other's. The swap runs on the
  actor thread through `RunWhileIdleAsync`, so it cannot land between a lease's feedback check and its admission,
  and is refused while a lease is active (and when still queued at shutdown). Hold starts and tach connect/
  disconnect are refused while a swap is pending.
- **Transitional gaps in acquisition:** `Tick()` tolerates a `transitional` sample from the selected meter and
  session for at most 6 s (`TransitionalGapMilliseconds`), outside capture only, earning nothing: stability and
  zero evidence restart, Stable drops to Approaching, and no write can happen because writes need fresh feedback.
  Admission, target, freeze and ambient confirmation still need a valued fresh sample. The kick and approach
  deadlines keep running through a gap: a kick due to end during one faults to zero (ending it takes a write,
  which needs a reading), and a gap seen only at its two ends is still held to 6 s. HID and Commander samples
  never set the flag, so their behaviour is unchanged.
- **Not validated against a reference instrument or on a real fan.** Treat the optical reading as unvalidated
  hardware support until it has been compared with the UT372 on the bench.
- **Cooling controllers button was invisible since 1.6.9** (`10b372d`, 1 October): it sat at the root grid's
  bottom edge (top 654, grid height 654) and was clipped, so the CORE/XT/OCTO/LINK panel had no entry point. The
  layout CI skips bounds checks by design, so it never caught it. Fixed in its own commit (grid 654 -> 686), then
  moved down with the new Source row (button top 680, grid 712, window 756). Verified by rendering.
- **Reviews:** three read-only Codex passes (gpt-6.3-astra, xhigh). The first found 7 high and 8 medium issues;
  the second showed that keeping the last reading through WAIT/LATE could admit a lease on a stale zero, plus
  swap/hold, shutdown and event-ordering races; the third confirmed those closed and found the kick/approach
  deadlines skipped during a gap and the 6 s bound unchecked on the next reading. All fixed. Not changed, by
  decision: hold steering from a repeated reading (the UT372 refreshes only every ~1.9 s, same behaviour, defaults
  tuned for it); a post-release status may pair the finished lease with the newly selected meter (a swap is
  impossible during a lease); a line buffered through a >1 s worker stall gets a fresh timestamp (needs a stalled
  process with the link open, and every write still needs continuously fresh feedback); a 100 ms WAIT between two
  actor polls is not seen (no meter is sampled faster than the actor polls).
- **For Noise Auto Testing (not changed here, NAT's own work):** (1) NAT rejects a null RPM at once during approach
  and coast-down (`RemoteFanFixture.cs`, `FanStopEvidencePolicy.cs`) and its contract has no `transitional` field
  (`FanContracts.cs`), so an optical DC run through pCUE will still abort at the first WAIT/LATE until NAT reads
  `rpm.transitional`. (2) `FanRemoteAdapter.ParseLegacy` (`FanRemoteAdapter.cs:423`) labels any assigned pCUE
  tachometer `external-hid`; it should read `tachometer.source`. NAT's protected path already accepts `xiao-optical`.

Validation (local, no hardware): full `scripts/Invoke-LocalCI.ps1 -NoPack` on a hidden desktop passed on the final
code — build with the four-warning baseline, tachometer/hold 27/27 (14 optical), acquisition 71/71 (12 new), remote
protocol incl. `/tach/source`, CLI e2e, layout 18 + 121 controls with no overlaps, sync and cooling interlocks. The
optical and acquisition suites also passed three times in a row each. Linux build 0 warnings, lock file unchanged.

One Release pack auto-bumped FileVersion 1.7.4 -> **1.7.5** (AssemblyVersion stays 1.1.0.0). Unsigned:
- `artifacts/pCUE_1.7.5_setup.exe` 2,682,739 bytes, SHA256 `9E3C4440C6D5C53761539EB266615A19080BBF06BB91530F17B45E5FE43E5805`
- `artifacts/pCUE_1.7.5_portable.zip` 735,291 bytes, SHA256 `B5721C44868C9F2E35BF1114A6D8C5AB4353966387F5F18EB6B7457A02509E89`
- staged `pCUE.exe` SHA256 `804C94BAC4E34800F9D1A55AB9FD3A3E26D56C17DC6E3204F602382BE6191C3E`

Both sidecars match and the seven ZIP entries equal the clean stage. Evidence (local, git-ignored):
`artifacts/validation-1.7.5/{local-ci.log,pack.log,packaged-validation.log,codex-review-1..3.md}`. Linux packages
stay at 1.7.4 (the optical meter is Windows-only). Nothing was installed and no hardware was touched; the bench was
off. Publication (GitHub release, `apps.pcue` feed) is recorded in the entry that follows once verified.

## 2026-10-08 — 1.7.4 Windows/Linux publication and live feeds verified

Source PR **#39** merged into `master` as
`ed7e6b4f1f173a106ba33031f7c34946fb3a21d5`; public tag **v1.7.4** points there.
Release: https://github.com/crmaris/pCUE/releases/tag/v1.7.4 . All eight assets
(four packages plus their sidecars) were downloaded anonymously and matched the
prepared bytes and GitHub server digests. Windows hashes are in the preparation
entry below. Linux Debian package `artifacts/pcue-linux_1.7.4_amd64.deb`,
43,417,204 bytes, SHA256
`A35D2FF213705611A79F9ECB8A2FB58AB6580599B981DB8DF32C0B8959D19D29`;
portable `artifacts/pCUE_1.7.4_linux-x64.tar.gz`, 43,413,238 bytes, SHA256
`EF9D4CED93C6832F5A5A52C467F3ADE6F138FD4252A315C2F038DF65B86D6F43`.

Debian metadata, all 238 portable payloads, exact staged runtime bytes, executable
modes, update timer/service, scoped USB rules, persistent recovery directory and
both sidecars passed. Both extracted executables report 1.7.4. The actual
packaged Ubuntu 22.04 X11 desktop opened/rendered at 1120x880 with no controllers
connected and was inspected; screenshot/log retained. Packaged Windows checks
passed all six update guards, pre-launch hash/tamper rejection, stable assembly
identity, file version and seven exact ZIP payloads.

Update-feed PR **#14** in `crmaris/powenetics-updates` merged as
`6becbfda745bf87aca3cbbc8ffb011d0bb019103`. Anonymous live `components.json`
reports **apps.pcue=1.7.4** and **apps.pcue-linux=1.7.4**, with matching public
URLs/hashes. Concurrent Linux Widget entries and every unrelated entry were
preserved against the latest remote base. Actual packaged Windows and Linux
updater parsers accept the live feed, offer 1.7.4 to 1.7.3 and do not reinstall
the current version. Existing Windows 1.7.3 installs need their normal initial
upgrade before the new unattended behavior is available. No app was installed,
no real unattended upgrade was run and physical Linux USB commissioning remains
pending; the feature limits in `LINUX.md` remain explicit.

Retained provenance: `artifacts/validation-1.7.4-linux/` contains package.json,
publication.json, release-assets.json, anonymous-downloads.json, live-components.json,
Windows CI/pack/package/live-updater logs, Linux tests/UI/pack/package/live-updater
logs, eight illustrative UI images and the actual native-desktop image/log.
Temporary runtime extractions, duplicate publication downloads, merged public
feed clone, empty test-only state, probes and new Linux bin/obj trees were removed
after checks; the cleanup completed after clearing read-only Git object bits.
Both merged source/feed branches were removed. No owner worktree, older evidence,
credentials, installed files, services or hardware were changed. All four new
release packages and prior owner releases/evidence remain.

## 2026-10-08 — Linux desktop and unattended updates, 1.7.4 prepared

Owner requested Linux readiness/package, then "make auto updates full auto".
`linux/pCUE.Linux.csproj` adds a .NET 10 / Avalonia 11.3.22 desktop, targeting
Ubuntu/Debian x64. It links the existing Commander PRO, HID tachometer, RPM-hold,
protocol-v2 client/server and canonical CORE/XT, LINK and OCTO wire drivers;
HidSharp stays 2.1.0 and all shared revision-7 source hashes remain unchanged.
Linux discovery validates the actual sysfs interface and stable USB topology/
serial; recovery is saved and flushed before control, reopens exact identity,
and retains failed restore. Pump commands have the existing 25% floor.
Linux CPU telemetry uses proc/hwmon. Windows-native be quiet IO, motherboard PWM,
local acoustic leases and Windows services are explicitly unavailable there.
`LINUX.md` has installation and feature boundaries. No physical Linux USB control,
unattended real upgrade, deployment or installation has been exercised.

Windows periodic updates now silently download/verify/install and restart the
registered app, without either former confirmation dialog. They defer while a
Commander, remote target, cooling panel, recovery, acquisition or RPM hold is
active. Portable/development Windows copies cannot replace a registered install.
The Auto checkbox controls periodic checks. Linux Debian packages enable a
30-minute systemd updater with a cross-runtime session lock and persistent
recovery markers; updates wait until the app closes and recovery is complete.
Portable Linux updates verify a staged runtime/version before the GUI exits,
swap the directory and restart, with failed preparation leaving the app open.
Both Linux update paths enforce HTTPS, numeric versions, exact public release
repository, SHA256 and safe archive/package identity. Feed key is `apps.pcue-linux`.

Validation: full Windows LocalCI-NoPack passed, including unchanged warning
baseline, 62 CORE / 67 LINK / 158 IO / 3281 peripheral conformance checks,
recovery, RPM/acquisition, remote/security, CLI and WPF geometry/interlocks.
Linux .NET builds have zero warnings; Ubuntu 22.04 WSL ran 54 simulated checks,
including .NET/Python lock interoperability, persistent recovery guards, exact
restore, selected remote commands and JSON parity. Four Python updater test
groups passed. Eight Linux-rendered PRO/LINK dark/light previews at widths
1120/860 passed geometry and were inspected. Default height is 880; live startup
clamps to the display and smaller windows retain scrollable outputs/actions.
WSL's Windows-mounted filesystem does not enforce Unix mode bits, so the 0600
assertion is explicitly unavailable there; no native Linux permission proof is
claimed. Linux inventory is empty, as expected without USB pass-through.
Rendering PC gateway was unavailable and GX10 dedicated preflight failed on the
AI Check context guard; primary model completed the work without service changes.

One Windows release pack automatically stamped **1.7.4**; AssemblyVersion remains
1.1.0.0. Installer `artifacts/pCUE_1.7.4_setup.exe`, 2,673,681 bytes, SHA256
`1A8AAC8A4CC35AAFDCAD57A62842EE42EB0D94303A777664FA5BF0AD25C97C48`;
portable 721,821 bytes, SHA256
`DED5FA22B9CAB0B2F9F9D1F67BA5D54BDC0C48AB1A58CE5C974D8F4551026191`.
Retained evidence: `artifacts/validation-1.7.4-linux/{windows-ci.log,windows-pack.log,
linux-tests.log,linux-ui.log,ui/}`. Removed only task-built test/smoke runtimes,
obsolete preliminary previews and the license-collection probe after retaining
the evidence. Existing owner outputs/worktree and older release evidence remain.
Linux package assembly and source/release/feed publication receipts follow after
verification; the Windows update feed still serves 1.7.3 at this preparation step.

## 2026-10-02 — 1.7.3 publication verified (Claude)

PR #37 merged into `master` as `8c0f805`; tag `v1.7.3` is that commit and carries `AssemblyFileVersion("1.7.3")`. Public GitHub release https://github.com/crmaris/pCUE/releases/tag/v1.7.3 with four assets; all four downloaded back equal to the local packages, and an anonymous download of the installer matches SHA256 `72C17E2EE793D817E2E3A866F9359C95D327A2C4FDD788D18A07B61F46767F92`. Updater manifest: `crmaris/powenetics-updates` PR #13 merged as `3f61710`; `apps.pcue` is 1.7.3 with that URL and hash, every other entry unchanged. Receipt: `artifacts/validation-1.7.3/publication.json`. Nothing was installed and nothing was run against hardware from this application. Installed copies with "On start" checking will now be told 1.7.3 is available; download and install remain two explicit confirmations.
## 2026-10-02 — 1.7.3: iCUE LINK hub in the cooling panel, shared revision 7 (Claude)

Owner: "release pCUE with a version bump". One approved pack auto-bumped 1.7.2 → **1.7.3** (AssemblyVersion stays 1.1.0.0).

- **What 1.7.3 contains beyond 1.7.2:** the Corsair iCUE LINK System Hub as a controller kind in the separate cooling panel (PR #36), refused while `iCUE.exe` runs; shared manifest **revision 7** (SHA256 `204A2953A1BA3E0C755E892692A72ACC02CDB219C40EC044C4B50E2A6F172634`, byte-identical to pCUE Light `main` after its PR #15 and to Case Tests v7.21). Revision 7 = revision 5's be quiet IO write refinement + revision 6's LINK driver + LINK fixed RPM at driver level (0–100 is a percentage, 101–9999 an RPM the hub holds itself).
- **This application's panel is still percentage-only.** The driver accepts RPM, the panel does not send it. Lifting that for kind `link` is not done here (Case Tests v7.21 does it).
- **Validation, local only:** `scripts/Invoke-LocalCI.ps1 -NoPack` passed (warning baseline, remote API, UI layout, sync controls, CLI e2e); cooling suite 62 CORE / 67 LINK / 158 be quiet / 3281 peripheral plus the recovery and panel checks. Packaged checks: both sidecars match, seven ZIP entries, staged exe file version 1.7.3. **No hardware run from this application**: the LINK measurements were made through Case Tests on its bench.
- **Artifacts (unsigned, as every earlier release):** `artifacts/pCUE_1.7.3_setup.exe` 2,672,250 bytes SHA256 `72C17E2EE793D817E2E3A866F9359C95D327A2C4FDD788D18A07B61F46767F92`; `artifacts/pCUE_1.7.3_portable.zip` 720,688 bytes SHA256 `E0B4392B34C16DB9CE905E5E4714C0172416DF46B1A22D22EF336757CDA1955F`; staged `pCUE.exe` SHA256 `9D7C2A7512E3BA217C2AA8B7B2F1B57D86F3D2430C11DC27F03342DD802FBA2C`. Evidence: `artifacts/validation-1.7.3/{local-ci.log,recovery.log,pack.log,packaged-validation.log,package.json}`.
- Publication (GitHub release, updater manifest) is recorded in the entry that follows this one once verified.
## 2026-10-02 — iCUE LINK System Hub driver; shared manifest revision 6 (Claude)

Owner asked for the Corsair iCUE protocol to be reverse engineered on the Case Tests bench and ported to all three apps. Branch `feature/icue-link-hub` from `master`. **Source only:** no Release build, no version bump, nothing packaged or installed, and no pCUE binary was run against hardware.

**This supersedes "three-app parity complete" below.** Canonical shared source moved twice today: revision 5 (pCUE Light `fix/review-findings` — a be quiet IO change: only the changed percentage is written once the pair is established, and the write OVERLAPPED event carries the low-order bit) and revision 6 (the LINK driver). This branch adopts **both** at once, byte-identical to pCUE Light `feature/icue-link-hub`; manifest SHA256 `5822F02B5158228343399F9FAA4C23EECE2B4B39118DAF1570D5014BC84FA482`, checked with `shared/Test-SharedSource.ps1 -CanonicalRoot`. The revision-5 be quiet change has simulated coverage only and has not been run on the IO hardware from this app.

**Added:** `shared/CorsairLink.cs`, the LINK branch in `shared/CoolingUsbDiscovery.cs` (kind `link`, `1B1C:0C3F`, interface 00, 14 outputs), `tests/CoolingControllers/LinkBackendTests.cs` (51 checks). `CoolingControllersWindow` opens USB controllers through `OpenUsb`, which **refuses a LINK hub while `iCUE.exe` is running**; everything else in the window is the existing generic path (it already shows `OutputNames`, which the LINK driver fills from each device's own description).

**Evidence** lives in the Case Tests repository (`CORSAIR-LINK-PROTOCOL.md`, `artifacts/usb-icue-link-20261002/`): captures of iCUE 5.51.42 including its start-up handshake, direct bounded trials on one hub with an iCUE LINK TITAN II chain, then the compiled shared driver and Case's own `--cooling` command. **Fan channel only:** 60 % gave 1,235 RPM, 45 % gave 905 RPM, restore returned the stored curve, pump never selected.

**Not verified:** pump control and the 100 % pump policy, thermal runs, forced USB disconnects, other LINK devices/hubs/firmware, and this application's own window with a LINK hub. Every Read is `software mode → read → hardware mode` because the hub refuses telemetry in hardware mode. A LINK chain shows 14 outputs; empty ones are listed and cannot be selected.

Validation, local only, Debug: `tests/CoolingControllers` — 62 CORE, 51 LINK, 158 be quiet, 3281 peripheral, plus the recovery and panel suites, all passing; `pCUE.csproj` Debug builds.


**Merged into `master` on 2026-10-02 at the owner's instruction ("merge the pCUE and pCUE Light PRs"), as PR #36**, straight after pCUE Light's PR #13 landed the canonical revision 6 in its `main`. `master` now carries shared revision **6** (which includes revision 5's be quiet IO change), the same as pCUE Light `main` and Case Tests `main` (released there as v7.20). The worktree `.worktrees/icue-link` was removed after the merge. **Still true:** nothing was built for release, no version was bumped and nothing was installed or published; the LINK hub and the revision 5 change have never been run from this application against hardware (62 CORE, 51 LINK, 158 be quiet, 3281 peripheral and the recovery/UI checks are simulated). Do a Release build, a version bump and a real check on the hub before the next pCUE release.

**Pump commissioned on the Case Tests bench later the same day** (owner: "commission the pump"): stored 100 % = 3,056 RPM, 80 % = 2,525 RPM, 100 % again 3,054 RPM and held unattended, restore returned the curve; Case Tests' test mode forced the pump to 100 %. `shared/README.md` says so now (it is not in the manifest, so the revision stays 6). Nothing in this application was run against the hub.

## 2026-10-02 — Supported three-app controller source parity complete

Case v7.19 PR17 is merged: source6f8faf7ed187f867ba9e1b8f30ce916622706df4/maina0c1c34e85be450e563cff2cbd62e3191d67232f, merged2026-10-01T21:28:23Z; remote main verified. Root checked all10 manifest4 sources/tests in each committed repository, using canonical SHA256 plus raw Git blob identity:30 files/3 manifests passed. Eight reviewed Case adapter/test/helper sources match the committed code after verifying checkout-only line-ending differences. Receipt artifacts/validation-shared-revision4/three-app-parity.json. Case GUI/CLI integrations preserve exact selection/mappings/learned child, atomic saved recovery before writes, live command guards, failed-recovery ownership, six-slot/legacyCommander arrangement and ComputerLock/TasksAll.computer ownership.

Final evidence records62 CORE/153 IO/3281 peripherals,36 Case recovery/adapter,116 OEM,42 nativeIO,19 workbook,9 sensors,101 production integration and14 shared/14 native font-theme checks; full's actual simulated WPF recovery checks remain passed. Case7.19 installation/share hashes are unchanged and both actual idle themes were inspected locally (bank2150RPM/pump2967RPM, readable footer). Case's close receipt did not return before the host stopped responding; the owner confirmed it was off. Do not claim a newly verified restoration/shutdown or operate the bench to investigate. The separate Case cooler-review/import work remains with its owner chat.

Supported runtime-source/controller-contract parity is COMPLETE for CORE/XT, commissioned native IO, OCTO and actual library-backed mainboard controls; independent Commander PRO backends remain. Case explicitly supports manual pump0–100, with tests/settling/pauses/recovery100; full/Light retain default25 and their existing UI floors. New ports/physical IO0–24 still lack commissioning; LINK writes stay disabled. Pinned libraries and their detection differences are preserved. Full1.7.2/Light1.5.0 package/tag/feed bytes remain immutable revision3 releases; revision4 adds Case APIs with unchanged full/Light default behavior. Light installation remains COMPLETE. No new full/Light build/version/feed/install or root bench/hardware/service/runner/model work occurred. Owned verification scratch was removed. USB skill's three copies match0E132EAF2926C3EEF1F49450AB573E673B695169B940F11F6C784CC7442A9F61, UI's two copiesB14C00ED043DE661F8E7218E160085D0A6C59751C81704CF65E7EC057A0EFA9C. Pause the controller follow-up after publishing final handovers; older pending/freeze entries are historical.

## 2026-10-02 — Case v7.19 receipts and corrected shared-controller UI

Case's own local release evidence confirms v7.19 installed20:58:16Z and update-share published20:59:30Z on October1. PackageSHA256 7F544175114DFE1973FB833C4AEE980EBCAD96EC57D1EF072ED1C899073078CD; installedEXESHA256 0F72AEDE341F830CBA59E79FA629BFE985AA55F34B00E53D19702483326B178F. Case is finishing live UI checks and its final source publication remains pending. This read-only follow-up performed no bench/share operation, edited no Case checkout and did not repeat Light installation.

All10 canonical revision4 source/test hashes match full/Light/Case production. Case compiles actual shared GUI/CLI/recovery adapters; atomic recovery before writes, live cancellation/epoch guards, failed recovery ownership, exact learned child/mapping and pump100 test/recovery behavior were reviewed. Retained evidence records62/153/3281 conformance assertions,36 Case adapter/recovery checks,101 production integration checks and14 corrected shared font/theme views with no hardware. Largest previews were inspected and the selector/profile-guidance findings are resolved. Receipt: artifacts/validation-shared-revision4/case-v719-review.json. Final merged Case source/validation handover is required before closing supported three-app runtime-source parity. Full1.7.2/Light1.5.0 release bytes stay immutable; Light installation stays complete; LINK writes remain disabled. No new physical controller/pump0–24 validation is claimed.

## 2026-10-01 — Case benchmark finished; adoption review still local

Latest direct human messages in Case release the former benchmark freeze and authorize that chat to update the app after its own checks. Its AMD results review remains priority. This follow-up must not independently operate the bench or repeat the completed Light1.5.0 installation. Case bench/share7.16 is the last verified deployment; await a fresh handover before claiming a newer version.

Case production matches all10 manifest4 source/test hashes. Its local evidence records62 CORE/153 IO/3281 peripherals,36 application recovery/selection checks,101 OEM integration checks and14 shared font/theme previews. The missing-saved-device/exact IO bridge-child/MI00 review has source fixes/tests; final visible-selector/profile-guidance checks and merged Case source remain pending. New UI skill lesson was copied identically to Codex/Claude, SHA B14C00ED043DE661F8E7218E160085D0A6C59751C81704CF65E7EC057A0EFA9C. Receipt artifacts/validation-shared-revision4/case-progress.json. No full-app release/version/feed/installation/hardware change here; source remains PR32/master1c010db4ed640e49e3798d5e53b77783247a9293. Three-app runtime-source parity is still pending; LINK writes stay disabled.

## 2026-10-01 — Shared revision4 Case adapter dependencies, source only

Copied canonical Light revision4 source/tests byte-identically: explicit IO minimumPumpDuty0–25 (default25), optional cloned raw-report observer preserved on exact reconnect, and cloned Fresh telemetry preserving real ReceivedUtc/session IDs/condition without polling USB. Case explicitly requires manual0–100; full and Light retain their old constructor/default25 and existing UI floors. Fresh zero RPM is allowed only after this owner's verified pump0/software-mode command; stale/missing/error feedback, wrong settings/mode, positive-duty zero and partial/cancelled/failed commands still fault/park. Recovery always leaves pump100. Physical0–24 response/stop is unverified.

Approved Debug shared/WPF build and simulated tests passed62 CORE,153 IO,3281 peripheral assertions, exact recovery/failed-owner/selection tests and the existing hidden panel preview using unchanged Hid2.1/LHM0.9.4. Hash parity passed against Light. Evidence/source publication receipts are artifacts/validation-shared-revision4/{full-build.log,full-tests.log,parity.log,publication.json,cooling-ui}. This is local validation; no registered CI route. No Release build/version bump/package/feed update/installation/hardware actions. Published1.7.2 assets/tag remain unchanged. Case is actively wiring its adapters after local7.18 UI work; its bench/share7.16 and all bench workloads/apps/controllers remain frozen. Keep Light installation marked complete and LINK writes disabled; three-app runtime-source parity awaits Case's integration/tests/merged source.

## 2026-10-01 — Light installation complete; Case source adoption still pending

This supersedes the older bench-installation status below. Light1.5.0 is installed in inventory-only mode with inactive profiles and closed USB streams; its installed updater and private mirror were verified. The owner is now running a real benchmark and has frozen further bench changes. Keep all installed apps, controllers and workloads untouched; remaining integration is local source/simulated work and ordinary source publication only.

Case's staged7 canonical shared sources/3 conformance suites match revision3, and full pCUE passed the same source-manifest check. Staging does not establish runtime adoption. The unused Case session prototype still needs durable recovery saved before Apply and a write guard tied to live cancellation/run identity. Those review findings and the save-failure/cancellation/partial-recovery verification cases were delivered to its authorized chat. Preserve Case's existing UI/test policy and manual pump0–100 requirement; shared IO's default25 floor remains unchanged here pending explicit policy adaptation. Test/settle/pause requires pump100. All executable/release bytes remain unchanged; no full-app installation or hardware operation occurred. Follow-up stays active until Case integration/conformance/publication is complete; LINK writes stay disabled.

## 2026-10-01 — 1.7.2 publication verified

PR29 source491ea42f784145a4f1da64148750af31b5c29a1a merged into masterb6e1ec16f39ba578384a16aa37dc37cffe1897b9; remote default ancestry and v1.7.2 tag verified. All four public GitHub release downloads equal prepared local bytes. Anonymous installer also matches SHA68B2EA8825E7384849137CE9C00860DB70497262B378118A0A9B8F931E4973C8. Updater feed PR12 merged6e6b1e74a3e18cf349039387a8bd057d96387ffb; anonymous live components.json reports1.7.2 with matching URL/hash and all unrelated entries preserved. Receipt artifacts/validation-1.7.2/publication.json. package.json distinguishes the pre-change build parent from actual source491ea42: pack built those working changes and auto-stamped1.7.2 before source commit. No registered CI route; validated locally as recorded below. No full-app installation or hardware operations.

Shared manifest revision3 matches released Light1.5.0 source7eb48f23cbf1e7d7ff1588d96f68a3d9124b6e34. Final source/conformance handoff delivered to Case's Improve cooler fan automation chat, preserving its arrangement, mappings and test pump100. Case adoption remains pending while v7.15 bench validation is active. Light installation is withheld until a fresh bench release and will use --inventory-only. LINK prior-state restoration remains unverified and writes disabled. Preserve historical recovery-signature evidence and the owner's detached worktree.

## 2026-10-01 — Shared OCTO/mainboard manual panel, 1.7.2

Added OCTO and actual library-backed motherboard IControl choices to the separate panel, using canonical Light1.5.0 manifest revision3 and unchanged pinned Hid2.1/LHM0.9.4. OCTO supports two layouts, path/report serial, raw selected mode/power capture/restore, guarded paced transfers, bounded verified retries and unselected preservation without flash save. Mainboard uses exact chip/controller/sensor identities, sparse outputs, reported ranges, fractional software recovery and BIOS/default handback. It borrows the application's existing Computer; no second monitor closes process-global Ring0 under CPU telemetry. Pinned board/chip tables can differ from Light0.9.5; software parity is not a claim of every physical board's support.

Failed IO/mainboard recovery retains its live owner and forbids further writes even if polling becomes healthy. CORE/OCTO failed handles reopen against exact saved identity during Stop / restore. New simulated WPF tests verify OCTO raw recovery/reconnect and preservation of an unrelated change; motherboard capture before partial writes, retained record/owner, fractional/default restore and exact remembered selection with missing-device rejection. Original PRO six-channel/fixed-RPM/tach/acquisition/remote/CLI remains unchanged.

Approved local CI passed before the final serial binding/additional adapter tests; latest targeted shared/WPF recovery suite passed62 CORE,92 IO,3281 peripherals and actual selection/recovery tests. Golden Light checks confirm OCTO CRC/offset/write-byte equivalence. Four obsolete-HidSharp warnings unchanged. One approved pack auto-bumped1.7.1→1.7.2, AssemblyVersion1.1.0.0. Actual packaged signer helper positive/tampered-negative checks, seven ZIP payloads and both sidecars passed. Installer artifacts/pCUE_1.7.2_setup.exe (2,668,435 bytes) SHA68B2EA8825E7384849137CE9C00860DB70497262B378118A0A9B8F931E4973C8; portable717,137 bytes SHA F066F06688058CD2F0B3AD91E33EBFBC04AA19BB2DB7AE7DAC4E2CA6B6EFA9A5; EXE045AD6909B599681719246C72D0BDAB138D7C0B1A242EBECBDFF706207A2FE78. Evidence artifacts/validation-1.7.2/{local-ci.log,recovery.log,pack.log,packaged-validation.log,package.json,cooling-ui}. Exact latest source/tests match canonical Light. No registered CI route or new hardware/installation test. Case adoption is requested, preserving its existing UI/test policies; LINK writes remain disabled.

Previous1.7.1 is published: PR28 merged9a36b08bc75d39b6f8524429c1a14b4c53b6ac31, all4 GitHub assets downloaded equal local packages. Updater feed PR11 merged272d113f7da4ddf94030f7c7fa3de20df1bf8ace; anonymous manifest and installer hash matched. Retained artifacts/validation-1.7.1/publication.json. That release and the historical1.7.0 evidence remain intact. Clean only this session's scratch after final publication receipts; no owner worktree/evidence cleanup. Current1.7.2 publication/feed receipts follow separately.

Fan-control desktop app for the **Corsair Commander PRO** (Cybenetics LTD). WPF, **.NET Framework
4.8**, C# (classic `packages.config` project, AnyCPU). This file is the canonical handover; keep it
current. `AGENTS.md` is a thin pointer to this file.

## 2026-10-01 — Combined shared IO/recovery/signature release, 1.7.1

Integrated remote master c305065 with the shared be quiet change, preserving the actual CORE reconnect recovery and WinVerifyTrust signer fix. The combined hidden-WPF suite also verifies that IO retains its live safety-heartbeat owner and original pair baseline after failed Apply/Restore, until successful recovery disposes it. LocalCI-NoPack passed (including 62 CORE and 92 IO conformance checks). Release packing now serializes this checkout and refuses any existing target ZIP/setup or checksum BEFORE building, changing the version or clearing the stage; carry/Debug and four collision-preservation checks passed. One pack automatically advanced FileVersion to 1.7.1; AssemblyVersion remains 1.1.0.0.

Installer artifacts/pCUE_1.7.1_setup.exe (2,661,694 bytes), SHA256 99678A3AB1C5C1F0A12C4615ED99EF0902DFE58C8AF2FBAD8CAEAC48093C99FA; portable artifacts/pCUE_1.7.1_portable.zip (709,597 bytes), SHA256 C5BB6A1DDDE59F7ABBB16E1CC39C8F6FFBA30640AA1CEEBEE1AC46DD707699BE; EXE DD2FF9F0F843E6C4F14D0302E49DF6231BF7612748109029BF7454D82014FE70. Both sidecars and all seven ZIP payloads match the clean stage. The actual packaged Release signer helper accepted trusted PowerShell 7 and rejected a tampered scratch copy retaining its certificate, plus the unsigned pCUE executable. Copied test executable never run. Shared manifest revision2 matches released Light1.4.0 exactly. Evidence artifacts/validation-1.7.1/{local-ci.log,pack-guard.log,pack.log,packaged-validation.log,package.json,cooling-ui}. Four obsolete-HidSharp warnings unchanged; no registered workflow/runner, so local validation only. No full pCUE installation or hardware operation. PR/release/feed publication evidence follows separately.

Artifact provenance correction: the two concurrent, unpublished packs both used 1.7.0. The shared-IO pack replaced the root 1.7.0 filenames previously recorded by the recovery/signature session below. Those older hashes remain historical evidence of that session's prepared bytes, but are NOT the current root files. No matching retained copy was found in the project inventory; do not claim the earlier bytes were recovered by rebuilding. Neither 1.7.0 pack was published or installed. Current root 1.7.0 files and validation-1.7.0 are the superseded shared-IO pack described below; validation-1.7.0-recovery-signature and the merged source remain intact. Publish only the combined 1.7.1 release and feed.

### Superseded, unpublished shared-IO 1.7.0 preparation

Same shared native source/conformance as canonical Light1.4.0, manifest revision2. Case owner's physical evidence commissioned IO bridge373F:0010/MI00, child8003/revision1/firmware wire37; full port has simulated software tests only. Exact bridge+child identity, explicit whole Pump/Fan-bank claim, fresh feedback/error requirement, pump-first/readback guarded commands, one-second sessions and GUI lease worker, no repeated pump kicks, retained recovery and exact reconnect are implemented. Stop restores bank/global mode and leaves pump100. Do not claim external-watchdog/physical fallback after USB/OS/stuck native I/O loss. Unknown model/firmware is unavailable. No private serials/captures in public source. Guide shipped with MIT notice. Existing PRO bench/tach/RPM/acquisition/remote/CLI stays separate, pinned HidSharp2.1/LHM0.9.4 unchanged. Updater installation is refused while panel, saved recovery, RPM hold or acquisition is busy, and rechecks before installer launch.

LocalCI-NoPack passed unchanged four obsolete-HidSharp warning baseline,62 CORE,92 be quiet simulations; paired role/range/input binding gates; hidden panel geometry at1000/850px96DPI;14 RPM hold and59 acquisition checks; remote/CLI stub, benchmark dry run,118 main-layout controls and actual WPF PRO/parent/update interlocks. Single pack auto-bumped AssemblyFileVersion1.6.9→1.7.0; AssemblyVersion remains1.1.0.0. Installer SHA9154DFD8AF97F3FE27CA1707947FE9FA6E4731C0C69A54C95447FD17C20E06F1; portable4EF3C47B0BF8ED7983441177CDCEDA57B39CBF2445F1386FCAF3AC17A9A029D4; EXE D452589DD763A925A5AD63A930BBF4A7CE80728ADBA15E581C2F255E6D21C74B. Unsigned packages retained underartifacts; evidence artifacts/validation-1.7.0/{local-ci.log,pack.log,package.json,cooling-ui}. No registered runner/workflow: local validation only.

Case v7.13 adoption/validation still occupied; handoffs delivered without modifying its worktree. Full OCTO/mainboard parity remains open. LINK packet research is documented, writes disabled because exact previous-state capture/restoration remains unknown. The Light chat coordinates completion; Light bench installation was authorized but is awaiting Case's bench release. No full-app installation/hardware commands were performed here. Publication/updater manifest evidence follows separately. Own temporary build/checkouts cleaned after evidence retention; updater-feed clone retained until its PR/merge.

## 2026-10-01 — Recovery reconnect and verified installer signer, 1.7.0

Fixed both findings from the owner's code review. CORE/XT polling, apply and restore failures
release the failed connection, retain the original recovery record and block further manual
writes. Stop / restore retries by reopening only the exact saved device. A close/dispose failure
cannot leave the dead handle as the next recovery target. Successful restore alone removes the
record, and unselected settings remain preserved. The existing selected-output 100% fallback
attempt remains in the feedback-loss path before releasing the connection.

Configured updater signer pins now require successful Windows Authenticode verification and
the certificate from that verified signer. Extracting an embedded certificate alone no longer
authenticates an installer. Verification uses cached Windows trust with no UI/network retrieval;
unsigned, modified, untrusted, catalog-only and unreadable files are rejected when a pin is set.
An empty pin still permits the existing HTTPS/SHA256-only unsigned release flow.

`Invoke-LocalCI.ps1 -NoPack` passed with the unchanged four-warning baseline, 62 shared checks,
14 RPM-hold tests, 59 acquisition tests, remote/CLI, layout and Sync/interlock checks. New hidden
WPF recovery tests cover USB loss, failed reopen/restore, disposal failure, exact saved identity,
unchanged recovery bytes and preservation of an unselected change. The signer regression accepts
the trusted embedded signature on installed PowerShell 7, modifies only a scratch copy while
preserving its certificate, and rejects that altered signature. The copied executable was never
run. The same positive/negative check passed against the packaged Release helper. No live USB,
normal app launch, installation or bench/thermal/electrical validation was performed.

A single Release pack auto-bumped FileVersion to **1.7.0**; AssemblyVersion remains **1.1.0.0**.
The seven ZIP payload files match the clean stage and both SHA256 sidecars match:

- `artifacts/pCUE_1.7.0_setup.exe` (unsigned, 2,653,053 bytes):
  `3FC43CFCC8FEDAB288364BEA61280B323F4AEC4305BECD7BE870C55F30EF4571`.
- `artifacts/pCUE_1.7.0_portable.zip` (698,087 bytes):
  `DC610C7017D32945C8E523AF054A93E8EBC9828F3173326849F2A5D278277E42`.
- Packaged EXE: `CBDA66003E00FCF6BC54E3ED7F65E711D2971DB0ED3CA489306E0944AB8419E6`.

Retained `artifacts/validation-1.7.0-recovery-signature/` contains local-ci.log, pack.log,
packaged-signature.log, package.json and illustrative cooling-ui PNGs. Own scratch, copied test
executables and duplicate worktree staging/packages were cleaned before this handover entry.
Shared protocol/discovery/conformance files are unchanged and byte-identical to committed
pCUE Light `3a740a1` and its revision-1 manifest. Light's uncommitted be quiet draft currently
differs; its cross-app adoption remains with that task and was not copied into this fix.
The owner's active `feature/shared-bequiet` checkout and update-guard edits were preserved by
using `.worktrees/recovery-signature`. GX10 preflight had rejected the current AI Check context;
Codex performed the fix without another route, service change or additional agent. No GitHub
workflow exists for this repository, so validation is local only.

Source and the auto-generated version stamp were published through
[PR #26](https://github.com/crmaris/pCUE/pull/26), merged as
`1519cacf86e010f87a83e92eee136f093ce1d8b0`; source commit
`495b7df30da133940c8e109cfb19efeee340af1f` is verified in remote `master`.
The merged source branch was deleted. Installer/portable remain prepared locally at the paths
above; this session did not change public release assets, the updater feed or an installed app.
The lean, clean `.worktrees/recovery-signature` checkout retains the merged fix while the owner's
original checkout continues its uncommitted be quiet/update-guard work. Merge these fixes into
that feature branch before its next pack, to avoid superseding them or reusing FileVersion 1.7.0.

## 2026-10-01 — Shared CORE/XT percentage panel, 1.6.9

Added a separate **Cooling controllers** panel for CORE (1B1C:0C1C, EXT + six fans) and CORE XT (0C2A, six fans). Metadata discovery selects one device automatically or asks for a choice among several, remembering its exact identity. Explicit Connect reads settings/RPM; fresh outputs stay unchecked. Fan/Pump and manual percentages have per-output limits; Pump defaults to 100% and minimum 60%, configurable. Atomic recovery precedes writes, selected values are merged/read back, and Stop/close restores captured settings. Failed restore keeps the panel/record available. Parent/update close and PRO open are blocked while the panel owns a session. Original six-channel PRO fixed-RPM/tach/acquisition/remote/CLI behavior remains separate.

Experimental controller paths: no live CORE/XT actuation, electrical/thermal/sleep checks, normal app launch, Sound-PC or other installation. Unknown firmware layouts remain non-writable. Reads briefly wake/sleep global operating mode; close competing utilities. No LED/curve/wiring/flash-save commands. See COOLING-CONTROLLERS.md and shared/README.md. Full pCUE's HidSharp 2.1.0 and LHM 0.9.4 remain pinned. Shared source is independently authored MIT code; included notice ships in installer/portable. Hash manifest and conformance suite match canonical Light 1.3.0. CORE SHA CAB9EC63D03A4F7F1B6AB04DB188A7BC3B8FEAA7890BF4DF3DE3D39A1FAC7F3C; discovery 2E8BB249774F544BB23D6B624AECAB634CBF9409F2BC0535D0680B7435A4AE22; tests 7ECD5C707BDF68E1A05BEB6909ECD7124492C195796899AC28D321392B51CE8F.

Invoke-LocalCI -NoPack passed: warning baseline unchanged (four obsolete HidSharp warnings); 62 shared conformance checks; hidden 96-DPI panel previews at default/narrow/minimum geometry; pump/input validation; 14 RPM-hold checks, 59 acquisition checks, remote protocol/CLI stub tests, bench dry-run, 118-control main layout and real WPF Sync/interlock checks. Preview code does not open hardware/read recovery/save settings/show windows. Screenshots inspected. Retained artifacts/validation-1.6.9/local-ci.log, pack.log, package.json and cooling-ui PNGs. Source-manifest parity check passed against Light.

First pack 1.6.8 was superseded before publication when the MIT notice/operator guide were added; final auto-bumped **1.6.9**. Installer SHA **F33CE9DC978CAFAA525052AE505B23578BCE2F1BAFFF038E2DDCDFEBB1252287**; portable **C7746846A122659E94EC05B958853DD04032E4C1BC3333EEAA00AB7D769BCD62**; EXE **629FE48F0538F6CED15AF85BA35E51D54D1853BB30CB2D517E954FC2C7AFA99E**. Installer is unsigned. Own scratch/staging/new test output and unpublished 1.6.8 packages removed; existing owner output/1.6.7 release retained. No workflow or registered runner exists: local validation only, no infrastructure changes. Publication evidence follows separately.

Owner also requested parity with Light and Case Tests. Case's cooler chat remains occupied; shared-driver transfer follows its completion. Full parity is pending: OCTO/mainboard adapters, Case CORE/XT adoption, verified be quiet native physical response/restore and iCUE LINK capture/restore. LINK functional research is in shared/README.md; write control is not enabled. The Light chat's heartbeat coordinates the authorized Case handoff and all-app reconciliation. GX10 untouched. No live bench deployment is implied by this release.

## 2026-09-25 — Seasonic PWM endpoint reachability on 1.6.7

After the completed 1000/1400 RPM acoustic run, the owner requested a broader Seasonic
workbook sweep. Two bounded protected pCUE-only probes established that its low and high
endpoints are physically reachable before Noise Auto Testing orders that sweep. Each
probe required a terminal Noise run, all six ordinary fan RPM/setpoints zero, a fresh
Commander-internal RPM-zero sample on PWM channel 3, and no active lease. Both used
the 1.6.7 hardware fixed-RPM command, ±40 RPM stability tolerance, 0.5 A stated fan
limit, bounded approach, four distinct held readings, verified zero-duty stop,
protected release, and full coast-down to all six RPM-zero. Neither captured sound
or edited a workbook.

| Target | Operator job | Stable after | Held RPM samples | Mean actual | Cleanup |
| --- | --- | ---: | --- | ---: | --- |
| 350 RPM | `d4222c8e-0e50-41fa-bfdf-9bb5faf8b220` | 7.70 s | 341, 349, 349, 348 | 346.8 RPM | zero/release/all stopped |
| 2100 RPM | `2dfe008d-2f23-4641-b4d1-f0633d109b8b` | 7.17 s | 2100, 2093, 2097, 2097 | 2096.8 RPM | zero/release/all stopped |

Both probes returned no fault. Electrical output state at zero percent remains unknown.

## 2026-09-25 — guarded Sound-PC installation of 1.6.7

After the source/package entry below, the 1.6.7 installer was transferred to Sound-PC
through CentralControl as `92c62a95-9961-48f5-8be2-9e580dad9bc0`; transfer state
`Complete` retained the installer SHA-256. Operator preflight/Commander close job
`507d4eba-ff46-43df-bedc-23ca1d3bb2b4` checked all six fans at zero RPM/setpoint,
three fresh distinct Commander RPM-zero samples (525–527) on PWM channel 3, no lease,
and a terminal Noise run. This confirms a stopped fan; it does not prove electrical
power off.

System install job `dbdcf75c-7795-402f-940b-502cd4bf0ecb` replaced the exact 1.6.6
process after that guard, installed 1.6.7, and verified the staged EXE SHA-256
`B57AB1A390B232DC8E714DFB04D74A612BCA74E482F90D129783085343238579`.
Operator launch job `a9d4855f-1c6a-4ae5-b9c3-dce76cfc10cc` started 1.6.7 as
PID 12164. Guarded reconnect/readback job `12a09ed6-b0bd-4585-bbad-2c757668ab0d`
confirmed Commander connection, PWM channel 3, three fresh RPM-zero samples, all six
setpoints zero, and no active protected lease. No RPM target was sent during this upgrade.
Acoustic validation then completed in Noise Auto Testing run
`559f039e-955c-49f5-a835-7f50ae9b6831` (final readback job
`2cc4548d-bdff-4623-aa43-29609802b520`). The 15-second ambient block was 5.55 dBA,
quality Valid and saved. At the 1000 RPM target, Commander-internal actual speed averaged
998.98 RPM; raw LAeq was 29.08 dBA and ambient-corrected LAeq 29.0607 dBA, Valid/saved.
At the 1400 RPM target, actual speed averaged 1399.26 RPM; raw LAeq was 38.61 dBA and
corrected LAeq 38.6079 dBA, Valid/saved. The run ended `Completed` with no error,
analyzer restoration succeeded, and pCUE fixture release succeeded. This confirms
live fixed-RPM convergence and protected capture at both requested points. The acoustic
job verified no spectrum/audio artifact for these blocks (reported count zero), so
those modalities are not implied by this validation.

Source and version stamp were merged through [pCUE PR #22](https://github.com/crmaris/pCUE/pull/22)
as `9894ff0`. After live validation, [public release v1.6.7](https://github.com/crmaris/pCUE/releases/tag/v1.6.7)
was published from that commit with setup, portable ZIP and both SHA-256 sidecars.
An unauthenticated download of the setup asset returned 2,637,905 bytes and SHA-256
`3E2FF5FEA5D609443E6BDCAF07DD76FB90B71AFDFFB010B11C97F0513BE706CD`.
The pCUE entry in the shared updater manifest was advanced from 1.6.3 through
[powenetics-updates PR #9](https://github.com/crmaris/powenetics-updates/pull/9), merged
as `131eab1`. A fresh read of the anonymous raw `main/components.json` confirmed
version 1.6.7, the exact release-asset URL, and the same installer SHA-256.

## 2026-09-25 — fixed-RPM stability reference, 1.6.7 source/package prepared

The 1.6.6 physical fixed-RPM probes showed that a 1400 RPM point could briefly report
`Stable` at 1409 RPM, then `Approaching` at 1406 RPM, although both samples were close to
the requested speed. Source review found an independent stability-reference defect:
an earlier out-of-target sample can become the reference for later in-target samples.
For example, 1458 can anchor a 1400 ±50 window; 1409 can then count toward Stable while
1406 falsely trips a >50 difference from that old 1458 anchor. The change clears the
reference whenever a sample is outside the target band; the first valid in-band sample
now starts the window. Genuine out-of-band readings still reset stability.

This is a source-level explanation and reproducible fake-hardware regression, not proof
that the unseen intermediate 1400 RPM samples in the live probe followed that exact
sequence. No live hardware actuation or Sound-PC deployment was performed for 1.6.7.
`Invoke-LocalCI.ps1 -NoPack` passed: 59 acquisition checks including the new anchor
regression, 14 RPM-hold checks, and remote/CLI/UI/sync gates.

Unsigned FileVersion 1.6.7 package, held pending the acoustic-run outcome:

- `artifacts/pCUE_1.6.7_setup.exe`: 2,637,905 bytes; SHA-256
  `3E2FF5FEA5D609443E6BDCAF07DD76FB90B71AFDFFB010B11C97F0513BE706CD`.
- `artifacts/pCUE_1.6.7_portable.zip`: 679,060 bytes; SHA-256
  `CA7B83706D9F5FAF27504686AC27F2490F827F40BBE43C048F991B37C10D2C05`.
- Staged `pCUE.exe`: 384,000 bytes; SHA-256
  `B57AB1A390B232DC8E714DFB04D74A612BCA74E482F90D129783085343238579`.

## 2026-09-25 — 1.6.6 Sound-PC installation and RPM-only probe

PR #21 merged 1.6.6 as `021b58a`. CentralControl installer transfer
`08dbb3b7-1371-4574-9b76-69a6595f0743` delivered the exact hashed installer to
Sound-PC. Operator preflight/Commander close job `15af9ca4-6409-437a-94d4-2cfb7375cfda`
verified all six fan setpoints/RPM zero, three fresh distinct channel-3 RPM-zero samples,
no protected lease, and terminal Noise run. System install job
`9d648f13-c0ef-4c4e-9a22-b9ccbd4a6feb` replaced only the installed pCUE process,
verified 1.6.6 and installed EXE SHA-256
`E9C6CEEB8F6541074D78F5EC47DADEFC01D4B005EC839CFFDD379FDAD0925737`, and left
it closed. Operator launch job `face0062-39f9-42f7-aedd-097eb6ed6d43` started PID 14180;
reconnect job `5c454518-5223-4039-9577-0618fedee623` again verified PWM channel 3,
three fresh RPM-zero samples, all six setpoints zero, and no lease.

The bounded protected RPM-only probe (no analyzer capture) reached 1000 RPM in 9.33 s,
then recorded four fresh samples averaging 996.8 RPM (995–998); fixed-RPM control and
freeze were confirmed. Output-off acknowledged zero percent and release succeeded. The
script's 1.8-second inter-point wait was shorter than fan coast-down, so it stopped before
1400; later read-only job `58ebca19-1686-4cc7-9e2a-426a3dc5d2ca` confirmed fresh
RPM-zero, all six setpoints zero, and no lease. A 1400-only probe reached `Stable` but
flickered back to `Approaching`; instrumented job
`9cb9b606-9a03-4d27-b865-9c35126f89f4` observed 1409 RPM (Stable) then 1406 RPM
(Approaching) on fresh Commander samples. It acknowledged zero percent and release;
read-only job `99a57813-78b1-4f7d-85dd-3797a40213f9` verified all six fans at
zero RPM/setpoint and no lease after coast-down. This 1400 point was not accepted as a
full stable capture. Electrical output state remains unknown at zero duty.

## 2026-09-25 — fixed-RPM duty readback fault and narrow recovery

The first Noise Auto Testing direct-RPM run saved a valid 15-second 5.64 dBA ambient, then
faulted on the 1000 RPM product target before a product capture. pCUE 1.6.5 reported
`Commander duty changed or cannot be verified.` after the acknowledged fixed-RPM command;
the Commander's power-read frame was invalid/unavailable in that mode. The safety cleanup
returned channel 3 to a fresh 0 RPM/0 percent state and revoked the lease. Electrical output
state remains unknown; the Noise run journal reported `fixtureReleased=false` because its
release call arrived after pCUE had already revoked the lease.

The acquisition actor now tolerates an unavailable percent-power readback **only** while an
acknowledged fixed-RPM target is Approaching, Stable or Frozen. A present power value must
stay inside the declared DUT envelope. The actor still checks drive mode, exclusive lease,
fresh same-session Commander RPM, maximum RPM, settle timeout and frozen drift. Percent
control and every explicit zero/lease/ambient transition retain exact duty readback, so an
unverified stop cannot be acknowledged. Status reports RPM control, not a verified duty.
The hardware frame decoder retains its prior null-on-invalid behavior.

Offline `Invoke-LocalCI.ps1 -NoPack` passed with 58 acquisition tests, including unavailable
fixed-RPM power, present out-of-envelope power, unavailable power after zero and percent
mode failure, plus 14 RPM-hold tests and remote/CLI/UI/sync checks. Physical 1000/1400 RPM
validation and public package/feed promotion remain pending.

The repository packer produced unsigned FileVersion 1.6.6 from this fix:

- `artifacts/pCUE_1.6.6_setup.exe`: 2,637,815 bytes; SHA-256
  `9E4476D74BA3B6259DE98DD321DEC988D3F4C0EC94CED2C8AB65C5D8BDDBD5EB`.
- `artifacts/pCUE_1.6.6_portable.zip`: 679,061 bytes; SHA-256
  `C12BF14B80D194B61D31D5EE3CBFBB9631E774693B78C76D06F54C3A9DCCB5A1`.
- Staged `pCUE.exe`: 384,000 bytes; SHA-256
  `E9C6CEEB8F6541074D78F5EC47DADEFC01D4B005EC839CFFDD379FDAD0925737`.

## 2026-09-25 — direct hardware RPM acquisition for four-pin PWM

Protected `/acquisition/target` now sends a whole-number four-pin `rpm` through the
Commander's `WRITE_FAN_SPEED` fixed-RPM command under the active channel lease. It requires
the PWM DUT envelope to allow 100% duty, enforces the declared maximum RPM and 16-bit
protocol limit, verifies a strict HID acknowledgement, and observes fresh internal RPM
samples for stability and frozen capture. An uncertain command attempts verified zero
duty and retains the lease for safe output-off/release when that succeeds. Status reports
`hardwareFixedRpm`, `controlMode=hardware-rpm`, `unit=rpm`, and the commanded target;
zero cleanup returns percent zero with electrical output state unknown. Explicit
`setpoint` remains percent control; three-pin RPM remains the external-tach software
percent loop. No bench actuation is included in offline tests.

Source branch: `codex/acquisition-hardware-rpm` (worktree under `.worktrees`).
Offline `Invoke-LocalCI.ps1 -NoPack` passed on this branch: 54 acquisition checks,
14 RPM-hold checks, remote protocol/CLI integration, UI layout and sync controls.
The repository packer then built the unsigned 1.6.5 package with FileVersion 1.6.5:

- `artifacts/pCUE_1.6.5_setup.exe`: 2,637,819 bytes, SHA-256
  `DCB672E309BF8E16A0D2C41B7D98357976878E9D6ADE25932739FEB7D661072F`.
- `artifacts/pCUE_1.6.5_portable.zip`: 679,013 bytes, SHA-256
  `EF7119A64910CC0CEC9429AB39328AFE32C489F90D9028B266073E70A0E76AFD`.
- Staged `pCUE.exe`: 384,000 bytes, SHA-256
  `DB08AF0AF0501C2ABFB5E802040E98BDE78C960B3E30F50CEF9092C3D6219BB9`.

The ZIP contains only the expected five files. Code and version stamp were merged through
[PR #19](https://github.com/crmaris/pCUE/pull/19) as `e4b3da4`; the installed package files
were copied to the main project's `artifacts/` and re-hashed there. Physical fixed-RPM
behavior and public release/feed promotion are still pending.

The 1.6.5 Sound-PC upgrade was guarded through CentralControl while the fan was stopped:

- Operator preflight/normal Commander close job `c40c815e-dd25-4772-94a3-3547fe367e74`
  verified the existing 1.6.4 EXE hash, three distinct fresh internal channel-3 RPM-zero
  readings (sequences 2210–2212), all six channels at 0 RPM/setpoint, and no active lease.
  Its close request was accepted; electrical power was not inferred OFF.
- System stop job `1ba171aa-ce4f-473b-87b8-f35b35b1a8f3` stopped only the same
  1.6.4 process (PID 9444). Installer job `c354ede3-db5d-4761-9574-1c6de39e7af5`
  installed the hash-verified 1.6.5 package with exit 0. Postflight job
  `c33a2139-9f0a-4ca3-9f35-e7092040ce09` verified the installed EXE's 1.6.5
  FileVersion and staged SHA-256 above, with no pCUE process running.
- Operator launch job `b1599a0a-09c0-4e68-b292-48088e513690` started installed
  pCUE 1.6.5 (PID 8104). A first read-only job found it disconnected from Commander;
  normal reconnect/readback job `5d40fd54-29c8-46fd-b31c-2f1fb8541685` then verified
  connected Commander, channel 3 in PWM mode, three distinct fresh internal RPM-zero
  samples (sequences 1–3), all six RPM/setpoints zero, phase Idle, and no active lease.
  `outputOn` remains unknown; `hardwareFixedRpm=false` before a PWM lease is expected.

No speed target or acoustic capture was issued as part of this installation. The pending
Noise Auto Testing run will supply physical fixed-RPM evidence. Keep the 1.6.4 package
as rollback until that validation completes.

## 2026-09-25 — 1.6.4 release package prepared from merged master

The stopped-PWM ambient source was merged through [PR #16](https://github.com/crmaris/pCUE/pull/16)
as `a7fdd5da`. The repository packaging script rebuilt its clean Release stage from that
merged tree and auto-bumped `AssemblyFileVersion` from 1.6.3 to 1.6.4; the version stamp is
tracked in this change. Packages are unsigned and retained locally:

- `artifacts/pCUE_1.6.4_setup.exe`: 2,636,992 bytes, SHA-256
  `FD554C86BE1E5C7F9149D33F003188902C51CA8A4F89AE5A22BD515DC29A7150`.
- `artifacts/pCUE_1.6.4_portable.zip`: 677,880 bytes, SHA-256
  `5BAE8EDFCCF2ED88DBD2977E217A038A0BFDC85619A388A62FBF2F437AE12099`.
- Staged `pCUE.exe`: FileVersion 1.6.4, SHA-256
  `202CD69418CBE994B73A2874CBC0958874B07F99EC8E4673204A4AC8B4F2EBBB`.

Both SHA-256 sidecars match. The ZIP contains only the expected five staged files: the app,
its config, HidSharp, LibreHardwareMonitorLib and NumericUpDownLib. The offline
`Invoke-LocalCI -NoPack` gate passed before packaging. No pCUE process or fixture on Sound-PC
was touched for this package. Release-feed promotion and Sound-PC installation are separate
steps requiring a live bench preflight.

Package/version-stamp [PR #17](https://github.com/crmaris/pCUE/pull/17) merged as `d8c580b25f41`.
The four assets were uploaded to a **draft**, unpublished
[v1.6.4 release](https://github.com/crmaris/pCUE/releases/tag/untagged-76eaa7b3b67b42d18d72)
targeting that commit; GitHub's installer/ZIP asset digests match the local hashes above.
The public update feed remains at 1.6.3.

Guarded Sound-PC installation was completed through CentralControl, leaving pCUE **closed**:

- Read-only Operator gate `37cb0878-efdb-4ca8-84b4-8efb25376efa` returned three fresh pCUE
  1.6.3 status samples at 2026-09-24 22:17:21/23/24 UTC. All six channels reported 0 RPM and
  setpoint 0; Commander was connected and RPM hold was off. The active Operator config had no
  remote token for over 120 seconds, so no protected lease could remain.
- Normal pCUE Commander-close job `ab23e89a-95c3-4ff0-b75a-f082cdfff700` acknowledged the
  disconnect; the app refuses this action if an acquisition lease is active. System stop job
  `3d90ea77-9c0e-4766-aadc-768c8b4b732d` verified the prior installed 1.6.3 EXE hash and
  stopped its process only after the Commander had disconnected.
- Installer artifact `bf21024e-4c28-43bb-a7d1-1ba52b4cafa4` deployed in job
  `1816b296-92e3-4957-beb4-dd050eb5cebb` with exit 0. Postflight job
  `bbd606cf-3b69-4287-ac45-ab787b7e8142` verified the installed EXE at
  `C:\Program Files\pCUE\pCUE.exe`: FileVersion 1.6.4, SHA-256
  `202CD69418CBE994B73A2874CBC0958874B07F99EC8E4673204A4AC8B4F2EBBB`, uninstall
  DisplayVersion 1.6.4, and zero running pCUE processes.

The package/install is verified, but physical behavior of 1.6.4 is not yet verified. The fan
was stopped at the last live readings; once pCUE is closed its current duty is not readable.

## 2026-09-25 — explicit energized stopped-PWM ambient basis (source only)

The owner approved a stopped PWM fan as the ambient condition for the current Seasonic
comparison. `POST /acquisition/confirm-ambient` now accepts optional `basis`; omission retains
the attended physical-off `operator` basis. The exact `stopped-pwm-energized` value is accepted
only on a leased PWM channel with Commander-internal RPM feedback. Confirmation requires a fresh
Commander zero-duty readback, at least three distinct fresh zero-RPM samples across the configured
stability period, the same feedback session, and a recorded operator name/reason. Unknown bases
and a DC-percent channel are refused. Active PWM status advertises
`capabilities.stoppedPwmAmbient=true`; unleased and DC-percent status report false.

For stopped PWM, `ambientConfirmed=true` is a fan-stopped acoustic basis only:
`actuator.commandedValue=0`, `actuator.outputOn=null` (electrical state unknown), and
`capabilities.confirmedOutputOff=false`. The old physical-off `operator` basis retains
`outputOn=false`. Any retarget, output-off, fault, release or RPM movement clears confirmation.
The protected HTTP protocol test and fake-hardware regression checks cover the new wire value,
stability, readback, mode restriction and electrical-state honesty. The first isolated-worktree
Debug build had no NuGet packages; a junction to the repository's already restored pinned
`packages/` resolved that local setup issue. `Invoke-LocalCI -NoPack` then passed Debug build
(four existing HidSharp warnings), 14/14 RPM-hold tests, 48/48 acquisition tests, remote
protocol/CLI, layout and Sync checks. No hardware was opened, actuated or deployed by this change.

## 2026-09-25 — Sync controls corrected, packaged 1.6.3

The Sound-PC owner reported that Sync in the installed 1.6.2 does not move all fan sliders and
numbers together. The same underlying mirroring defect existed in 1.5.6: the numeric handler only
updated sliders, the slider handler only updated numbers, and the event guard added by 1.6.0
prevented either from cascading into the other. `Set Speed` reads the numeric boxes, so its actual
setpoints could differ from the apparently synchronized sliders.

Sync now copies Fan #1's setpoint to all six numbers and sliders immediately when checked. While
checked, editing **any** number or slider updates all twelve controls; while unchecked, editing
one fan only updates its pair. Remote-client edits mark all six setpoints dirty during Sync so
status refreshes do not undo them. Programmatic remote batch assignments still preserve their six
independent values. Help and tooltip text reflect this behavior. A new real-WPF, no-hardware
`scripts/Test-SyncControls.ps1` covers checkbox alignment, Fan #1 and other-fan numeric edits,
slider edits, and independent editing; it is included in local CI.

`Invoke-LocalCI -NoPack` passed: Debug build with only the four existing HidSharp warnings, 14/14
RPM-hold tests, 45/45 acquisition tests, remote protocol/CLI checks, both layout checks (zero
overlaps), and the Sync WPF control test. Release packaging auto-bumped file version to **1.6.3**:

- `artifacts/pCUE_1.6.3_setup.exe` SHA-256 `2AFBA220A3EB3E7783D128756F0FA48036EF8A40392C251B39467CB3A2FE4F68`.
- `artifacts/pCUE_1.6.3_portable.zip` SHA-256 `A56607A0C3BC63675E8EF7AEAC52016F21FCA30BEC9EA593BB2EDBE2C7AC992E`.

Central Control preflight (server 1.73, Sound-PC Host 1.70) identified device
`095b908d-f05d-4e5e-8ef1-528bf65016ef` as `DESKTOP-OU4447V`, Online with fresh heartbeat
and `192.168.1.20`. Its read-only job `ec67f7c8-dc33-4f18-9718-cf6f8ccd117f` confirmed
`C:\Program Files\pCUE\pCUE.exe` at 1.6.2 with one running instance. Remote pCUE API port
5056 was closed before the update.

Published via pCUE PR [#12](https://github.com/crmaris/pCUE/pull/12), merged as `9948c989`,
and [v1.6.3](https://github.com/crmaris/pCUE/releases/tag/v1.6.3) with all four assets.
GitHub's installer and portable asset digests matched the local package hashes above. The
`powenetics-updates` `apps.pcue` feed was updated to 1.6.3 with the release URL and installer
SHA-256 via [PR #8](https://github.com/crmaris/powenetics-updates/pull/8), merged as `ed0fc191`.
The GitHub repository API and commit-pinned public raw file confirmed the new values. The
branch-based raw CDN briefly served cached 1.6.2 immediately after merge; it then refreshed
and was verified serving 1.6.3 with the exact installer URL and SHA-256 above.

Central Control cached the installer as artifact `21151b56-c3d8-4a78-9d59-61d4692c6b8a`.
The first silent-install job `d0c1578c-727d-4d66-b92b-dcda3d78e1d0` exited 5 and left
1.6.2 installed. A logged retry, job `eee5dffb-3b67-44ff-afbc-091929b98f91`, succeeded
with no reboot. Read-only postflight job `98e2941c-d31f-4b5e-ad6e-bcd8152aaef9` verified
`C:\Program Files\pCUE\pCUE.exe` is 1.6.3 (installed EXE SHA-256
`66419CD659318AC8806C329EA9424D9586ACE176727162A8EE587D3D5FDBAB0F`). The silent
installer left pCUE closed; the owner subsequently reported Sound-PC OK. A physical tachometer
closed-loop RPM match on 1.6.3 has not been instrument-logged in this session. When asked
specifically whether Sync moved all twelve controls and Fan #3 held near 1,000 RPM against the
external tachometer, the owner replied "all good" after using Sound-PC. This is owner-reported
bench acceptance, not a captured RPM trace.

## 2026-09-23 — CLI e2e + acquisition race fixes (unreleased, master only)

New `scripts/Test-CliE2E.ps1`, wired into local CI: the real CLI against a loopback stub server
covering all four exit codes (12 checks: status/info/duty/loglevel/shot/401/usage×3/unreachable).
Two environment lessons recorded in place: the stub runs in a child pwsh PROCESS because
`Stop-Job` cannot interrupt `HttpListener.GetContext()` here, and the script ends with explicit
`exit 0` because `$LASTEXITCODE` is session-global while `=` assignments are scope-local (a leaked
exit 2 failed the gate from inside the `Step` wrapper).

Real race found and fixed in the acquisition suite: the worker's background pass consumes fresh
sample sequences before a queued `Renew` evaluates them, so fixed `Advance` scripts could stall in
Approaching forever under load. `Stable()` is now a convergence loop (new sequence per attempt),
phase assertions go through `WaitPhase()` (terminal phases fail fast, stall budget otherwise), and
the expiry test's conjuncts are labeled. 45/45 across 10 consecutive runs plus a green full gate
after the fix. Packaged 1.6.2:

- `artifacts/pCUE_1.6.2_setup.exe` SHA-256 `BDB714D8354BC9B174C5E795433A8B0F5CA5AF9D1D6537C6606335FF7ABB3F2F`.
- `artifacts/pCUE_1.6.2_portable.zip` (hash in its `.sha256` sidecar).

Published 2026-09-23: commit `ecff0d6` + tag `v1.6.2` pushed to master, full GitHub Release
[v1.6.2](https://github.com/crmaris/pCUE/releases/tag/v1.6.2) with all 4 assets, and
`components.json` `apps.pcue` moved to 1.6.2 (`BDB714D8…`, commit `27c5ef0`) — the updater now
offers 1.6.2. Bench hardware acceptance still owed.

## 2026-09-23 — nit sweep + README + test-stall fix, packaged 1.6.1

Follow-up to the improvement batch (all already on master): GDI+ `try/finally` in `make-icon.ps1`,
stale-hash + stale-zip warnings in `sign.ps1`, binary markers (`.ico/.exe/.zip/.pfx`) in
`.gitattributes`, README user docs (DPAPI token, logon-task autostart, signer pin, watchdog,
auto-reconnect, bench `-DryRun`). HelpWindow Close (`IsCancel` + `Click`) and the layout gate's
missing window-bounds check are both deliberate patterns, documented in place — no change.

Test fix with a real finding: the acquisition suite flaked twice in `Fixture.Stable()` under load.
The worker promotes phases async to `Renew()`, so phase assertions now go through `WaitPhase()`
(terminal Fault/Expired/Released fail fast; otherwise ~10 s stall budget for AV-scan freezes on
freshly-built exes). 45/45 across 4 consecutive runs after the fix. Gate green via
`Invoke-LocalCI -NoPack`, then Release-packed:

- `artifacts/pCUE_1.6.1_setup.exe` SHA-256 `318E6BADC6B4C9EEE6192A2AA62C624216F765E1D049967C4AF2EB107296A927`.
- `artifacts/pCUE_1.6.1_portable.zip` (hash in its `.sha256` sidecar).

Published 2026-09-23: commit `68c7e60` + tag `v1.6.1` pushed to master, full GitHub Release
[v1.6.1](https://github.com/crmaris/pCUE/releases/tag/v1.6.1) with all 4 assets, and
`components.json` `apps.pcue` moved to 1.6.1 (`318E6BAD…`, commit `9f097b8`) — the updater now
offers 1.6.1. Bench hardware acceptance still owed.

## 2026-09-23 — improvement batch (unreleased, master only)

Offline work only; no hardware calls, no packaging (file version stays 1.6.0), no manifest change.

Trust: updater gained optional `ExpectedSignerThumbprint` pinning (new `Update_Signer_Thumbprint`
setting, empty = integrity-only as before; mismatched/unsigned downloads deleted + refused) with an
offline signer-helper test; server token now DPAPI-sealed at rest (`Remote/ProtectedToken.cs`,
legacy plaintext migrates on next save, `--remote-token=` sealed immediately); autostart moved from
HKCU Run to a logon scheduled task (`/rl highest`, no per-logon UAC prompt, legacy Run value
removed as migration).

Reliability: tach read failures debounced 3× before dropping the session; frame-desync recovery
after 500 reports without CRLF; Commander auto-reconnect on USB arrival when auto-connect is on
(5 s debounce, arrival subscription torn down on close); UI-stall watchdog (5 s pool ping, 20 s
threshold) revokes an acquisition lease to park output at zero; `AppLog` rotates at 2 MB (one `.1`
backup) with rotation-safe failure handling; `Settings.Upgrade()` guard in `App.OnStartup` (no-op
under the pinned AssemblyVersion).

UI/docs: Kill/Reset buttons to white-on-red, autostart checkbox yellow wash removed, help documents
DPAPI + memory-only client token; full DPI-fluid rewrite explicitly deferred (fixed 626×687 layout
per manifest decision). `bench-validate.ps1` gained `-DryRun`, wired into local CI.

Tests: `RemoteProtocolTests` gained offline hardware-guard checks (absent Commander fails safe,
WriteFanSpeed validation, unsigned-signer helper) and a loopback discovery-responder check. Gate
green via `Invoke-LocalCI -NoPack` (14/14 hold, 45/45 acquisition, remote incl. new checks,
bench dry-run, 18+116 layout zero overlaps). Note: one transient acquisition timing failure seen
under parallel MSBuild load, 45/45 on immediate re-run — suite is timing-sensitive, not a code
regression (no linked files changed). GitHub Actions CI deliberately NOT added: pCUE has no
registered self-hosted runner and gets local-only validation until the owner approves one.

## 2026-09-23 — full code-review hardening, packaged 1.6.0

A full review (hardware/control, remote/security, UI/updater, build/tests) found no ship-stopping
defect in fencing, acquisition safety, versioning or packaging, and produced 3 CRITICAL + ~12 MAJOR
fixes, all applied on master. Offline validation and unsigned 1.6.0 packaging are complete; no
hardware calls or deployment were performed.

Security: legacy mutating API routes now require POST and refuse cross-origin browser requests
(loopback CSRF closed; `/hold/config` and `/log/level` enforce POST only when mutating, reads stay
GET). Legacy JSON bodies are bounded at 32 KB and fail closed with 400; server 500s are sanitized;
`?token=` still works on legacy routes but logs a deprecation warning (header preferred);
acquisition stays header-only. HTTP concurrency is capped (20 requests, 4 streams); `/stream`
interval clamped to 200–10000 ms and cancellable. SSE client caps lines at 1 MB. Discovery beacon
is rate-limited per sender and documented LAN-trust-only.

Correctness: ordinary Commander reads now validate length + status byte like acquisition reads;
`TryReadFanPower` distinguishes off (0) from unknown (null); `WriteFanSpeed` validates
channel/range; firmware read validates framing; busy-open reports "in use" distinctly;
`NumericUpDownLib` marked `<Private>True`. Hold loop: `FineDutyStep` fixed at 1 (hardware
resolution), `Status`/`CurrentDuty` volatile, stabilization on `Stopwatch`, `UpdateTarget` throws
on bad input. Tachometer staleness unified on `Stopwatch`, tunables clamped. Acquisition:
field-wise lease fingerprint, length-constant token compare, pre-lease status defaults to channel 1,
slew capped, `outputOn` documented, worker-dispose no longer leaks the queue. `AppLog.Level`
volatile; file writes outside the global lock.

UI/updater: disconnect revokes acquisition fire-and-forget (was UI-thread deadlock);
`InvokeOnUi` 10 s timeout on all remote-UI marshals; `GetStatus` reads HID/tach off-UI;
CPU LHM sweep on pool with 3-value marshal; autostart registry null-safe + `DeleteValue(_,false)`;
Kill-iCUE disposes per-process with `WaitForExit` and no stack-trace dialog; numeric/slider
mirror guarded; remote mode no longer feeds local stats; updater trust documented as
integrity-only (no Authenticode); downloads capped at 64 MB with cancel cleanup and filename
sanitization; single-instance mutex + unhandled-exception handler; fan GroupBox labelled with the
%/RPM dual scale; manifest declares Win7–10/11 support with DPI-awareness decision recorded;
`App.config` synced to all 12 settings; assembly company/copyright set to Cybenetics LTD.

Tests/build: `pCUE.sln` now includes `RpmHoldTests` + `AcquisitionTests` (with `ProjectGuid`s);
`Invoke-LocalCI` enforces `scripts/WarningBaseline.txt` (3 normalized CS0612 lines);
`pack-release -Configuration` validated with non-Release warning; `bench-validate.ps1` fixed
(`Wait-Stable -Tag`, null-safe `Response.StatusCode`, text evidence, ≤1500 RPM clamps, final-state
diff, HTTP-token sniffing warning); `make-icon -Blades` validated 2–12; layout gate logs its
2 px tolerance. `RemoteProtocolTests` gained legacy POST/Origin/malformed-body/`?token=`/GET-status
checks. `artifacts/` pruned to cited 1.5.5/1.5.6/1.5.8/1.5.9 + new 1.6.0 per the newest-only rule.

Gate (this session): Debug build (baseline 3 warnings only), 14/14 RPM-hold, 45/45 acquisition,
remote protocol integration (incl. new legacy-security checks), CLI parse, both WPF layout checks
(18 Help + 116 Main, zero overlaps) — all green via `Invoke-LocalCI -NoPack`. Then Release-packed:

- `artifacts/pCUE_1.6.0_setup.exe` SHA-256 `082ED056DD45DB5D482D1A9390CD1AB17A5C6FD250813512853F100A0E82FD0D`.
- `artifacts/pCUE_1.6.0_portable.zip` (hash in its `.sha256` sidecar).

Not published at pack time; published 2026-09-23: commit `867b5b2` + tag `v1.6.0` pushed to
master, full GitHub Release [v1.6.0](https://github.com/crmaris/pCUE/releases/tag/v1.6.0) with all
4 assets (setup, portable + sha256 sidecars), and `crmaris/powenetics-updates` `components.json`
`apps.pcue` moved to 1.6.0 (`082ED056…`, commit `a50a7ab`) — the in-app updater now offers 1.6.0.
Bench acceptance (descending/retarget/dither, 3-pin rejection, restart read-back, post-Stop
honesty) still owed on hardware. The public updater feed now points at 1.6.0.

## 2026-09-23 — three-pin DC and four-pin internal feedback acquisition, packaged 1.5.9

Branch `codex/commander-dc-acquisition` extends the protected acquisition actor to three-pin DC
drive percentages as well as four-pin PWM. Offline validation and unsigned 1.5.9 packaging are complete; no hardware calls or deployment were performed.

Lease JSON adds optional `driveMode`: `dc-percent` selects three-pin DC and `pwm` selects
four-pin PWM. Omission means `pwm`, preserving the previous four-pin-only contract. Mode is
part of lease idempotency. Status adds `driveMode` and `capabilities.explicitDriveMode:true`;
the actuator unit remains `percent`. DC percentage is neither measured volts nor PWM duty.
Idle status reports the explicitly configured mode (null for Auto/disconnected); admission
also checks the hardware-detected type. A lease never changes channel mode automatically.

Owner correction later on 23 September: three-pin DC uses the assigned, exclusively owned
external UT372; four-pin PWM uses the Commander's own channel RPM and needs no external tachometer.
The ordinary pCUE path already supports Commander feedback; the protected path now obtains it
from validated raw HID polls rather than its UI cache. Internal frames use source
`commander-internal`, nullable battery status, a connection-and-channel sample session and a
sequence incremented only by a successful raw poll. Undefined/short/error replies remain null,
never zero. DC uses `external-hid` with the existing battery and exclusive UT372 requirements.

`GET /acquisition/status?channel=1..6` performs a serialized read-only preflight for a specific
idle channel: configured mode, validated detected mode and selected RPM feedback. It never changes
mode or output. During a lease it returns the actual owned channel, irrespective of the query.
The old query-free GET remains available. Capabilities add `feedbackSource` and
`exclusiveFeedbackOwnership`; `exclusiveTachOwnership` remains a compatibility alias for exclusive
ownership of the selected RPM feedback. Mode mismatch/unknown cannot advertise feedback ownership.

Both modes retain bounded software RPM approach, fixed-percent freeze, lease expiry and
fault-to-zero policy. Physical mode readback
checks response length/status; mode loss/change revokes ownership. The device serializes a
fresh mode check and the last lease/configuration check with every nonzero protected write.
Zero cleanup remains possible after mode loss/expiry. Three-pin RPM targets use software
percent adjustments, never the Commander's unsupported three-pin fixed-RPM command.

Percent zero still does not prove electrical power-off in either mode. Ambient continues to
require lease-scoped operator physical-off confirmation and genuine fresh stable zero RPM.
No current-limit or measured-voltage capability is added. Tests cover DC approach/freeze,
software RPM targeting, backward compatibility, mode mismatch/unknown, changed lease identity,
mode changes while frozen and at the final write fence, expiry during mode inspection, and
the HTTP drive-mode field. The first DC-mode implementation passed through the owner's safe-dotnet wrapper:
Debug application build (only the four existing HidSharp obsolete warnings), 14/14 ordinary
RPM/tach tests, 36/36 acquisition checks, loopback remote protocol integration and both WPF
layout checks. Retained gate log: `artifacts/validation/commander-dc-20260923/offline-validation.log`.
The final internal-feedback/channel-preflight gate passed through the safe-dotnet wrapper:
Debug build, 45/45 acquisition tests, 14/14 RPM/tach tests, remote protocol integration,
CLI parse and both UI layout checks. Only the four existing HidSharp obsolete warnings remain.
Tests include invalid raw HID replies, genuine zero, source mismatch, stale feedback at the
last write fence, no external tach for PWM, and no internal fallback for DC. These are offline
results, not physical fan or electrical-off validation.

The normal Release pack automatically bumped file version to 1.5.9 (assembly version stays
1.1.0.0) and produced both unsigned packages:
- `artifacts/pCUE_1.5.9_setup.exe` SHA-256 `0766162F0311A6A733F523B527669BBA2C8867D8A69BC4EC3B32C904E41B1F7A`.
- `artifacts/pCUE_1.5.9_portable.zip` SHA-256 `1902B13ADDC36CE368E47032837E505EE7AB864C2C53A181848D11E378EA5297`.
Retained logs: `artifacts/validation/commander-feedback-1.5.9/commander-feedback-validation.log`
and `commander-feedback-package.log` in the same folder. Temporary orchestration files/logs
were removed after preserving evidence. No hardware opened; Sound-PC deployment and physical
three-/four-pin acceptance remain pending. The public updater feed is unchanged. No hosted CI
fallback or runner changes were used. The Desktop CI handover is absent and no matching Recycle
Bin item was found; this repository's documented local gates were used.
## 2026-09-22 — acoustic-acquisition extension, published offline prerelease 1.5.8

Isolated branch `codex/noise-acquisition` adds an independent, lease-controlled PWM acquisition
actor. `Control/PwmAcquisitionController.cs` accepts explicit per-DUT limits, approaches a fixed
whole-percent duty or RPM target, then freezes duty while continuing fresh external tachometer,
overspeed, drift, connection and ownership checks. Ordinary RPM hold and its existing lost-signal
policy are unchanged. Commander writes and connection changes are fenced at the device layer
during a lease; ordinary UI/API controls refuse ownership conflicts.

`GET /acquisition/status` and `POST /acquisition/{lease,renew,target,freeze,output-off,release,confirm-ambient}`
implement protocol version 1 shared with Noise Auto Testing. Every route requires the configured
`X-pCUE-Token` header, including loopback; acquisition never accepts URL credentials. Mutation
bodies are bounded JSON. A lease has a UUID operation, channel 1–6, owner, 10–120 s duration and
validated limits; identical lease retries return the same private token. Status never contains
that token. Mutations require the lease token and operation ID. Expiry, cancellation and faults
attempt duty zero; failed readback leaves an explicit physical-attention fault.

The tachometer holds `Global\Cybenetics.BenchTachometer.1A86_E008` for its complete HID connection
on a dedicated owner thread, for both ordinary and acquisition use. Acquisition requires the
explicitly assigned external tach channel, current sample session/sequence and monotonic freshness;
it never falls back to the Commander tach. Both applications must ship this ownership extension
before relying on cross-application exclusion.

**PWM zero is not electrical power-off.** `confirmedOutputOff` remains false. Ambient readiness
requires a lease-scoped recorded operator name/reason after confirmed duty zero and distinct,
fresh stable zero-RPM samples. The confirmation is invalidated by output or sample-session changes.
This supports attended physical-off setup only; unattended ambient-to-product switching still
requires a separately verified physical power gate. No physical hardware was opened, actuated,
reset or deployed during this implementation. Live safety/measurement acceptance remains pending.

Offline validation: Debug build, 14 existing tach/ordinary-hold checks, 26 acquisition protection
checks using fake hardware and clock, expanded loopback HTTP auth/method/body checks, and both WPF
layout windows passed. Existing HidSharp obsolete warnings remain. Validation ran inside the
owner's safe-dotnet mutex via a temporary MSBuild target invoking the repository's native Visual
Studio MSBuild pipeline. The final gate log is retained at `artifacts/validation/acquisition-1.5.8/acquisition-final.log`. Post-review regressions cover expiry crossing a blocking read, failed release/output-off acknowledgements, and worker retirement before hardware disposal. Release packaging also passed with the required installer:

- `artifacts/pCUE_1.5.8_setup.exe` — SHA-256
  `798EDC052AA22855E3F2BE21930CF23781454618FFF5D6E6E08E64734C6F3CA9`
- `artifacts/pCUE_1.5.8_portable.zip` — SHA-256
  `2B60BD52F9B6861C5303C51EA7B1121AB860B76FAEBCD742FDF35D55958274B7`

Artifacts are unsigned and not installed on Sound-PC. Public PR #9 merged as `8d15a1f` on master;
https://github.com/crmaris/pCUE/releases/tag/v1.5.8 is explicitly a prerelease with physical acceptance pending.
GitHub asset digests match the hashes above, and the merged source tree matches the validated build.
Compact release evidence: `artifacts/validation/acquisition-1.5.8/release-verification.json`.
Repository visibility was already public and remains so. The automatic updater feed is unchanged.
Temporary validation orchestration files and the completed isolated worktree are removed after publication.

## What it does
Reads the Commander PRO over USB-HID and shows per-fan RPM (Current/Min/Max/Avg) plus CPU
Temp/MHz/Load; lets the user set fan mode (Auto / 3-pin / 4-pin / Disconnect), fan speed
(PWM % or fixed RPM), sync all fans, and auto-start with Windows. The same window can target local
hardware or another pCUE PC and mirror/control it live. Requires admin (manifest
`requireAdministrator`) so LibreHardwareMonitor can load its kernel driver.

## Key files (all under `pCUE/`)
- `MainWindow.xaml` / `MainWindow.xaml.cs` — the UI, polling, stats rendering, remote-target impl.
  (The HID protocol no longer lives here — see below. Stats are computed where values are
  produced via `RunStatSet`, NOT parsed back out of TextBoxes; control arrays are built explicitly
  from named fields in the ctor, so XAML reorder cannot scramble Current/Min/Max.)
- `CommanderProDevice.cs` — the whole Commander PRO HID session: connect (with distinct
  wrong-device / not-found outcomes), serialized reads/writes, status-byte checking, per-channel
  `_lastCommandedDuty` tracking (only updated on ACCEPTED writes).
- `CorsairLightingProtocolConstants.cs` — Commander PRO HID command bytes.
- `Tachometer/IBenchTachometer.cs` — the contract every external RPM meter implements; the display
  override, RPM hold and acquisition actor read the meter only through it. `MainWindow.bench_tach`
  is volatile and swapped by the panel's **Source** selector (`Tach_Source` setting).
- `Tachometer/HidTachometer.cs` — handheld USB-HID meter (UT372, VID 1A86 / PID E008).
- `Tachometer/OpticalTachometer.cs` + `Tachometer/RpmLogger/` — the RPM Logger optical tachometer
  (Seeed XIAO RP2350, USB CDC, VID 2886), ported from Faganas 12VO's `FanSpeedBoard*`. Spec: the
  "Serial protocol" section of `E:\All projects\RPM Logger\README.md`. See the 2026-12-16 entry.
- `Remote/PcueRemoteModels.cs` — protocol-v2 typed status/action/discovery contract.
- `Remote/PcueRemoteClient.cs` — embedded HTTP/SSE client, command serialization, discovery, and
  automatic reconnect. It is part of pCUE; the PowerShell CLI is not a GUI dependency.
- `Remote/RemoteControlServer.cs` — authenticated local/LAN control API used by another pCUE and
  the optional CLI.
- `Properties/AssemblyInfo.cs` — versions.
- `tests/RemoteProtocolTests/` (at repo root) — dependency-free net48 loopback integration suite.

## How the numeric fan box works (important)
One `UIntegerUpDown` per fan does double duty: on **Set Speed**, value **≤ 100 → PWM power %**
(`WRITE_FAN_POWER` 0x23, a single 0–100 byte), **> 100 → fixed RPM** (`WRITE_FAN_SPEED` 0x24,
16-bit). This overloading is **deliberate and unambiguous** — no real fan runs below 100 RPM, so
that band is free to mean percent (owner, 2026-08-08). Don't "fix" it with a mode selector.

The Commander PRO's fan-power command is **whole-percent only** — there is no sub-1% duty over the
protocol.

### Commander PRO hardware limits (verified on the bench, 2026-08-08)
- **Fixed-RPM targeting (0x24) works on 4-pin/PWM channels only.** On a **3-pin (DC)** channel the
  Commander offers fixed **percent** only — commanding an RPM there does nothing and the fan can sit
  still. This is a firmware limitation, not a pCUE bug, and it is why the closed-loop RPM hold below
  exists. (Owner confirmed; matches iCUE's own behaviour.)
- A 3-pin fan **does** have a speed-sense wire (pin 3) — the *4th* wire is PWM control, not sense.
  Wire **colours vary by maker** (this lab has fans using purple, not the conventional yellow, as
  the third wire), so never infer function from colour: the definitive test is whether the Current
  column reports RPM for that channel.
- 3-pin fans are driven by **voltage**, so they will not start below roughly 7 V — a target under the
  fan's start-up speed leaves it stationary.
- Packet layouts were verified against the reverse-engineered protocol and are correct:
  `0x28` = `[0x02, fan, mode]`, `0x23` = `[fan, duty]`, `0x24` = `[fan, rpm_hi, rpm_lo]`.
- **Every write is status-checked (2026-08-25).** `CommanderProDevice.WriteFan*` returns false when
  the device's reply carries `0x01`; the UI shows "Rejected by device" and the remote API returns
  the error to its caller. A rejected command no longer looks like success anywhere.
- **The status byte is `_in[1]`, NOT `_in[0]`** (fixed 2026-08-25, see session log). `_in[0]` is the
  HID **report id**. HidSharp 2.1's own XML docs settle it — `HidStream.Read`: *"The buffer to fill.
  Place the Report ID in the first byte."*, and `HidDevice.GetMaxInputReportLength`: *"including the
  Report ID byte. If the device does not use Report IDs, the first byte will always be 0."* The
  Commander PRO does not use report ids, so **`_in[0]` is always `0x00`** — which is also
  `PROTOCOL_RESPONSE_OK`, so a check against it can never fail.
  The device payload therefore starts at `_in[1]` (status) and the first DATA byte is `_in[2]`,
  which is why every read here is one index higher than liquidctl's (`res[0]` status, `res[1:3]`
  RPM, `res[1..3]` firmware — `res` carries no report id).
  Cross-checked against the **Case Tests Project** (`E:\All projects\Case Tests Project Corsair
  Commander Real System\Form1.cs`), an independent Commander PRO app: identical indices, and it
  never reads `inbuf[0]` or `inbuf[1]` at all. Neither app ever validated the status byte, which is
  why the wrong index survived so long.
  **Do not "simplify" any of these indices without re-deriving that offset.**

## Closed-loop RPM hold (`pCUE/Control/FanRpmHoldController.cs`)
Because the Commander will not regulate by RPM on a DC channel, pCUE closes that loop in software:
`target RPM → controller → Commander duty % (0x23) → fan → RPM feedback`. The strategy is ported
from the Fan Control Application's `FanRpmController` (step-based proportional: coarse step when far
from target, fine step when near — deliberately not an aggressive PID).

**Feedback source is whatever is live.** `ReadHeldFanRpm(channel)` checks the assigned bench
tachometer (whichever meter **Source** selects) directly at control-read time, then falls back to a
separately cached fresh Commander reading. Display-cache timestamps cannot extend the external reading's lifetime. So one loop covers both a fan with no usable tach wire
and a 3-pin fan the Commander can read but won't regulate. It refuses to start with no feedback
rather than running blind.

**One deliberate difference from the original:** its actuator was a PSU voltage with millivolt
resolution; ours is whole-percent duty, so the finest move is 1% (~20–50 RPM on a real fan). A
tolerance tighter than one duty step is unreachable and a naive loop would oscillate forever, so
`ResolutionLimitReversals` detects the bracketing. **Since 2026-08-25 the default response is
duty dithering** (`DitherEnabled`, remote key `dither`): alternate the two adjacent duties, each
for the full `SettleDelayMs`, so inertia averages an effective sub-1% duty; the error sign picks
the leg each window and the loop exits dithering if the error exceeds `RpmTolerance*3`. With
dither disabled it parks on the closer duty as before and reports "at 1% duty resolution limit".
Dither changes WHERE the loop settles, not how fast it converges — no settle times were touched.

Stops on: user Stop, lost feedback (8 consecutive bad samples — **fan is left at its current duty**,
still cooling), saturation at 0/100% while off target, timeout to first stable, manual **Set Speed**
(the user taking over), a device-rejected duty write (the actuator lambda throws; the loop faults
out instead of steering blind), Commander disconnect, and app close.

Since 1.5.6, Stop serializes cancellation with actuator writes: once it returns, the old loop cannot
overwrite a manual command or a replacement hold. Each hold captures its own channel and validated
configuration. Changing the tach assignment or held fan's mode stops the hold; viewing a remote PC
does not change the local tach assignment. Invalid settings are refused atomically. Only the target
changes live; other settings apply on the next start. Retargeting clears all previous target history
and starts a new timeout/stabilization window. Missing feedback clears Stable immediately.

## Hard constraints — do not break
- **LibreHardwareMonitorLib pinned at 0.9.4.** Do not upgrade (0.9.5+ force HidSharp 2.6.4, which
  removes the obsolete `HidSharp.HidDeviceLoader` the Commander PRO code depends on, and switch to a
  RID-split NuGet layout the classic project can't resolve). CPU Temp/MHz/Load are read from LHM.
- **HidSharp pinned at 2.1.0.** The Commander PRO code uses the obsolete `HidDeviceLoader.GetDevices`
  API; the bench tachometer uses the modern `DeviceList.Local` API — both live in 2.1.0.
- **AssemblyVersion stays `1.1.0.0`** (stable identity for settings). **AssemblyFileVersion
  auto-bumps on every _Release_ build** via an inline MSBuild task in the csproj — expected; don't
  hand-edit it. It is the version the updater compares, and the title bar shows it at runtime. Every
  Release build (including each `pack-release.ps1` run) bumps it.
  **The scheme is "+0.1" on a THREE-part version, and the last component is a tenth that carries:**
  `1.3.8 → 1.3.9 → 1.4.0 → 1.4.1`. It never reaches `1.3.10` (owner decision, 2026-08-08).
  Comparison is `System.Version`, so a two-digit component would still have sorted correctly — the
  rollover is a presentation decision, not a correctness one.
- **C# language version is pinned to `12.0`** (`<LangVersion>` in the csproj) on .NET Framework 4.8.
  Language-only features work. Anything needing new **runtime** types does not: records/`init` need
  an `IsExternalInit` shim, async streams need `Microsoft.Bcl.AsyncInterfaces`, `Index`/`Range` need
  their own types, and default interface members are impossible. Don't enable `<Nullable>` — the
  existing code isn't annotated and it would bury the build in warnings.

## Build
```
MSBuild pCUE\pCUE.csproj /p:Configuration=Debug     # or Release (bumps file version)
```
VS2022 Enterprise MSBuild: `C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe`.
Packages are NuGet-restored (`packages/`, gitignored). App can't be launched by name via the
computer-use access resolver (dev exe isn't Start-menu registered); launch the built exe directly.

## Release packaging  (`build/`)
**STANDING RULE (owner, 2026-08-08): ALWAYS build the installer.** Every time you finish a change
worth committing, run `pack-release.ps1` so `artifacts/pCUE_<ver>_setup.exe` exists and matches the
committed source. Do not leave a session with code changes but no installer built.

```powershell
pwsh build\pack-release.ps1                      # portable zip + single-file installer
pwsh build\pack-release.ps1 -SkipInstaller       # zip only
pwsh build\pack-release.ps1 -Thumbprint <cert>   # signed (see build\sign.ps1)
```
Outputs land in `artifacts/` (gitignored): `pCUE_<ver>_setup.exe` (Inno Setup, ~2.8 MB),
`pCUE_<ver>_portable.zip`, each with a `.sha256`.

**Never package `pCUE\bin\Release` directly** — it accumulates files from older builds (Core Temp,
`OpenHardwareMonitorLib`, `*.vshost.*`) that must not ship. The script deliberately *rebuilds into
an empty* `artifacts\stage\pCUE` so only what the project currently needs is staged, then drops
`*.pdb`/`*.xml`.

Two ordering rules the script encodes — **do not "simplify" them**: the staged app exe is signed
**before** packaging (signing `setup.exe` does not sign its payload), and each artifact is signed
**before** its `.sha256` is computed.

Installer facts: `build/installer/pCUE.iss`, `AppId` GUID `{FFD36531-…}` — **never change it**, it
is how Windows recognises an in-place upgrade. `PrivilegesRequired=admin` (the app needs it),
`CloseApplications=yes` so an update can replace a running `pCUE.exe`, and the HKCU `Run` value is
removed on **uninstall only** so an in-place update keeps the user's Auto Start choice.

## In-app remote pCUE + debug logging
The main window's **Target** strip selects **This PC** or **Remote**. Remote uses the same fan,
Commander, CPU, tachometer, settings and Reset/Kill buttons; incoming typed snapshots update the
existing controls, and edits are sent back through the embedded client. It consumes a continuous
SSE status stream at 500 ms and reconnects with bounded 1/2/5/10-second backoff after a network
loss. Host/port persist; the **client token is memory-only** and is sent only in `X-pCUE-Token`.

The remote instance must run protocol v2 (`status.protocolVersion >= 2`, first shipped in 1.5.5).
Older pCUE versions are rejected with a clear update message rather than producing a half-working
UI. In client mode this instance temporarily stops its own API/beacon so it cannot proxy a request
to a third PC. Its local Commander/tach session keeps running; local UI state and monitoring are
restored when Target returns to This PC.

On the target, **Allow remote** starts the `RemoteControlServer` and passive discovery beacon. The
server setting, port and server token are user-scoped settings and persist. An empty server token
binds to loopback only; a non-empty token is what enables the LAN prefix. Command-line flags remain
available for one-off/automation launches:

```
pCUE.exe --remote --debug                              # loopback, saved/default port
pCUE.exe --remote-port=5056 --remote-token=SECRET      # LAN, token required
```

- `--debug` sets the log to **Debug** and mirrors it to
  `%LOCALAPPDATA%\pCUE\logs\pcue_<stamp>.log`.
- **Security:** loopback is always allowed; **any non-loopback request is refused unless a token
  matches**, so widening the prefix cannot accidentally expose unauthenticated fan control. Token
  goes in `X-pCUE-Token` or `?token=`. Binding a non-loopback prefix needs elevation (pCUE already
  runs elevated) and a firewall rule for TCP 5056 / UDP 5057.
- **Discovery** (`Remote/DiscoveryBeacon.cs`): a *passive* UDP responder on 5057 — it answers a
  `PCUE_DISCOVER` probe with app/protocolVersion/version/host/url/requiresToken and is otherwise
  silent. It never returns the token.
- **CLI:** `tools/pcue-cli.ps1` reaches **every** endpoint; `tools/pcue.cmd` is a shim so it reads
  as `pcue status`. `pcue commands` prints the lot. Host and token come from `PCUE_SERVER` /
  `PCUE_TOKEN`, so the CLI token is never written to disk. With no server named it tries loopback,
  then LAN discovery. `apply` sends all six GUI setpoints atomically; `average`, `autostart`,
  `autoconnect`, `tach-adjust`, and `kill-icue` cover the new GUI parity endpoints. `-Json` on
  anything for raw output. **Exit codes are load-bearing** — `0` ok, `1` pCUE refused, `2` nothing
  reachable, `3` bad usage — so a bench script can tell "the app said no" from "the app was not
  there". The old spellings (`debug`, `cpu-start/stop`, `tach-connect/disconnect`) remain aliases.
  `GET /` lists every endpoint at runtime.

### Protocol-v2 validation
`scripts/Invoke-LocalCI.ps1` now builds/runs `tests/RemoteProtocolTests`: correct-token and
wrong-token paths, typed status and SSE snapshots, all GUI-parity routes, six-setpoint JSON body,
stream loss plus automatic reconnect, manual disconnect, and rejection of protocol v1. The same
pipeline parses the CLI, renders/measures both WPF windows, and packages the installer.

### Logging (`pCUE/Diagnostics/AppLog.cs`) — read this before adding diagnostics
The rest of the app logs through `Debug.WriteLine`, which is `[Conditional("DEBUG")]` and therefore
**compiled out of Release builds** — the builds users actually run produced *no* diagnostics, which
made a remote hardware fault undebuggable. **Use `AppLog` for anything that must survive Release.**
It keeps a 4000-line ring buffer (served by `GET /log`) plus an optional file.

Every Commander PRO write is traced with its command bytes **and the device's reply**, including
the status byte (`0x00` OK / `0x01` error) — and since 2026-08-25 the status byte is also
**enforced**: writes return false on rejection, the UI reports it, and a rejected duty write
during a hold faults the loop. The file mirror keeps a `StreamWriter` open (AutoFlush) instead of
reopening per line.

### `/status` honesty (2026-08-25)
`hold.duty` is `null` unless this session actually set one: `"loop"` (live controller value) while
a hold runs, `"tracked"` (last accepted commanded duty) otherwise, and `dutySource` names which.
The old always-int behaviour once showed 32% while the fan really ran at ~50% — do not go back to
reporting stale controller values after the loop stops.

## In-app updater  (`pCUE/Updates/AppUpdateService.cs`)
Mirrors the Powenetics V2/V3 component updater. Reads the shared **public** manifest
`https://raw.githubusercontent.com/crmaris/powenetics-updates/main/components.json`
(overridable via the `Update_Manifest_Url` setting) and compares `apps.pcue.version` with the
running exe's file version. UI is the bottom strip: **Check for Updates**, an **On start** checkbox
(`Update_Check_On_Start`, default on), and a status line.

Security rules enforced in the service — **keep them**: HTTPS only; the manifest must supply a
`sha256` and a mismatched download is deleted and rejected; a download is **never executed
automatically** — the user confirms twice (download, then install) before the installer is launched
and the app shuts down (it cannot overwrite its own running files). The start-up check only
*reports*; it never pops a dialog and never installs.

**To publish a release:** run `pack-release.ps1`, attach `pCUE_<ver>_setup.exe` to a GitHub Release
on `crmaris/pCUE` (the repo is public, so its release assets are anonymously downloadable), then set
`apps.pcue` `{version, url, sha256}` in the `crmaris/powenetics-updates` manifest. The pack script
prints the exact values. Do **not** point the manifest at `updates.cybenetics.com` — that is Faganas
Light's commercial licensing endpoint, not an app-update feed.

## Bench validation of the RPM hold (2026-08-08, DESKTOP-OU4447V, remote API)
Driven entirely over the remote API against a real Commander PRO + handheld tachometer.

**The fan under test is a PWM fan whose tach never reaches the Commander** (every channel reads
0 rpm). Channel 2, measured:

| Fan 2 mode | 100% | 50% | 20% |
|---|---|---|---|
| **4-pin (PWM)** | 2292 rpm | 1368 rpm | 608 rpm |
| **3-pin (DC)** | will not run | 0 | — |

So for this fan the mode must be **4-pin**. Setting it to 3-pin (the intuitive choice for "no PWM
wire") stops it dead — a PWM fan's controller generally will not run on reduced voltage. Leaving the
channel on **auto** is also wrong: the Commander mis-detects it and ignores duty entirely.

**Closed-loop hold results** (feedback from the bench tachometer):

| Target | Tolerance | Settles at | Duty |
|---|---|---|---|
| 1500 | ±50 (old default) | 1464 rpm | 55% |
| 1500 | ±15 | 1510 rpm | 57% |
| 1200 | ±20 (shipped) | **1200 rpm, err 0** | 43% |

1% duty ≈ 20–25 rpm on this fan, which is why ±50 stopped a full duty step early.

### Both approach directions verified on 1.4.3 (2026-08-08)

Every test above happened to start from a speed **below** the target, which is exactly why the two
1.4.1 defects hid. Re-validated on 1.4.3 in both directions, ±20 tolerance:

| Start | Target | Result | Duty | Time to Stable |
|---|---|---|---|---|
| 1410 rpm (52%) | 1100 — **descending** | 1097–1110, held 75 s | 39% | ~28 s |
| 1105 rpm (40%) | 1600 — **ascending** | 1593–1597, held 33 s | 61% | ~45 s |

**Convergence is monotonic only when ascending.** Descending it undershoots — the first coarse
−5% step took 1410 → 1026 (74 rpm *past* target) and it then climbed back 36→37→38→39%. That is
expected and harmless, but it is the exact shape that made 1.4.1 declare a false `Stable`, so don't
"tidy" the reversal handling without re-running the descending case.

## Bench validation OWED for 1.5.3 — run this at the bench
The 2026-08-25 work (status-byte enforcement, sub-1% dithering, honest `/status`, read-back retry)
has **never touched real hardware**. Until these pass, do not trust new hold runs or quote
rejection behaviour as verified.

**Preconditions**
1. Power the bench PC (`192.168.1.20`) with the Commander PRO + tachometer attached.
2. Start pCUE there; the updater offers **1.5.3** — install it (needs one click at the bench by
   design). Confirm: `Invoke-RestMethod http://192.168.1.20:5056/status` shows `version 1.5.3`
   (older builds silently lack everything below).
3. Remote must be enabled on that instance (it was last time).

**Automated (checks A, B, D)** — from any machine on the LAN, repo checkout:
```
pwsh tools\bench-validate.ps1 -Server 192.168.1.20
```
It prints a PASS/FAIL/SKIP table and dumps evidence to `%TEMP%\pcue-bench\<stamp>\`:
- **A — 3-pin RPM rejection**: an RPM target on a 3-pin channel must come back HTTP 400 naming
  `WRITE_FAN_SPEED`, with a `[DEVICE REJECTED …]` line in `/log`. On the bench PC itself the
  Status_Label should also show the orange "Rejected by device" text — eyeball it while you're there.
- **B — descending convergence + live retarget under dither**: holds fan to 1200 rpm, then LIVE-
  retargets to 1050 mid-run. Passes when both phases reach `Stable` within ±35 rpm. The log tail
  should contain `dither engaged` and/or a bracket-drop/resume line; the descending shape will
  undershoot then climb back (see the 2026-08-08 table above) — that is correct.
- **D — post-Stop honesty**: after Stop, `/status` reports the last ACCEPTED duty with
  `dutySource: "tracked"` (never a stale loop value; `null` only before any command this session).
The harness restores the tachometer assignment afterwards and changes no channel modes.

**Manual (checks C + eyes)**:
- **C — hold across an app restart**: with a fan left running at some duty, close and reopen pCUE,
  reconnect, start the same hold. Pass = log says `HOLD start duty: … Commander reports=N%` with N
  ≈ the real duty (no 40% kick). A `re-read gave N%` Warn line means the retry path fired — fine;
  note it.
- While B runs, watch the Hold status label cycle Ramping → Stabilizing → Stable and settle in
  under ~90 s per phase.

**Then**: paste the summary table + evidence folder into a session-log entry here (win = record,
fail = attach `B_phase*.json` timelines). If A SKIPs because no channel is 3-pin, set one mode to
3-pin first and rerun — that is the one state the harness cannot create safely on its own.

## UI conventions worth keeping
- **The fan numeric box is deliberately overloaded**: `≤100` = power %, `>100` = RPM. No real fan
  runs below 100 RPM, so the split is unambiguous. Don't "fix" it with a mode selector.
- **The RPM hold is reached through the normal Set Speed button**, not its own controls: pick the
  fan the tachometer is on, tick *Adjust fan speed from Tacho*, type an RPM, press Set Speed
  (owner's simplification, 2026-08-08). An earlier design had a second target box and a Hold button
  — it duplicated existing controls and let the two fan selectors disagree, which silently produced
  a loop with no feedback.
- **The bottom strip sits on the bright end of the gradient** — use white for normal state and
  yellow for attention. Orange and lime are unreadable down there.
- The app icon is generated by `tools/make-icon.ps1` (procedural, 9 sizes) rather than kept only as
  an opaque binary. Re-run it to tweak the design.
- Help lives in `HelpWindow.xaml`, opened by the `?` button. Keep it in plain language, and keep the
  two traps that actually cost bench time: the fan-mode drop-down must match the fan, and a fixed
  RPM target only works if the Commander can read that fan's sense wire.

## Session log (newest first)
### 2026-09-13 — Tachometer audit and RPM-hold reliability fixes, 1.5.6
- Added 14 hardware-free regression scenarios using the actual controller and tachometer decoder.
  The original controller passed 7/14; the corrected controller passes 14/14. Reproduced late writes
  after Stop, a cancelled startup kick, stale best-duty history after retargeting with dither off,
  false Stable after feedback loss, startup writes before checking connection, mutable running
  duty limits, and acceptance of invalid envelopes. All seven regressions are corrected.
- Bound each hold's read/write callbacks to its own channel; ignored superseded UI callbacks;
  preserved local tach assignment while remote snapshots update the screen. Hold feedback reads
  the external tach directly, preserving the existing fresh-Commander fallback. Fan mode/assignment
  changes stop the prior hold. Startup read/config errors now produce an operator-visible refusal.
- Preserved the 4-second settling delay, default +/-20 RPM tolerance, startup kick, dithering
  strategy, pinned libraries and AssemblyVersion 1.1.0.0. Configuration writes validate as a unit;
  a running loop owns its own copy. Local CI/pack MSBuild runs use one worker and no node reuse.
- Full local CI passed: 14/14 control/decoder tests, remote protocol integration, CLI parse,
  WPF layout (18 Help + 116 Main controls, no overlaps), and clean Release installer packaging.
  Only the four existing HidSharp obsolete warnings. This repository has no Actions workflows;
  the Desktop CI handover was absent and not found in Recycle Bin. No runner changes were made.
- **Live bench testing was on existing 1.5.5**, Sound-PC / DESKTOP-OU4447V, Fan #3 in 4-pin mode,
  with the owner confirming the optical tachometer was aimed and ready. API-driven results:
  1000 RPM -> 995-999 RPM at 25%; descending 800 -> 791 RPM at 20%; back to 1000 -> 995 at 25%;
  reconnect/restart 950 -> 954 at 24%. Starting from rest overshot before converging; do not claim
  a monotonic startup. Disconnecting the tach left Commander RPM at zero, proving these runs used
  external feedback; the loop faulted after eight invalid samples while preserving 25% duty.
  It incorrectly displayed Stable during those missing samples (fixed in 1.5.6, offline verified).
- Retained before/config/timeline/after evidence in
  `artifacts/evidence/tachometer-2026-09-13/bench-1.5.5.json` (no credentials). Restored all six
  modes/setpoints, connected tach assigned to Fan #3, adjust enabled, original target/config and
  stopped hold / Fan #3 0% duty. **Sync remains unchecked**: it was disabled through TeamViewer
  before the owner requested background-only API control. No further screen interaction followed.
- Built unsigned `artifacts/pCUE_1.5.6_setup.exe`, SHA-256
  `59F0CDED2B54E313F5B10A00657767A854C699D057A348B1061C3BFFD0450CD8`, and portable ZIP,
  SHA-256 `A7EAEBBA5F1F27EE10969C6E8E9A1FFE71D97731FFB3AA61E51AF71C9B580655`.
  Portable payload hashes match the clean Release stage. Removed only this audit's baseline,
  new test build output and release stage. Retained installer/ZIP and the cited bench evidence.
- Published through [pCUE PR #7](https://github.com/crmaris/pCUE/pull/7), merge
  `21c580ef79c493e97af570d31449a34613274632`; the remote default branch contains implementation
  `6cd713493ad4d70f8e00cec486d53eab35e13d38`. Release
  https://github.com/crmaris/pCUE/releases/tag/v1.5.6 targets that merge.
  [Updater PR #5](https://github.com/crmaris/powenetics-updates/pull/5), merge
  `0ae244e2a07e0d6618d3012d87128f190e693957`, updates only apps.pcue version/URL/hash.
  Verified the anonymous public manifest and re-downloaded installer against the exact SHA-256.
  Compact release proof: `artifacts/evidence/tachometer-2026-09-13/release-verification.json`.
  Publication scratch and the verification download were removed after recording that proof.
- **1.5.6 installed by the owner and verified through the Sound-PC API in this session.** Repeated
  the attended Fan #3 tests on the updated build: 1000 -> **995 RPM at 25%**, descending 800 ->
  **791-792 at 20%**, returning to 1000 -> **995 at 25%**, reconnect/restart 950 -> **954-955 at
  24%**. All are within the default +/-20 RPM tolerance. Manual 24% after Stop stayed applied;
  tachometer loss immediately reported Correcting/no signal, then Fault after eight bad samples,
  preserving 24%. Reconnection restored control. Removing the assignment stopped the hold while
  leaving duty unchanged. An invalid minDuty=120 request returned HTTP 400 without changing the
  running target or limits. These targeted hardware acceptance checks passed on **1.5.6**.
- **Remaining limitation: the startup kick overshoots from rest.** The recorded peak was 1759 RPM
  on the initial 1000-RPM run, before it converged to 995. The kick/settling strategy was retained;
  do not claim monotonic startup or exact instantaneous target matching. Older 3-pin rejection,
  power-readback-across-restart and other historical bench checks are separate from this acceptance.
- Updated-build evidence: `artifacts/evidence/tachometer-2026-09-13/bench-1.5.6.json`. Final API
  state verified: 1.5.6, hold Stopped, all six original modes and zero setpoints, Fan #3 0%/0 RPM,
  tach connected at 0 RPM assigned to Fan #3, tacho adjustment enabled, target 950/start duty 23.
  Sync remains off. The owner's PC was not controlled during API testing or installation.

### 2026-08-28 — In-app remote pCUE shipped as 1.5.5
- Added the Target strip and the embedded `PcueRemoteClient`: a local pCUE can now select Remote,
  discover/enter another pCUE, connect with a memory-only token, receive live CPU/fan/tach/hold
  readings in the normal controls, and drive the full existing interface. No browser, PowerShell,
  or companion GUI is involved. The client reconnects automatically and rejects old protocol
  versions cleanly.
- Promoted `/status` to the typed protocol-v2 contract and added atomic `/fans/apply`, remote UI
  settings, and `/system/kill-icue`. Discovery advertises the protocol version. The CLI gained
  matching commands.
- Target switching stops the local API to prevent proxy chains but preserves the local Commander,
  tachometer, fan polling, hold and UI choices; only local CPU polling pauses while remote readings
  own the screen, then resumes if it was running.
- Added the net48 loopback integration project and made it a local-CI gate. Verified: wrong-token
  rejection, status/SSE, every new route, server loss/restart/reconnect, protocol-v1 rejection,
  CLI parse, and WPF layout (**18 Help controls + 116 Main controls, zero overlaps**). The full
  pipeline passed with only the four pre-existing HidSharp obsolete warnings.
- Built the required unsigned **1.5.5** artifacts from a clean Release stage: installer
  `pCUE_1.5.5_setup.exe` (2,616,944 bytes), SHA-256
  `525392D64FF54DDC1A22D49C91646FE08CB49E81BFC8A6E3BA764BFC62A38B05`; portable zip 652,501
  bytes, SHA-256 `6A74D9D382A4E36897205DF5E8861B3E57760ED11C5EDD8A78E8089602D8A2A2`.
- Implementation commit `63bc3fc` merged through **pCUE PR #5** as `fc295d3`; release
  https://github.com/crmaris/pCUE/releases/tag/v1.5.5 targets that merge. GitHub's server-side
  digests match both local artifacts, and an anonymous 2,616,944-byte installer download re-hashed
  to the exact manifest digest above.
- **powenetics-updates PR #4** published `apps.pcue` 1.5.5 through merge `b2c00f2`; the public raw
  manifest was fetched with a cache-busting query and verified to contain the 1.5.5 asset URL and
  exact installer SHA-256. Both pCUE PCs must update to 1.5.5+ before GUI-to-GUI control works.
- Hardware check before implementation: on the remote Sound-PC, Fan #2 showed 0 RPM and did not
  start at 100% in either 3-pin/DC or 4-pin/PWM mode. Its original 3-pin, 40%, Sync state was
  restored. With the connector confirmed seated by the owner, that result points outside the
  percentage/mode UI path (fan, power/contact, channel, or wiring still needs physical isolation).
  The bench still ran 1.5.4, so cross-PC GUI validation requires updating both ends to 1.5.5.

### 2026-08-25 — The status-byte check was reading the report id, so it never fired
Verifying the 1.5.3 work found that **enforcing the status byte was inert**. `LogExchange` read
`_in[0]`, which is the HID **report id** — always `0x00`, and `PROTOCOL_RESPONSE_OK` is `0x00`, so
`ok` was unconditionally true. Consequences, all of them silent: `WriteFan*` always returned true,
"Rejected by device" was unreachable in the UI, `/fan/*` never returned a refusal to a remote
caller, the hold loop never faulted on a rejected duty write, and `_lastCommandedDuty` was updated
even when the device refused the write.

**Provenance matters: this was NOT introduced by the 1.5.3 work.** `b3fa5cf` (the remote API +
Release-safe log) first read `inbuf[0]`; `b043192` inherited it and made it load-bearing, which is
what finally exposed it. The original code never checked a status byte at all.

**The payload starts at `_in[1]`, established three independent ways** — see the hardware-limits
section above for the standing rule. Briefly: HidSharp carries the report id in byte 0 of both
directions (hence `_out[1] = command`); liquidctl reads status at `res[0]` and data at `res[1..]`
from a buffer with no report id, and every pCUE index is exactly one higher; and `ReadFanPower`'s
`_in[2]` was verified against ground truth on the bench (fan left at 33%, read back 33% after a
restart).

**Deliberately defensive:** only an explicit `0x01` counts as a refusal. Any other unexpected value
is logged loudly (`[UNEXPECTED STATUS 0x..]`) and treated as OK, so if the framing is ever not what
is assumed the app degrades to the old behaviour instead of reporting every healthy write as
rejected — which would be far worse than missing a rejection.

**Shipped as 1.5.4** — release `v1.5.4` on crmaris/pCUE, manifest `apps.pcue` bumped to 1.5.4 /
sha256 `352BD4…5068`. The published asset was downloaded anonymously and re-hashed against the
manifest before this was called done.

**BENCH-UNTESTED** (bench powered off). The check already on the owed list now discriminates:
commanding an RPM on a 3-pin channel should log `[DEVICE REJECTED 0x01]` where it previously always
logged `[OK]`. That one test confirms or refutes the whole fix. If the framing were somehow still
wrong the defensive path logs `[UNEXPECTED STATUS 0x..]` and treats it as OK, so the worst case is
the old behaviour rather than every healthy write reported as rejected.

### 2026-08-25 — Shipped as 1.5.3: PR #3 merged, release published, manifest updated
The whole 2026-08-25 body of work (extraction, status byte, dithering, stats, hygiene, plus the
six codex-review fixes) was committed as one change (`b043192`, +918/−2628), merged via
**PR #3** into master (`87ae43e`), and published:

- **Release**: https://github.com/crmaris/pCUE/releases/tag/v1.5.3 — title "pCUE 1.5.3", assets
  `pCUE_1.5.3_setup.exe` (2604656 B) and `pCUE_1.5.3_portable.zip`. GitHub's server-side asset
  digest for the setup exe matches the manifest sha256 (`5B39BF…CE1C`); both assets answer
  HEAD 200 anonymously.
- **Updater manifest**: crmaris/powenetics-updates `components.json` → apps.pcue bumped to
  version 1.5.3 / v1.5.3 asset url / new sha256 (commit `10dd190`). Verified via the contents API;
  note `raw.githubusercontent.com` served the stale 1.5.x entry for some minutes after the PUT
  (normal CDN lag — the updater harmlessly sees "current" until it refreshes).
- Artifacts were built from the exact merged tree by `build/pack-release.ps1` (full local CI green
  immediately before). Installer remains UNSIGNED.
- **Bench checklist unchanged and still owed**: descending convergence AND live retarget with
  dither ON; RPM target on a 3-pin channel must show rejection; hold across an app restart (retry
  Warn line); `/status` after Stop reports the last ACCEPTED duty with `dutySource: "tracked"`
  (it is only `null`/`unknown` before this session has commanded any duty on the hold channel).

### 2026-08-25 (later) — Codex cross-review, six fixes, repack as 1.5.3
A read-only `codex exec` review (`gpt-5.6-sol`, xhigh) over the uncommitted diff + new
`CommanderProDevice.cs` found no CRITICALs and 2 MAJOR / 2 MINOR / 2 NIT — all verified against
source and all real; every one fixed:

- **MAJOR dither never alternated properly**: the dither leg wrote the hardware via `ApplyDuty(leg)`
  but left the loop-local `duty` stale, so when the error sign flipped back to a leg that "matched"
  the stale value, the required write was SKIPPED while the fan sat on the other leg. Local state
  now moves together with the hardware.
- **MAJOR retarget trapped in an obsolete bracket**: dither only exited at >tolerance*3, so a live
  retarget (or drift) landing ~1-3x tolerance away kept reporting Stable around the OLD duties
  forever. Fixed two ways: any target change drops the bracket immediately (loop detects
  `GetTarget()` change), and sustained off-band windows (>=4 consecutive outside tolerance) also
  exit to normal stepping. Instant exit at >3x tolerance remains.
- **MINOR honest fault snapshots**: duty is now applied FIRST (`_setDuty` throws on device
  rejection); `CurrentDuty`, the local `duty` and the "duty left at N%" fault log/snapshot are
  updated only after a SUCCESSFUL write. Same ordering fix in the stall back-off path.
- **MINOR not-connected mislabelled as rejected**: Set Speed pre-checks
  `Corsair_Commander_Connected`; the wrappers' `false` now unambiguously means "device refused".
- **NIT**: stale Solution Items block removed from pCUE.sln (GpuzShMem.dll,
  OpenHardwareMonitorLib.dll); trailing whitespace cleaned (`git diff --check` clean).

Codex confirmed clean: 0%-duty-is-a-real-write, control-array mappings, positive-sample stats,
accepted-write-only duty tracking, distinct connect outcomes, `_ioLock` serialization, pins,
constant-time token compare. Full CI re-run green; **repacked as 1.5.3** (superseded 1.5.2
artifacts deleted — they existed for minutes and were never published). The bench checklist below
now ALSO includes: descending convergence AND live retargeting with dither ON.

### 2026-08-25 — Device-class extraction, status-byte enforcement, sub-1% dithering, stats model, hygiene
Four tiers of work from a full-codebase review; **no new bench validation yet** (see the re-check
list at the end).

- **`CommanderProDevice` extracted** out of `MainWindow.xaml.cs` (protocol + `hidLock` equivalent +
  buffers + firmware read). Behavior preserved, including the two distinct Open-button outcomes
  ("Wrong device" vs "Device not found") via `CommanderProOpenException.DeviceFound`.
- **Status byte enforced.** All `WriteFan*` calls return false on `0x01`. Set Speed reports
  "Rejected by device: fan N" in the status line; `/fan/rpm`, `/fan/duty`, `/fan/mode` return the
  error to the remote caller; a rejected duty write during a hold faults the loop instead of
  steering blind. This kills the classic trap: an RPM target on a 3-pin channel used to look like
  success. `_lastCommandedDuty` is now only updated on ACCEPTED writes.
- **Sub-1% duty dithering** (`FanHoldConfig.DitherEnabled`, default ON; remote key `dither`,
  e.g. `pcue config dither 0`). At the resolution limit the loop alternates the bracket duties,
  each for the full settle wait; exits to normal stepping if |err| > tolerance*3. Dither legs log
  at Debug (`ApplyDuty(quiet:)`) so the Info ring is not flooded forever.
- **`hold.duty` honesty** in `/status`: null/`dutySource` when nothing commanded this session;
  "tracked" uses the device class's accepted-write record.
- **Suspicious 0% read-back retried once** at hold start (fan turning + no tracked duty + 0%
  reported) with a Warn line both ways, before degrading to the 40% kick.
- **Stats model**: `RunStatSet` computes Min/Max/Avg where values are produced (poll loop / CPU
  timer); the old per-500 ms TextBox re-parse (`Set_min_max`, ~200 lines, culture-sensitive) and
  the order-dependent `FindLogicalChildren` collection are gone. Control arrays are built
  explicitly from named fields; semantics preserved (>0 samples only, Min never regresses, shared
  ~27.8 h rollover, CPU AVG-in-Min-column under the checkbox).
- **Hygiene**: deleted dead `HardwareInfo.cs` / `MessageBoxEx.cs` / `ScreenCapture.cs`, unused
  members (`PerformClick`, `BaseDir`, `cultureUS`, GPU-Z sensor indices, `IsProcessOpen`,
  `Kill_Function`/`ForceKill`, unsafe `Command` struct → `AllowUnsafeBlocks` removed), legacy
  payloads in the project folder (`Core Temp.exe/.ini`, old `OpenHardwareMonitorLib.dll`, Core
  Temp's Changes/License/Tips txt), `pCUE_TemporaryKey.pfx`, and the stale `ModernUI.WPF` /
  `System.Management` package entries (+ the framework System.Management reference).
- **Hardening**: `AppLog` keeps its file writer open (AutoFlush, self-disables on I/O failure);
  token compare in `RemoteControlServer` is constant-time (`FixedTimeEquals`; net48 has no
  `CryptographicOperations`).
- Debug build clean (only the known HidDeviceLoader CS0612 baseline) and `Test-UiLayout` passes.
- **Bench re-checks owed before trusting the new paths:** (1) RPM target on a 3-pin channel must
  now show "Rejected by device"; (2) descending-target case with dithering ON (the reversal area
  was rewritten — CLAUDE.md's standing warning applies); (3) one hold across an app restart to
  see the retry path log; (4) `/status` `duty`/`dutySource` after Stop.

### 2026-08-21 — Full CLI (no app change, no release)
`tools/pcue-cli.ps1` rewritten to cover **every** endpoint. It previously reached about two thirds
and never exposed `/hold/config` at all — the 13 tunables of the hold loop — nor `/log/clear`,
`/log/level` or `/screenshot`. See the *Remote control* section above for the interface.

- **Exit codes are the point**, not decoration: `0`/`1`/`2`/`3` separate success, a refusal by the
  app, an unreachable app, and bad usage. A bench script needs that distinction; JSON on stdout
  does not give it to them.
- **Verified against a mock of the API, not against hardware** — the bench was powered off
  (`192.168.1.20` did not even ping). Formatted and `-Json` output, every error path, all four exit
  codes, the 401 refusal, the screenshot write, the `.cmd` shim and the legacy aliases were all
  exercised. **The CLI has still never driven a real Commander PRO**; the endpoints underneath it
  are unchanged and bench-proven, but its own paths through them are not.
- **A real bug surfaced only because of that testing:** PowerShell 7 populates `$_.ErrorDetails`
  even when a connection is *refused*, so a missing pCUE was reported as `pCUE: <message>` with
  exit 1 — blaming the app for something it never said, and collapsing exactly the
  unreachable-vs-refused distinction the exit codes exist for. The handler now keys off whether an
  HTTP response object exists at all.
- **No installer built and no release published**, deliberately: `pack-release.ps1` stages only the
  app binaries, so a tools-only change would ship an identical app under a bumped version. This is
  the one standing exception to the always-build rule — it does not apply when the app itself did
  not change.

### 2026-08-08 — Tachometer decode: phantom zero and culture-sensitive parse (inherited bugs)

Two defects found while working on the **Fan Control Application**, the app this driver was
**ported from** (`pCUE/Tachometer/HidTachometer.cs` ← `FanRpmControl` ← Faganas ATX12V). Both were
in the original and came across with the port; both are now fixed here.

1. **A frame that failed to decode published a fake `0 rpm`.** `realRpm` started at 0, a failed
   parse left it 0, and it was published anyway — so a garbled frame, a blank display or an "L"
   under-range marker was indistinguishable from a genuinely stopped fan. **In the Faganas apps
   that behaviour is correct and was deliberately left alone** (measurement app: "nothing
   measured" IS zero, and their DataCheck reads 0 as "designed zero-rpm mode or no tacho signal").
   **pCUE is not a measurement app.** This feeds the closed-loop RPM hold, where a phantom zero is
   a large fake error that drives the duty UP — and because the frame still refreshed
   `_latestRpmUtc` it *looked fresh*, so `StalenessMs` and the lost-signal path never fired.
   Now nothing is published on a failed decode and `ReadRpm()` goes stale, which the hold loop
   already knows how to handle.

2. **The parse used the current culture.** The segment table emits `.` as the display's decimal
   point; on a culture where `.` is the GROUP separator (de-DE, fr-FR, el-GR) `123.4` read as
   `1234`. Both parses are now `NumberStyles.Float` + `CultureInfo.InvariantCulture`. The bench is
   en-US (verified), so this was latent here.

A real all-zeros display still decodes and publishes as a genuine 0. Builds clean.

**Why this is lower-risk than "a control change that has not been on the bench" usually is.** The
null path it now feeds is not new — `FanRpmHoldController` already counts unreadable samples to
`MaxInvalidRpmSamples` and then deliberately splits two cases: sensor died → hold the duty (the fan
keeps cooling), versus we stalled the fan → back off to `lastGoodDuty`. That code's own comment
names the exact ambiguity this fix removes: *"a stopped fan reads 0, which looks exactly like a
dead tachometer."* Before, an unreadable frame WAS a 0 and could never reach that logic; now a
genuinely stopped fan still reads a real 0 (the display sends "000000", which decodes), and only
unreadable frames go down the lost-signal path the controller was written for. So the change routes
a case into existing designed handling rather than introducing new behaviour.

**Still worth one deliberate bench check**, because that path has not been exercised on hardware
since: start a hold, block the tachometer's optical beam, and confirm it reports lost signal and
holds duty instead of winding the duty up.

Reference implementation, extracted and unit-tested: `TachoFrameDecoder` in FanRpmControl.

### 2026-08-08 — v1.5.0: duty read-back closes the last "kick to 40%" case
The Commander PRO keeps its fan duty across a pCUE restart; `lastCommandedDuty[]` is per-session,
so the **first** hold of every session used to ignore a perfectly good running fan and kick it to
40%. `READ_FAN_POWER` (0x22) is now the fallback when pCUE has not commanded a duty itself.

- **The `inbuf[2]` offset was never actually a guess**, though it had never been called:
  `Commander_Pro_READ_FAN_Speed` — used by the poll loop and known to report correct RPM — parses
  `inbuf[2] << 8 | inbuf[3]`, so payload data starts at `inbuf[2]` and the power read uses the same
  convention. Verified anyway against ground truth (below).
- **Both sources are logged on every hold start, used or not**, so the device read-back can always
  be checked against what pCUE believes it commanded. Keep this — it is what made the verification
  below a measurement rather than an assumption.
- *Verified end to end:* fan left at **33% duty / 932 rpm**, pCUE updated (restart wipes the
  tracker), Commander re-opened without commanding any duty. First hold logged
  `pCUE tracked=none, Commander reports=33%` and started at 33%. Converged to 1000 rpm in **12.1 s**,
  monotonic 33→34→35, peak 990, no overshoot. A failed read returns 0 and degrades to the old kick.
- Also re-checked after the 1.4.8 revert: 350→400 on **1.4.9** settles in **16.6 s**, monotonic
  13→14→15, peak 411, no hunting. The revert is clean.

### 2026-08-08 — v1.4.8 tried to make the hold faster, oscillated, and was reverted (v1.4.9)
**Read this before trying to speed up the hold loop again — the obvious optimisation is a trap.**

Owner asked for faster convergence "without losing stabilization". 1.4.8 tried two things:
size each step from the fan's measured RPM-per-percent instead of a fixed coarse/fine pair, and
scale the settle wait to the step size (2500 ms for a 1% move instead of a flat 4000 ms).

**It made things much worse.** Same 350→400 RPM test, same fan, measured on the bench:

| Build | Time to Stable | Peak RPM | Behaviour |
|---|---|---|---|
| 1.4.3 | 33.2 s | 1063 | detour via the fixed 40% start |
| **1.4.6 / 1.4.9** | **12.1 s** | **391** | clean, monotonic |
| 1.4.8 | 59.5 s | 507 | **hunted**: duty 16→15→13→14→16→18→16→13→12→13→14→16→18 |

Two wrong assumptions, both pushing the same way:
- **"A small duty step settles almost instantly."** It does not, at low RPM. A fan turning at
  ~300–400 rpm has very little torque and takes **8–10 s** to reach a new steady speed. The log is
  unambiguous: after stepping to 16% duty the RPM read **383** at settle-end and kept climbing to
  423, then 437, over the following five seconds. The loop corrected against a value the fan had
  already left, then corrected the correction.
- **`rpm/duty` is not the incremental slope.** Seeding the step estimate from the operating point
  gave 24.5 rpm/%, but the slope actually measured across that move was **35.8 rpm/%**, so the step
  was oversized as well as under-settled.

**The tachometer's refresh rate was measured properly and is worth keeping:** polling a steady fan
at 250 ms, the meter emits a new value every **1873 ms median (1698 min / 2145 max)**. That is a
hard floor on any settle time — below it you re-read the previous value rather than a fresh one.
The measurement was right; the conclusion drawn from it was not, because the *fan* is slower than
the meter at low RPM.

**Conclusion: ~12 s for a two-step change is close to the floor**, which is roughly
(one meter refresh + the fan's mechanical settling) per step, plus the 3 s stabilization window.
Meaningful gains need a faster feedback source, not a cleverer loop. Do not re-attempt this
without first measuring the fan's settling time *at the RPM in question*.

**Trap discovered while reverting:** `git revert` of a commit that included the packed version bump
rolls `AssemblyFileVersion` **backwards** (here to 1.4.7, below the already-released 1.4.8). The
in-app updater compares versions, so the fix would never have been offered to anyone on 1.4.8.
After reverting a released commit, always check `AssemblyInfo.cs` and hand-set it above the highest
published version before packing.

### 2026-08-08 — v1.4.4/1.4.5/1.4.6: hold deadlock, battery warning, start-from-current-duty
All three shipped and **verified on the bench on 1.4.6**.

- **1.4.4 — the hold could strand a fan, and it happened to the owner.** `StartRpmHold` refused
  whenever `ReadHeldFanRpm()` was null, and a **stopped fan reads 0**, which that helper reports as
  "no reading". It returned **without writing any duty**, so the fan could not start, so the reading
  stayed 0, so every later Set Speed was refused too — self-latching, and the message blamed the
  tachometer, which was connected and fine. Typing a *higher* RPM did not help, which is the
  symptom to recognise. Now gated on `HasFreshRpmSource()` ("can this channel be measured at all")
  rather than "is it turning this instant".
  Second half, in the controller: driving the duty below the fan's start-up point stalls it, and the
  resulting zeros were reported as a lost tachometer signal with the duty left where it was, i.e.
  stopped. It now tracks `lastGoodDuty` and, on a run of bad samples, **restores it** and reports
  "target is below this fan's minimum speed".
  *Verified:* fan stopped dead, `/hold/start rpm=800` → accepted, kicked to 40%, Stable at 786 rpm
  in 30 s. On 1.4.3 the same call was refused outright and the fan stayed dead.
- **1.4.5 — low-battery warning made visible.** The `BATT LOW` label existed but was default-size
  text at the far right, and it followed the meter's **instantaneous** flag. That flag flickers (LOW
  at 14:18, clear minutes later on the same cell), so the label blinked on and off and the first
  real low battery in this app's life was only ever seen in the log. Now 16 pt bold yellow, and it
  **latches** until the meter disconnects — which is what changing the cell does. The modal warning
  is no longer re-armed when the flag merely goes clear, or one tired cell would pop it repeatedly.
  **Not verified on hardware** — the owner fitted a fresh cell before it could be tested.
- **1.4.6 — the hold no longer takes a detour through 40% duty.** `StartDuty` was a fixed 40%, so
  *every* hold began by slamming the fan there regardless of where it already was. The smaller the
  requested change, the more absurd the trip. Measured on 1.4.3, holding 400 RPM from 318 RPM/12%:
  duty forced to 40%, fan shot to **1063 rpm** (3× the target, wrong direction), then walked back
  down over **33.2 s** to settle at **14%** — half a minute to move the duty two points.
  Now opens at the duty pCUE last commanded on that channel (`lastCommandedDuty[]`), and skips the
  initial settle wait when starting from the current duty (nothing to settle, nothing stale).
  *Verified on 1.4.6:* same test → **Stable in 12.1 s, peak 391 rpm, no excursion.**
- **Known gap, not fixed:** `lastCommandedDuty` is per-session, so **the first hold after an app
  restart still falls back to the 40% kick** even on a spinning fan. `Commander_Pro_READ_FAN_Power`
  (0x22) exists and would close this, but **it has never been called** — it is dead code and the
  `inbuf[2]` offset is unverified. Validate it against a known duty before trusting it.
- **Correction to an earlier claim in this file:** 300 RPM was said to be below this fan's floor,
  extrapolated from `20% → 608 rpm`. The fan actually runs at ~318 rpm at 12%, so 300 is probably
  reachable and that inference was wrong. The deadlock was real regardless.

### 2026-08-08 — v1.4.3 RPM-hold fix validated on the bench (both directions)
- **The two 1.4.3 fixes in `FanRpmHoldController` are now confirmed on real hardware**, not just by
  reasoning. Bench updated 1.4.1 → 1.4.3 via the in-app auto-updater (which worked end to end: the
  remote API went dark for ~30 s while the installer replaced the running exe, then came back on
  1.4.3). See the *Both approach directions verified* table above for the numbers.
- **Fix 1 — stale initial reading.** Log shows `HOLD duty -> 40%` at 14:07:53.067 and the first
  sample at 14:07:57.191: a 4 s gap, and that first reading is 1323 (already falling), not the
  pre-hold 1410. Before the fix the loop read the *old* speed and drove the first correction the
  wrong way.
- **Fix 2 — false `Stable`.** During the descending run the duty reversed (40→35→36) while the error
  was +73/+74. That reversal pattern is what made 1.4.1 park and report `Stable` 189 rpm off target.
  On 1.4.3 the `nearEnough` gate (`|err| <= tolerance*3`) held it in `Ramping` until err = −6.
- **A trap for the next session:** after an update the app restarts with **nothing connected** —
  Commander closed, tachometer closed, no fan assigned, `hold.status = Idle`. Re-arm with
  `/commander/open`, `/tach/connect`, `/tach/assign?fan=N` before any hold test.
- **`hold.duty` in `/status` is the controller's last value, not the live duty.** With the hold
  stopped it reports whatever the previous run ended on, which does not track a manual
  `/fan/duty`. Cost ~5 minutes here (read 32% while the fan was really at ~50%/1366 rpm). Trust
  the rpm reading, or the `WRITE_FAN_POWER` line in the log, not this field.
- No code changed this session — validation only.

### 2026-08-08 — Installer + in-app updater, C# 12, tach review fixes
- **Release packaging added** (`build/`): `pack-release.ps1`, `installer/pCUE.iss`, `sign.ps1`.
  Produces a single `pCUE_<ver>_setup.exe` (~2.8 MB) + portable zip + `.sha256`. See the *Release
  packaging* section above for the rules (clean stage, sign-before-package, sign-before-hash).
- **In-app updater added** (`pCUE/Updates/AppUpdateService.cs` + bottom UI strip). Verified live
  against the real manifest: it fetches over HTTPS and reports "no entry for pCUE yet" until
  `apps.pcue` is published. See the *In-app updater* section for the security rules and the
  publish steps.
- **C# raised 7.3 → 12.0** (`<LangVersion>` in the csproj). Confirmed `/langversion:12.0` reaches
  csc and that C# 8/9 constructs compile on net48. Added framework refs `System.Net.Http` and
  `System.Web.Extensions` (the updater parses JSON with `JavaScriptSerializer`, so **no new NuGet
  package** and nothing extra to ship).
- **Fixed 3 defects confirmed by an adversarial review of the tachometer commit (fb8a7ff):**
  1. `Set_min_max`: the Min-column block sat **outside** the `> 0` guard, so a single 0 sample
     overwrote an established minimum and was then re-seeded from the next reading — permanently
     losing the real Min. Now gated on `current > 0`. (Latent before; the tach override's mixed
     real/zero stream is what made it bite: for a fan with no Commander tach wire the "fall back
     to Commander" value *is* a hard 0.)
  2. Tach panel showed a **stale RPM forever** when the tach was still enumerated but had stopped
     sending frames (auto power-off / blocked beam) — `ReadingChanged` only fires on a successful
     decode. The panel is now refreshed by `Update_Tach_Panel()` on the existing 500 ms UI timer
     via `ReadRpm()`, so panel and fan column share one definition of "fresh"; it shows
     "no signal" instead of lying. The `ReadingChanged` subscription was dropped.
  3. **Pre-existing:** `Fan6_Numeric` had no `ValueChanged` handler (fans 1–5 did), so typing in
     Fan #6's box never moved its slider. Handler added.
- **UI:** bottom-strip text was orange/lime on the bright green end of the gradient and unreadable;
  now white for normal state, yellow for attention (`UpdateInfoBrush`/`UpdateAlertBrush`).
  `Status_Label` (Commander) still uses the old lime/orange palette — it sits higher up on a darker
  background and was not reported as a problem.
- **Extended.Wpf.Toolkit — resolved.** It was referenced but completely unused (~2 MB of the
  staged build); it has since been removed from the csproj and packages.config (and the 2026-08-25
  sweep also dropped the never-referenced ModernUI.WPF package entry).

### 2026-08-08 — External bench tachometer support
- Added `pCUE/Tachometer/HidTachometer.cs`: USB-HID bench tachometer driver (**VID 0x1A86 /
  PID 0xE008**, CH340-class HID bridge), **ported from the `Fan Control Application`
  (FanRpmControl) `HidTachometer`**, which was itself adapted from Faganas ATX12V. HidSharp
  transport (reuses the existing 2.1.0 ref — no new package), blocking background read loop,
  auto-reconnect via `DeviceList.Changed`, verbatim 7-segment RPM decode + battery-low flag.
  Adapted to pCUE's C# 7.3 (no nullable annotations) and `Debug.WriteLine` logging.
- Purpose: a fan with **no usable tach wire to the Commander PRO** (e.g. bench-tested 3-pin/2-wire
  fans) still shows real RPM from the external handheld tachometer.
- Wiring in `MainWindow.xaml.cs`: `bench_tach` field + `tachAssignedChannel`; constructed in the
  ctor; disposed in `Window_Closed`. **One injection point** in `FanPollLoop` — for the assigned
  channel, override `rpms[ch]` with `bench_tach.ReadRpm()` **when fresh**, else keep the Commander
  value (user chose "fall back to Commander" on stale/lost). This flows into Current + Min/Max/Avg
  automatically. Note the override only runs while the Commander PRO is connected (the poll loop).
- UI (`MainWindow.xaml`): new **"Bench Tachometer"** GroupBox (Connect/Disconnect, Assign →
  None/Fan #1–6, live RPM readout, status line, BATT LOW flag). Window height grew 450→525 to fit.
  **Status: label + indicator moved to directly under the Sync checkbox** (were far-right).
- Both Debug + Release build clean (only pre-existing warnings). **Runtime RPM values not verified
  here** (no physical tach on the dev machine); the driver logs the first raw HID report + device
  inventory to Debug so the significant-byte offset (index 2 for HidSharp) can be confirmed on the
  real unit — if a reading is 0/wrong, that's the thing to check.
- Measurement only — fan *control* is unchanged (still Commander PRO PWM/RPM).
- File version bumped to 1.3.0.17 (Release). Prior work this session: replaced Core Temp with
  LibreHardwareMonitor (commit 36d8f71).

## Workspace hygiene (owner directive 2026-09-04)

A scheduled job in `E:\All projects\Workspace Maintenance` prunes, without asking, `bin/ obj/ .vs/
packages/ node_modules/ .venv/ __pycache__/` older than 7 days and agent scratch (`.codex-tmp/
*-temp*/ dotnet-temp*/ NuGetScratch/`) older than 7 days. It never deletes CI / validation output
under `artifacts\` — **that is this session's job**: before the handover update, delete the validation
checkouts, `local-ci` runs, `terra-*` / `*-temp*` folders, staging trees and test packages you created
and no longer need, plus anything there older than 14 days that this document does not cite by path.
Keep only what this document names as provenance, rollback or evidence, and the newest release package.
Scratch goes in `.codex-tmp\` (Codex) or the session scratchpad (Claude), never in `artifacts\`.
`Remove-Item` is blocked on these paths — use `[System.IO.Directory]::Delete($path, $true)`.
Full rules and the protected-path registry: `E:\All projects\Workspace Maintenance\CLAUDE.md`.
