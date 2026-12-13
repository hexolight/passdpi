# Releasing PassDPI

This is the maintainer's checklist. It covers how a release is built, how users can verify it, and what
can be done about the Windows SmartScreen and macOS Gatekeeper warnings without hiding from them.

## What the warnings are

- **SmartScreen** (Windows) warns about downloaded programs that have little *reputation*. An unsigned
  file builds reputation per file hash, so every new release starts again from zero. A signed file
  builds reputation on the certificate, which carries over to later releases.
- **Gatekeeper** (macOS) refuses to open apps that are not signed with an Apple Developer ID and
  notarized, until the user allows it once (right-click → Open, or *Open Anyway* in System Settings).

PassDPI never tries to get around either: no tricks with file names or packaging, no instructions to
turn protections off, no removing the quarantine flag. The steps below are the legitimate ones.

## Every release (free)

1. Bump `<Version>` in `Directory.Build.props`, commit, and tag `vX.Y.Z`. Pushing the tag runs
   `.github/workflows/build.yml`, which builds Windows, Linux and macOS, writes `SHA256SUMS.txt`,
   creates a **build provenance attestation** for every file and opens a **draft** release.
2. Download the draft's files and check them:
   ```powershell
   gh attestation verify .\PassDPI-X.Y.Z-win-x64.exe -R hexolight/passdpi
   ```
3. Publish the release. Keep the file names in the same pattern (`PassDPI-<version>-<system>`), and
   paste the SHA-256 values into the release notes.
4. Submit the Windows `.exe` to Microsoft for analysis: <https://www.microsoft.com/wdsi/filesubmission>,
   as a *software developer*, product *Microsoft Defender SmartScreen*, reason *incorrectly
   detected*. Mention it is an open-source DPI bypass tool and link the repository and the
   attestation. Microsoft reviews it; a clean result helps the file's reputation. If an antivirus
   flags the file, submit it to that vendor's false-positive form the same way.
5. Optionally check the files on VirusTotal and link the report in the release notes. Expect a few
   "riskware/hacktool" labels for GoodbyeDPI-based tools.

## Signing (when a certificate is available)

The pipeline is ready: add the secrets below to the repository (Settings → Secrets and variables →
Actions) and the next build is signed. Without them nothing changes.

| Secret | Used for |
|---|---|
| `WINDOWS_SIGNING_PFX_BASE64` | Code-signing certificate as a base64-encoded `.pfx` |
| `WINDOWS_SIGNING_PASSWORD` | Its password |
| `MACOS_CERT_P12_BASE64` | *Developer ID Application* certificate as a base64-encoded `.p12` |
| `MACOS_CERT_PASSWORD` | Its password |
| `MACOS_SIGN_IDENTITY` | e.g. `Developer ID Application: Name (TEAMID)` |
| `APPLE_ID`, `APPLE_TEAM_ID`, `APPLE_APP_PASSWORD` | Notarization (an app-specific password) |

`build/publish.ps1` signs the service before embedding it and then the app (Windows: signtool with an
RFC 3161 timestamp; macOS: hardened runtime with `build/macos/*.entitlements`, then notarization and
stapling). The same environment variables work for a local build; see the comment at the top of the
script.

Ways to get a certificate, cheapest first:

- **SignPath Foundation** offers free code signing to open-source projects that meet its conditions
  (signpath.org). It signs through its own service rather than handing out a `.pfx`, so using it means
  adding its GitHub Action in place of the PFX step. Acceptance is its decision.
- **Azure Artifact Signing** (formerly Trusted Signing): a monthly subscription; eligibility for
  individuals depends on the country. Uses its own GitHub Action as well.
- A standard (OV) certificate from a certificate authority, stored as above. EV certificates no longer
  skip SmartScreen's reputation check, so they are not worth the extra cost for this.
- **macOS:** Developer ID signing and notarization need the Apple Developer Program (yearly fee).
  There is no free route; until then the README explains the one-time *Open* step.
