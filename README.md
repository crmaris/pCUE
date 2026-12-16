# pCUE

A small, fast fan controller for the **Corsair Commander PRO**. Far less than iCUE does, but easier
to drive and a fraction of the size.

- Per-fan speed: power **%** or a fixed **RPM**
- Fan mode per channel: Auto / 3-pin (DC) / 4-pin (PWM) / Disconnect
- Live CPU temperature, clock and load (via LibreHardwareMonitor)
- Min / Max / Average per fan and for the CPU
- Closed-loop **RPM hold** using an external bench tachometer
- In-app updates, an optional HTTP remote-control API, and full in-app control of another pCUE PC

Requires Windows and .NET Framework 4.8 (shipped with Windows 10 1903+ and Windows 11). pCUE runs
elevated, because reading CPU sensors needs it.

## Install

Download `pCUE_<version>_setup.exe` from [Releases](https://github.com/crmaris/pCUE/releases), or
take the portable `.zip` and unzip it. The installer is not code-signed, so SmartScreen will warn on
first run; SHA-256 checksums are published with every release.

## The bench tachometer

Some fans cannot be speed-regulated by the Commander PRO at all, because their **speed-sense wire
never reaches it** — the Commander reads 0 RPM for the channel, so its own fixed-RPM mode has no
feedback to close the loop on. (Separately, the Commander only regulates by RPM on **4-pin/PWM**
channels; on a 3-pin/DC channel it offers a fixed percentage only.)

pCUE works around this by closing the loop itself, using an **external tachometer** as the missing
sensor: it trims the fan's power up or down until the meter reads the RPM you asked for. Two meters
are supported; pick one with **Source** in the tachometer panel.

### Optical tachometer (RPM Logger)

The lab's own optical tachometer: a Seeed XIAO RP2350 board with a reflective sensor that reads a
mark on the fan hub, running the **RPM Logger** firmware 1.3.x (repository `crmaris/RPM-Logger`,
whose README is the protocol specification). It appears as a USB serial port, VID `0x2886`.

- pCUE opens **only** ports whose USB identity is one of the XIAO RP2350 IDs, never any other COM
  port, so lab instruments on the same PC are never written to. It always uses 115200 baud.
- A board must answer `ID?` with its identity before anything it sends is trusted. An unflashed
  board on the same IDs is refused with a message saying to flash the firmware.
- **pCUE never changes the board's settings.** It sends only the `ID?` and `CFG?` queries; station,
  marks per revolution (`PPR`), edge and rate are set with the board's own tools, because they are
  stored in its flash and other lab applications share the board.
- The line beside **Source** shows the board's id, port, `PPR`, firmware and live status. **Check
  the `PPR`:** a wrong value scales every reading. "station not set" means the board's station
  number was never set, which is also what a board that lost its settings reports.
- Only `OK` (a measured speed) and `STOP` (a proven stop) carry a reading, and a missing reading is
  never shown as 0 or replaced by an older one. `WAIT` (a fan spinning up), `LATE` (a fan slowing
  down), `NOSIG`, `NOISY` and `IRREG` all show as no signal. An acoustic acquisition tolerates a
  `WAIT`/`LATE` gap of up to 6 s while it approaches a point or waits for a stop, earning no
  stability for it, and never during a capture.
- A stopped fan reads `NOSIG` until the board has seen it stop. With the default `EDGE F` (white
  mark on a dark hub), run the fan and let it coast to a standstill with the mark away from the
  sensor: after 3 s of bare hub the board reports `STOP`. With `EDGE R` it can never confirm a stop.
- With several boards attached, pCUE uses the one with PMBus off (the others are reading server
  PSUs for the Faganas apps), and refuses if any board is busy or does not answer, since that one
  could be the optical board. After an unplug it shows **Reconnecting** and waits for the same board
  by its id; **Disconnect** gives up on it.
- Windows only for now; the Linux build supports the handheld meter.

The optical reading has **not yet been validated against a reference instrument**: compare it with
the handheld meter before relying on it.

### Handheld meter (UT372, USB-HID)

**The meter is a USB-HID digital tachometer that enumerates as VID `0x1A86` / PID `0xE008`** — a
CH340-class HID bridge. pCUE reads its display data directly (the same 7-segment frame format the
meter drives its own LCD with) and decodes RPM plus the low-battery flag. This is the same meter and
the same decoding used by the Cybenetics lab's Faganas test software, so any unit that presents that
VID/PID and frame format should work.

If your meter enumerates with a different VID/PID it will not be detected. Turn on **Debug log**
(bottom row) and the log lists every HID device it saw, plus the first raw report from the meter,
which is enough to adapt the decoder.

> The tachometer is only needed for the closed-loop RPM hold. Everything else — percentages, fan
> modes, monitoring — works without it.

## Remote control (optional)

Use the new **Target** strip to work on another PC without leaving pCUE:

1. On the bench PC, tick **Allow remote**, choose a token, and leave pCUE running.
2. On your control PC, choose **Remote pCUE**, enter the bench name/IP and the same token, then
   press **Connect**. **Find** can locate a pCUE instance on the LAN.
3. The normal pCUE interface now shows the remote CPU, fans, tachometer and hold state. Its existing
   buttons, fan modes, sliders and settings operate the remote PC. Switch Target back to **This PC**
   to restore the local state.

The connection uses a live status stream and reconnects automatically after a brief network loss.
The client remembers the host and port, but deliberately keeps its token in memory only.

Tick **Allow remote** to expose the local pCUE API for another pCUE, scripting, or an unattended
bench.

- With the **Token** box empty, pCUE listens on `127.0.0.1` only.
- Entering a token is what allows access from other machines, and every such request must present
  it. There is deliberately no way to expose fan control on the network unauthenticated.
- The server token is sealed with Windows DPAPI (current user) before it is saved, so a copied
  config file cannot be reused on another account or machine.

`GET /` lists the endpoints at runtime.

### The CLI

`tools/pcue-cli.ps1` drives every one of those endpoints, so anything you can do by clicking you
can do from a script. `tools/pcue.cmd` is a shim if you would rather type `pcue` — put `tools/` on
your PATH.

```powershell
pcue status                      # fans, tachometer, hold, CPU
pcue watch                       # the same, refreshing
pcue duty 2 45                   # fan 2 to 45% power   (duty all 30 does every fan)
pcue mode 2 4pin                 # auto | 3pin | 4pin | disconnect
pcue hold 2 1200                 # closed-loop hold at 1200 RPM
pcue tach source optical         # use the RPM Logger optical tachometer (ut372 = handheld meter)
pcue config tolerance 15         # tune the hold loop live
pcue log 200                     # recent diagnostics
pcue shot main ui.png            # PNG of the running UI
pcue commands                    # every command, with examples
```

Point it at another machine with `-Server`, or set it once:

```powershell
$env:PCUE_SERVER = '192.168.1.20'
$env:PCUE_TOKEN  = 'the-token-you-typed-in-the-app'
```

The CLI token is read from the environment and **never written to disk**, matching the in-app
remote client. With no `-Server` and no `PCUE_SERVER`, the CLI tries localhost and then asks the
LAN who is listening — `pcue discover` on its own lists what it finds.

Add `-Json` to any command for raw output. Exit codes are meaningful, so a bench script can tell
the cases apart: `0` success, `1` pCUE refused the request, `2` no pCUE reachable, `3` bad usage.

## Auto-start, updates, safety nets

- **Auto Start** registers a Windows logon scheduled task (highest privileges), so pCUE starts
  elevated without a UAC prompt on every logon.
- **Automatic updates** check every 30 minutes and install verified packages silently when cooling is idle.
  Controllers must be disconnected, RPM hold/acquisition stopped and saved recovery restored.
  Registered installations restart after updating; Windows development/portable copies remain open.
  The Automatic checkbox disables periodic updates. A configured signer thumbprint additionally requires a
  valid embedded Authenticode signature trusted by Windows and the verified signer's exact
  certificate. Signature verification uses the local Windows trust cache. With an empty pin,
  unsigned releases remain protected by HTTPS and the manifest checksum only.
- **Debug log** mirrors diagnostics to `%LOCALAPPDATA%\pCUE\logs` (rotates at 2 MB, one backup kept).
- A watchdog revokes an active acquisition lease if the UI thread ever stalls, parking fan output
  at zero instead of leaving driven hardware unsupervised.
- With **Auto connect** on, pCUE also retries the Commander open when a USB device is
  plugged in while the app runs.

## Bench validation

`tools/bench-validate.ps1` drives the A/B/D hardware checks over the remote API (3-pin refusal,
dither descend + live retarget, post-Stop `/status` honesty) and prints C as a manual step:

```powershell
pwsh tools\bench-validate.ps1 -Server 192.168.1.20 -Token <secret>
pwsh tools\bench-validate.ps1 -Server 127.0.0.1 -DryRun   # offline: validate + plan only
```

## Linux

The native Linux desktop is supplied as an Ubuntu/Debian `.deb` installer and a
self-contained portable archive. See [LINUX.md](LINUX.md) for installation,
automatic updates, USB permissions, supported features and commissioning limits.

## Building

```powershell
MSBuild pCUE\pCUE.csproj /p:Configuration=Debug
pwsh scripts\Invoke-LocalCI.ps1          # build + tests + remote integration + UI layout + packaging
pwsh scripts\Invoke-LocalCI.ps1 -NoPack  # same without the Release pack (which bumps the file version)
pwsh build\pack-release.ps1              # installer + portable zip into artifacts\
```

Hard constraints (see AGENTS.md / CLAUDE.md): HidSharp pinned at 2.1.0 and
LibreHardwareMonitorLib at 0.9.4 (upgrading either breaks the Commander PRO HID session);
AssemblyVersion stays 1.1.0.0 while AssemblyFileVersion auto-bumps on Release builds.
The remote API speaks protocol v2; the acquisition extension (`/acquisition/*`) requires an
`X-pCUE-Token` header. The updater reads `apps.pcue` from the shared
`crmaris/powenetics-updates` manifest over HTTPS with sha256 integrity (not authenticity).

For `POST /acquisition/confirm-ambient`, omitting `basis` retains the attended physical-off
confirmation (`operator`). An explicitly approved PWM setup can instead send
`"basis":"stopped-pwm-energized"` with `operatorName` and `reason`. This requires a fresh Commander
zero-duty readback and at least three distinct fresh zero-RPM readings spanning the configured
stability time. It marks the fan stopped for ambient collection; the electrical `outputOn` state
remains `null` (unknown) and `confirmedOutputOff` remains false. Status for an active PWM lease
advertises `capabilities.stoppedPwmAmbient=true` so clients can recognize the supported contract.
Start/retarget/output-off clears the confirmation.

For a leased four-pin PWM channel, `POST /acquisition/target` with a whole-number `rpm`
uses the Commander PRO fixed-RPM command directly. The DUT limits must allow up to 100%
PWM duty because the Commander's own controller chooses duty; the requested RPM must be
at most the DUT `maximumRpm` and 65535. Status advertises
`capabilities.hardwareFixedRpm=true` and reports `actuator.controlMode="hardware-rpm"`,
`unit="rpm"`, and the commanded RPM during approach, stability and frozen capture.
Fresh internal RPM readings still determine whether the target has settled and remains
within tolerance. Explicit `setpoint` retains percent control; three-pin `rpm` retains
the external-tachometer-guided percent loop. Output-off and release command verified
zero percent and return `controlMode="percent"`, with electrical `outputOn=null`.

## Credits

Commander PRO protocol details come from the open-source reverse-engineering work in
[OpenCorsairLink](https://github.com/audiohacked/OpenCorsairLink) and
[liquidctl](https://github.com/liquidctl/liquidctl). CPU sensors via
[LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), USB HID via
[HidSharp](https://www.zer7.com/software/hidsharp).

The installer is unsigned unless the release notes say otherwise; SHA-256 checksums are
published with every release.

Use at your own risk: this drives real hardware.
