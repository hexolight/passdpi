# Third-party notices

PassDPI's own source code is licensed under the MIT License (see `LICENSE`).

PassDPI does **not** include the following components in this repository or in its
release archive. At install time it downloads them from the official GoodbyeDPI GitHub
release (`0.2.3rc3`, file `goodbyedpi-0.2.3rc3-2.zip`), verifies their SHA-256 hashes,
and places them in `C:\Program Files\PassDPI\engine`. The upstream license files
shipped in that release are copied to `C:\Program Files\PassDPI\engine\licenses`.

---

## GoodbyeDPI

- Project: https://github.com/ValdikSS/GoodbyeDPI
- Copyright: ValdikSS and GoodbyeDPI contributors
- License: Apache License 2.0 — https://www.apache.org/licenses/LICENSE-2.0
- Used as: the `goodbyedpi.exe` engine, run unmodified as a child process.

GoodbyeDPI itself bundles code under these licenses (see its `licenses/` folder):
`uthash` (BSD revised) and `getline` (BSD-style).

## WinDivert

- Project: https://reqrypt.org/windivert.html — https://github.com/basil00/WinDivert
- Copyright: basil00 (Basil) and contributors
- License: GNU Lesser General Public License v3 **or** GNU General Public License v2
  (dual licensed; see `LICENSE-windivert.txt` in the GoodbyeDPI release)
- Used as: `WinDivert.dll` and the signed kernel driver `WinDivert64.sys`, loaded by
  `goodbyedpi.exe`. PassDPI does not link against WinDivert.

## zapret2 (Linux)

- Project: https://github.com/bol-van/zapret2
- Copyright: bol-van and zapret2 contributors
- License: MIT (`docs/LICENSE.txt` in the release, copied to `/opt/passdpi/engine/licenses/LICENSE-zapret2.txt`)
- Used as: on Linux only, `nfqws2` and the `zapret-lib.lua` / `zapret-antidpi.lua` scripts from the
  official release `v1.0.8` (`zapret2-v1.0.8.tar.gz`), downloaded at install time, SHA-256 verified
  and run unmodified as a child process.

## SpoofDPI (macOS)

- Project: https://github.com/xvzc/SpoofDPI
- Copyright: xvzc and SpoofDPI contributors
- License: Apache License 2.0 (`LICENSE` in the release archive, copied to
  `/Library/Application Support/PassDPI/engine/licenses/LICENSE-spoofdpi.txt`)
- Used as: on macOS only, the `spoofdpi` binary from the official release `v1.8.1`
  (`spoofdpi_1.8.1_darwin_arm64.tar.gz` or `spoofdpi_1.8.1_darwin_x86_64.tar.gz`), downloaded at
  install time, SHA-256 verified and run unmodified as a child process. PassDPI does not link against
  or redistribute SpoofDPI.

## .NET

- Microsoft .NET runtime and libraries (bundled in the self-contained executables)
- License: MIT — https://github.com/dotnet/runtime/blob/main/LICENSE.TXT
- `System.ServiceProcess.ServiceController` NuGet package — MIT

## Avalonia UI

- Project: https://github.com/AvaloniaUI/Avalonia
- Copyright: The Avalonia Project and contributors
- License: MIT — https://github.com/AvaloniaUI/Avalonia/blob/master/licence.md
- Used as: the `Avalonia`, `Avalonia.Desktop` and `Avalonia.Themes.Fluent` NuGet packages,
  bundled in the app executable. They bring SkiaSharp (MIT), Skia (BSD-3-Clause) and
  HarfBuzzSharp/HarfBuzz (MIT / Old MIT) for drawing and text.
