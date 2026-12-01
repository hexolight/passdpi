<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="branding/logo/export/png/passdpi-horizontal-reversed.png">
    <img src="branding/logo/export/png/passdpi-horizontal.png" alt="PassDPI" width="360">
  </picture>
</p>

# PassDPI

**English** · [Türkçe](README.tr.md)

A lightweight Windows tool that gets around ISP **DPI-based site blocking** using
[GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI). Press **Run test** and PassDPI tests
GoodbyeDPI profiles on your connection, picks the one that works without breaking other sites, and
remembers it per network. After that, **Connect** starts the saved profile right away, without a test.

- One-time administrator approval at install; after that it never asks again.
- A small Windows service runs GoodbyeDPI in the background. When idle it uses ~0% CPU
  (event driven, no polling).
- A small window, no tray icon. Closing it exits the app completely.
- Per-network memory: switch Wi-Fi and the right profile is applied (and quickly verified) automatically.
- Turkish and English, dark and light theme.
- No telemetry. See [Network traffic](#network-traffic) for every connection it makes.

## How it works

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

> **SmartScreen / antivirus warning.** PassDPI is not code-signed, so Windows SmartScreen may
> say "Windows protected your PC". Click *More info → Run anyway*. Many antivirus products also flag
> GoodbyeDPI and WinDivert as "riskware" or "hacktool", because they intercept network packets.
> This is expected for this kind of tool. Build from source if you prefer.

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

## Build

Requirements: Windows 10/11 x64 and the .NET 8 SDK (newer SDKs work too).

```powershell
dotnet build PassDpi.sln -c Release
dotnet test tests/PassDpi.Tests -c Release
powershell -File build/publish.ps1   # → artifacts/PassDPI-<version>-win-x64.exe
```

The service is published as a trimmed, self-contained single file and embedded into the WPF app,
which is self-contained and single-file but not trimmed, because WPF doesn't support trimming. The
installer extracts the service to `C:\Program Files\PassDPI`.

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
| `PassDpi.App` | WPF UI (TR/EN, dark/light) |
| `tests/PassDpi.Tests` | Unit tests |

## License

PassDPI is MIT licensed (see `LICENSE`). GoodbyeDPI is Apache-2.0 and WinDivert is LGPLv3/GPLv2.
Both are downloaded at install time and are not part of this repository. See
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).

PassDPI is not affiliated with the GoodbyeDPI or WinDivert projects. Check the laws in your country
before using circumvention tools.
