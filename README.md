<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="branding/logo/export/png/passdpi-horizontal-reversed.png">
    <img src="branding/logo/export/png/passdpi-horizontal.png" alt="PassDPI" width="360">
  </picture>
</p>

# PassDPI

**English** · [Türkçe](README.tr.md)

A lightweight tool for **Windows, Linux and macOS** that gets around ISP **DPI-based site
blocking**. It uses a proven engine on each system:
[GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI) on Windows,
[zapret2](https://github.com/bol-van/zapret2) on Linux and [SpoofDPI](https://github.com/xvzc/SpoofDPI)
on macOS. Press **Run test** and PassDPI tests profiles on your connection, picks the one that works
without breaking other sites, and remembers it per network. After that, **Connect** starts the saved
profile right away, without a test.

- One-time administrator approval at install; after that it never asks again.
- A small background service (Windows service, systemd or launchd) runs the engine. When idle it uses
  ~0% CPU (event driven, no polling).
- A small window, no tray icon. Closing it exits the app completely.
- Per-network memory: switch Wi-Fi and the right profile is applied (and quickly verified) automatically.
- Turkish and English, dark and light theme.
- No telemetry. See [Network traffic](#network-traffic) for every connection it makes.

> **Legal:** PassDPI is not a VPN and does not hide who you are. You are responsible for using it
> lawfully where you live. Read the [legal disclaimer](DISCLAIMER.md) before use.

## How it works

Shown here for Windows. Linux and macOS work the same way with their own engine and service; see
[Linux](#linux) and [macOS](#macos) below.

```
PassDPI.exe (UI, standard user)  ──named pipe──►  PassDPI service (LocalSystem)
                                                     ├─ runs goodbyedpi.exe (+ WinDivert driver)
                                                     ├─ profile tester (HTTPS probes)
                                                     └─ network watcher (NetworkChange events)
```

**Automatic test.** First PassDPI measures your test sites with the engine off. If the control
sites fail, the problem is your Internet connection, not DPI. If everything already opens, nothing
is blocked. Otherwise it tries 10 base modes from **lightest to heaviest**: start GoodbyeDPI → poll
until it is ready → open HTTPS connections to all test sites in parallel, several times → stop.
The engine-off measurement is reused for 5 minutes.

- **Ranking:** a profile that breaks sites which work without the engine loses to one that doesn't.
  Then the share of blocked sites opened decides, then a clearly smaller slowdown.
- **Speed** priority (default, up to 30 s) stops at the first profile that opens every site and breaks
  none. If that profile looks more than 20% slower than the baseline, it tries up to two more.
  **Compatibility** priority (up to 60 s) tries every profile that fits in the time with more rounds,
  and prefers the steadier one. When time runs out, the best result so far is used.
- **DNS redirection** is added only if DNS poisoning is detected, by comparing normal DNS answers with
  DNS-over-HTTPS. Cloudflare is used if its plain DNS answers are clean, otherwise Yandex on port 1253
  (from GoodbyeDPI's own `2_any_country_dnsredir.cmd`). If the check can't decide and sites are still
  blocked, redirection is tried last.
- **The QUIC block (`-q`)** is added only if a site that opened and advertises HTTP/3 doesn't answer
  over QUIC while a control site does.

A site counts as open only if the TLS handshake succeeds with a certificate valid for that host and
the response starts arriving, so ISP block pages count as failures. If no profile helps, the engine
stays **off** and your connection is left exactly as it was.

**What the modes do** (from the GoodbyeDPI 0.2.3rc3 README and source). Every mode passes outgoing
port 80/443 packets with the ACK flag through user space, including the empty ACKs sent while
downloading. `--max-payload` only skips most large data packets. In test order:

| Modes | On top of that |
|---|---|
| Light (`--native-frag` / `--reverse-frag`) | Split the TLS ClientHello; no fake packets |
| `-4` | Also process all uploaded data (no `--max-payload`) |
| `-5`, `-6`, `-7`, `-8` | Send fake packets, which can break some sites |
| `-3`, `-2`, `-1` | Like `-4`, and shrink the TCP window, which slows connection setup |
| `-9` | `-8` plus the QUIC block; only used when the QUIC block is needed |

**Network memory.** Results are stored per network. On a known network the saved profile is applied
first and checked once, or twice if the first check fails. A full test runs only if both fail. The
network key is a salted SHA-256 of the Wi-Fi SSID, default gateway IP and gateway MAC. SSIDs are never
stored in plain text, and this data never leaves your PC.

**Automatic recovery.** An Internet outage isn't treated as a broken profile: the saved profile keeps
running and is checked again after 5 s, then less often (at most every minute). If the engine crashes
or can't start, PassDPI keeps retrying, at most once a minute. After an inconclusive test, the profile
that ran before it is started again. If every profile fails, the engine stays off and PassDPI tries
again after 1, 5 and 15 minutes, then every 30. Automatic retries never run the speed check, and no
retry timer runs while everything works.

### Network traffic

PassDPI connects only to:

- **your test sites**: during tests and when checking a saved profile (HTTPS, plus a QUIC packet if needed);
- **GitHub**: once, to download the engine;
- **Cloudflare DNS** (`1.1.1.1`) during a test: the *names of your test sites* are looked up over
  DNS-over-HTTPS and plain DNS, to detect DNS poisoning. If Cloudflare's DNS-over-HTTPS doesn't answer,
  **Google** (`8.8.8.8`) is asked instead;
- **`speed.cloudflare.com`** during a test: short downloads, at most 4 × 5 MB, to compare speed. If the
  server refuses (for example with HTTP 429), PassDPI makes no more downloads until the time it gives
  has passed.

When a DNS-redirecting profile is active, your DNS queries go to that DNS provider.

## Install

1. Download `PassDPI-<version>-win-x64.exe` from [Releases](../../releases). It is a single file;
   the service is embedded in it.
2. Run it and click **Install**. Windows asks for administrator approval once.
   - The installer copies PassDPI to `C:\Program Files\PassDPI`.
   - It downloads GoodbyeDPI `0.2.3rc3` from the official GitHub release and checks its SHA-256.
     Alternatively, choose **Install from an existing GoodbyeDPI folder** (only that exact version
     is accepted; it is copied into the protected folder).
   - It registers and starts the `PassDPI` service.
3. Press **Run test** once. From then on, **Connect** starts the saved profile without testing again.

Later you can open PassDPI from the Start menu.

### "Windows protected your PC" (SmartScreen)

PassDPI isn't signed with a paid code-signing certificate, and SmartScreen warns about new files that
few people have downloaded yet. The warning doesn't mean anything malicious was found. Each new release
starts with no download history, so the warning can come back after an update.

1. Check your download first (see [Verify your download](#verify-your-download)).
2. In the blue window, click **More info**. It shows the file name and *Publisher: Unknown publisher*.
3. Check that the file name is the one you downloaded from this repository's Releases page, then click
   **Run anyway**.

You don't need to turn SmartScreen or your antivirus off, and you shouldn't. Some antivirus products
flag GoodbyeDPI and WinDivert as "riskware" or "hacktool", because they intercept network packets; this
is expected for this kind of tool. If you'd rather not trust a downloaded build, build from source.

### Verify your download

Every release lists the SHA-256 of each file in `SHA256SUMS.txt` (and a `.sha256` file next to each
download). Compare it with your copy:

```powershell
Get-FileHash .\PassDPI-0.3.0-win-x64.exe -Algorithm SHA256
```

On Linux or macOS: `shasum -a 256 PassDPI-*` (or `sha256sum`).

Release files also carry a **build provenance attestation**: a public, signed record (Sigstore) that
GitHub Actions built that exact file from this repository's source at a given commit. With the
[GitHub CLI](https://cli.github.com) you can check it:

```powershell
gh attestation verify .\PassDPI-0.3.0-win-x64.exe -R hexolight/passdpi
```

It prints the workflow and commit the file came from, or fails if the file was changed or built
anywhere else.

### Linux

PassDPI on Linux uses [zapret2](https://github.com/bol-van/zapret2) (`nfqws2`) instead of
GoodbyeDPI. It needs systemd, nftables (the `nft` command) and polkit (`pkexec`); x86-64 and ARM64
are supported.

1. Download `PassDPI-<version>-linux-x64` (or `-linux-arm64`), make it executable and run it:
   `chmod +x PassDPI-*-linux-x64 && ./PassDPI-*-linux-x64`
2. Click **Install**. Your desktop asks for your password once (polkit).
   - PassDPI is copied to `/opt/passdpi` (owned by root).
   - zapret2 `1.0.8` is downloaded from the official GitHub release; the archive and each file taken
     from it (`nfqws2`, `zapret-lib.lua`, `zapret-antidpi.lua`) are checked against pinned SHA-256
     hashes. They go to `/opt/passdpi/engine`.
   - A `passdpi.service` systemd unit is registered and started, a menu entry is added, and a polkit
     rule lets **only you** start and stop that one service without a password.
3. Press **Run test** as on Windows.

While the engine runs, PassDPI adds its own nftables table, `inet passdpi`. It sends only the first
packets of each HTTP/HTTPS connection to nfqws2 and, for the DNS and QUIC add-ons, redirects DNS or
rejects QUIC. Stopping the engine deletes the table; no other firewall rule is touched. On a virtual
machine with NAT networking the bypass usually can't work; use bridged networking.

### macOS

PassDPI on macOS uses [SpoofDPI](https://github.com/xvzc/SpoofDPI) instead of GoodbyeDPI. It needs
macOS 12 or newer, on Apple silicon or Intel.

1. Download `PassDPI-<version>-macos-arm64.zip` (Apple silicon) or `-macos-x64.zip` (Intel), unzip it
   and move **PassDPI.app** to *Applications*.
2. The first time, macOS says the app is from an unidentified developer, because PassDPI isn't
   notarized by Apple (it is ad-hoc signed only, like the unsigned Windows build above). Right-click
   the app → **Open** → **Open**.
   On macOS 15 and newer: try to open it once, then *System Settings → Privacy & Security* →
   **Open Anyway**. You only do this once.
3. Click **Install**. macOS asks for your administrator password once.
   - The service is copied to `/Library/Application Support/PassDPI` (owned by root) and registered
     as the launchd daemon `com.hexolight.passdpi`.
   - SpoofDPI `1.8.1` for your Mac's processor is downloaded from the official GitHub release; the
     archive and the `spoofdpi` binary are checked against pinned SHA-256 hashes.
4. Press **Run test** as on Windows.

SpoofDPI is a local proxy on `127.0.0.1:28080`. While it runs it points the system's automatic proxy
setting (a PAC file) at itself and turns that setting off again when it stops. If it ever stops
without doing so, PassDPI turns off that one setting itself; proxy settings that point anywhere else
are never touched. Because it works through the proxy setting, apps that use the system proxy, such as
browsers, are covered; apps that ignore it are not. There is no QUIC add-on on macOS: proxied
connections are always TCP.

When **Start at boot** is off, opening the app starts the service after asking for the administrator
password. To remove PassDPI, use **Uninstall** in the app first, then delete PassDPI.app.

### Settings

- **Start with Windows.** Switches the service between Automatic and Manual start. When it is
  Manual, opening the app starts the service without asking for admin rights. Only the installing
  user is allowed to start it.
- **Test priority.** Speed or Compatibility; see *Automatic test* above. Used from the next test on.
- **Manual mode.** Pin any built-in profile on the *Profiles* tab, or go back to automatic.
- **Custom arguments.** Optional. Only flags documented in the GoodbyeDPI README are accepted, with
  validated values. Flags that take file paths (such as `--blacklist`) are rejected.
- **Test sites.** Editable. Keep at least one *Control* site that is not blocked.
- **Uninstall.** Removes the service, the engine files, settings and network memory.

## Security model

The service runs as LocalSystem, so it is designed to give a standard user nothing to work with:

- Binaries live in `C:\Program Files\PassDPI`, which only Administrators and SYSTEM can write to.
  Data lives in `C:\ProgramData\PassDPI`, which has a protected ACL with no user access. The
  service repairs these ACLs if they are loosened.
- The engine files are SHA-256 verified against pinned hashes at install time **and before every
  start**.
- The control pipe's DACL allows only the installing user (and SYSTEM). Network logons are denied.
  The UI checks that the pipe server is really the PassDPI service process. Requests are a fixed
  command set (`StartTest`, `Apply`, `Stop`, `SetAutoStart`, `SetTestSites`, `SetCustomArgs`,
  `Uninstall`, …). The service never accepts file paths or command lines, and messages are capped
  at 64 KB.
- GoodbyeDPI runs in a Windows job object. If the service dies, the engine dies with it and normal
  networking is restored.
- PassDPI never touches Defender, firewall rules, system DNS settings or any other system setting.

On Linux the same rules apply with Linux mechanisms:

- The service runs as root under systemd. `/opt/passdpi` and `/var/lib/passdpi` belong to root and
  can't be written by anyone else (data is `0700`); the engine refuses to start if any folder on the
  path to its files is writable by a non-root user.
- The control channel is a Unix socket in `/run/passdpi`, which only root can write. The service
  reads each client's identity from the kernel (`SO_PEERCRED`) and accepts only the installing user
  and root. The app checks the other end is root and is the `passdpi.service` main process.
- nfqws2 drops its root rights after start-up (its own sandbox). Custom arguments accept only
  profile filters and `--lua-desync` calls to zapret-antidpi.lua functions; anything that reads a file
  (`@file`, `--hostlist=`), runs Lua (`--lua-init`, `luaexec`) or changes how nfqws2 runs is rejected.
- Firewall changes are limited to PassDPI's own `inet passdpi` nftables table.

On macOS:

- The service runs as root under launchd. `/Library/Application Support/PassDPI` belongs to root and
  can't be written by anyone else (data is `0700`); the engine refuses to start if any folder on the
  path to its files is writable by a non-root user.
- The control channel is a Unix socket in `/Library/Application Support/PassDPI/run`, a root-only
  folder (not `/var/run`, which is group-writable on macOS). The service reads each client's identity
  from the kernel (`LOCAL_PEERCRED`) and accepts only the installing user and root; the app checks the
  other end is root and the launchd job's process.
- Administrator rights are asked through macOS's own password dialog (`osascript … with
  administrator privileges`). Every argument is quoted by AppleScript, and the elevated process gets
  root's own `HOME`, so it never loads anything from the user's folders.
- SpoofDPI is started with `--clean` (no config file is read) and listens only on `127.0.0.1`. Custom
  arguments accept only its `--desync-…`, `--dns-…`, `--tcp-timeout` and `--ipv6` options; anything
  that changes where it listens, what it configures or which file it reads is rejected.
- The only system setting PassDPI changes is the automatic proxy URL described above, and only while
  the engine runs.

## Build

Requirements: Windows 10/11 x64 and the .NET 8 SDK (newer SDKs work too).

```powershell
dotnet build PassDpi.sln -c Release
dotnet test tests/PassDpi.Tests -c Release
powershell -File build/publish.ps1   # → artifacts/PassDPI-<version>-win-x64.exe
powershell -File build/publish.ps1 -Runtime osx-arm64   # → PassDPI-<version>-macos-arm64.zip (sign on a Mac)
```

The service and the Avalonia app are both published as trimmed, self-contained single files, and
the service is embedded into the app. The installer extracts the service to
`C:\Program Files\PassDPI`.

Developer mode: `PassDpi.Service.exe --console` runs the service in the foreground. It needs an
elevated prompt and an install folder at `C:\Program Files\PassDPI`.

### Project layout

| Project | Role |
|---|---|
| `PassDpi.Core` | Paths, pipe protocol, SCM/ACL helpers, validation, uninstall steps |
| `PassDpi.Engine` | Pinned GoodbyeDPI manifest, download/verify, profiles, flag whitelist, process runner |
| `PassDpi.Probe` | HTTPS probing and the automatic profile tester |
| `PassDpi.Settings` | Settings store, per-network memory, network fingerprint |
| `PassDpi.Service` | Windows service: controller, pipe server, network watcher, log |
| `PassDpi.Setup` | Elevated install/uninstall (run once by the UI with UAC) |
| `PassDpi.App` | Avalonia UI (TR/EN, dark/light) |
| `tests/PassDpi.Tests` | Unit tests |

## License

PassDPI is MIT licensed (see `LICENSE`). GoodbyeDPI is Apache-2.0 and WinDivert is LGPLv3/GPLv2.
Both are downloaded at install time and are not part of this repository. See
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).

PassDPI is not affiliated with the GoodbyeDPI, WinDivert, zapret2 or SpoofDPI projects. Check the
laws in your country before using circumvention tools; see the [legal disclaimer](DISCLAIMER.md).
