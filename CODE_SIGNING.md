# Code Signing Policy

## Overview

CleanTB commits to publishing verifiable, tamper-resistant Windows releases built exclusively from public source code in this repository (`https://github.com/GHOSTIEx9/CleanTB`).

Free code signing is provided by [SignPath.io](https://signpath.io/), using a certificate issued by the [SignPath Foundation](https://signpath.org/). *(Pending activation upon SignPath Foundation approval — once approved, official release binaries will carry the SignPath Foundation signature.)*

---

## Roles & Governance

- **Maintainer / Committer / Approver:** `GHOSTIEx9` (protected with GitHub Two-Factor Authentication).
- **License:** [MIT License](LICENSE) (OSI-approved open-source license, no commercial dual-licensing, no proprietary components developed by the project).
- **Privacy Policy:** [PRIVACY.md](PRIVACY.md) — CleanTB collects zero telemetry, analytics, or personal data.

---

## Build Provenance

All official release artifacts are built transparently and reproducibly on GitHub-hosted runners (`windows-latest`) via [`.github/workflows/release.yml`](.github/workflows/release.yml). Locally compiled developer builds are never submitted for release signing.

### Signed First-Party Artifacts (Built by CI)

1. `CleanTB.exe` — Standalone self-contained `.NET 8.0-windows` (`win-x64`) executable.
2. `CleanTB-Portable.exe` — Framework-dependent bootstrapper + compressed (`CTB2`) `CleanTB.exe` payload.

### Third-Party Open-Source Prebuilt Components

CleanTB embeds or loads the following upstream open-source binaries, which already carry their own valid Authenticode signatures from their respective maintainers and are **not** re-signed as first-party CleanTB code:

| File | Purpose | Upstream Project & Signer | Version / Size | SHA-256 |
| --- | --- | --- | --- | --- |
| `PawnIO_setup.exe` | Optional hardware MSR/SMBus driver installer for CPU & RAM temperatures | `namazso/PawnIO.Setup` — signed by `namazso.eu` | `2.2.0.0` (`3,410,960` bytes) | `1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032` |
| `ExplorerTAP.dll` | Windows 11/10 XAML taskbar appearance bridge | TranslucentTB (`ExplorerTAP`) — signed by `Charles Milette` | `575,920` bytes | `EE4051D9E1805DC9B940CAA77816423F9CBA31A9F9B5EA51DB840405D365D19C` |
| `ExplorerHooks.dll` | Windows taskbar border/visibility hook library | TranslucentTB (`ExplorerHooks`) — signed by `Charles Milette` | `209,160` bytes | `9AFEBE704D118EBA5DD8427205FBF3109C593C54CACABD70337D9DED75CDD6B2` |

In addition, CleanTB uses NuGet packages [`LibreHardwareMonitorLib`](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (`0.9.6`, MPL-2.0) and [`RAMSPDToolkit-NDD`](https://www.nuget.org/packages/RAMSPDToolkit-NDD) (`1.6.4`), restored directly from `nuget.org` during CI builds.

---

## Reporting Security Issues

If you discover a security concern or integrity issue with any CleanTB release, please report it via [GitHub Issues](https://github.com/GHOSTIEx9/CleanTB/issues).
