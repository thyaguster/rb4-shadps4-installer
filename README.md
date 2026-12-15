<p align="center">
  <img src="Assets/app-icon.png" width="112" alt="RB4 shadPS4 Installer icon">
</p>

<h1 align="center">RB4 shadPS4 Installer</h1>

<p align="center">
  Install and update Rock Band 4 &amp; RB4 Deluxe on shadPS4 for Windows.
</p>

<p align="center">
  <a href="https://github.com/thyaguster/rb4-shadps4-installer/releases"><strong>Download latest release</strong></a>
  ·
  <a href="#quick-start">Quick start</a>
  ·
  <a href="https://github.com/thyaguster/rb4-shadps4-installer/wiki">Wiki</a>
  ·
  <a href="THIRD_PARTY_NOTICES.md">Credits</a>
</p>

<p align="center">
  <img alt="Latest release" src="https://img.shields.io/github/v/release/thyaguster/rb4-shadps4-installer?style=flat-square&color=ef315d">
  <img alt="Build status" src="https://img.shields.io/github/actions/workflow/status/thyaguster/rb4-shadps4-installer/build.yml?branch=main&style=flat-square">
  <img alt="Windows" src="https://img.shields.io/badge/Windows-x64-53a7ff?style=flat-square">
  <img alt="License" src="https://img.shields.io/github/license/thyaguster/rb4-shadps4-installer?style=flat-square">
</p>

> [!NOTE]
> **This has no affiliation with MiloHax or RB4DX.**
>
> This installer is designed to replace scattered setup instructions with guided installation and updates from the projects' official GitHub releases.
>
> After all, some people just want to play the game instead of reading through emulators, how to configure them, where to put files, or how to optimize it.

> [!IMPORTANT]
> This project does not provide Rock Band 4, updates, DLC, firmware, keys, or other copyrighted game content. Use lawful dumps made from software you own.

## Features

> [!WARNING]
> **v0.8.41 Alpha — testing phase.** Automated checks pass, but complete installation, update, and recovery workflows still need broader real-world testing. Keep backups when testing this prerelease. Alpha downloads are available on the [Releases page](https://github.com/thyaguster/rb4-shadps4-installer/releases); the stable auto-update channel does not install prereleases.

- **Installer & Updater**: Sets up base RB4 (`CUSA02084` USA / `CUSA02901` EU), `v2.21` update, **RB4 Deluxe**, **LlysiX RB4 shadPS4** (or official shadPS4), DLC/custom songs, PS4 `sys_modules` & fonts, with backups and rollback. App updates, the RB4 emulator build, and the extractor enforce SHA-256 verification; official emulator downloads verify published digests when available. RB4DX nightly downloads do not currently have an independently verified digest.
- **Game launcher**: The controller-friendly launcher and PC mods are now part of [RB4 Overdrive](https://github.com/thyaguster/rb4-overdrive). This repository remains the installer.
- **In-App Settings & Profiles**: Edit `config.json` (Display, Audio, Input/MIDI Drums, UI Scaling), browse packages and their songs, import PKGs/charts/CONs, manage collections and in-game setlists, check play time, and import/export save data (`.zip` or folder).
- **Auto-Updates & Rollback**: Checks GitHub for app, shadPS4 fork, and RB4DX updates with one-click update and rollback. Emulator maintenance respects pinned versions. RB4DX revisions come from the installed artifact; builds without identifiable revision metadata are reported as unknown.

## Screenshots

| Standard RB4 setup | Optional RB4 Deluxe setup |
| --- | --- |
| ![Standard RB4 setup](docs/screenshots/installer-v0.8.41.png) | ![RB4 Deluxe setup](docs/screenshots/deluxe-v0.8.41.png) |

## Quick start

1. Download **Setup** or **Portable** from [Releases](https://github.com/thyaguster/rb4-shadps4-installer/releases).
2. Let it set up the recommended **LlysiX RB4 shadPS4** build (or point to an existing shadPS4 folder).
3. Add your own RB4 base/update PKGs or extracted folders (and optionally RB4 Deluxe & DLC/customs).
4. Review and install.
5. Launch the installed game through shadPS4, or use [RB4 Overdrive](https://github.com/thyaguster/rb4-overdrive) for its dedicated game launcher.

For detailed guides, paths, and troubleshooting, see the [Wiki](https://github.com/thyaguster/rb4-shadps4-installer/wiki).

## Build from source

Requires Windows and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0):

```powershell
dotnet build -c Release
```

## Credits & License

Builds on work by the **shadPS4**, **LlysiX**, **mothership-q**, **MiloHax** (Rock Band 4 Deluxe), **AzaharPlus**, **LibForge**, and **Onyx** communities. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and the in-app Credits page.

Released under the [MIT License](LICENSE).

---

**Qui temporibus non mutatur, a temporibus superatur.**
