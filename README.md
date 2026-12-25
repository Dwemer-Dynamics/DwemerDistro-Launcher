# DwemerDistro Launcher WPF

Community mod releases: see [publishing and installation](docs/COMMUNITY_MODS.md).

This workspace is the C# WPF launcher rewrite for DwemerDistro.

It keeps WSL distro management in the launcher, but separates launcher binary updates from WSL distro updates. The launcher updates itself from GitHub Releases using a helper updater executable.

- `https://github.com/Dwemer-Dynamics/DwemerDistro-Launcher`

## Which Download Do I Need?

> **First install? Download `DwemerDistroInstaller.exe`, not the ZIP.** `DwemerDistro-win-x64.zip` contains only the launcher. It does not contain the DwemerDistro WSL distro, so extracting it on a PC without DwemerDistro ends in `WSL_E_DISTRO_NOT_FOUND`.

**First install (no DwemerDistro yet):**

1. Open the [latest GitHub release](https://github.com/Dwemer-Dynamics/DwemerDistro-Launcher/releases/latest) and download **`DwemerDistroInstaller.exe`** from its Assets. It is a single file containing the DwemerDistro WSL distro and that release's launcher. Optional: compare `Get-FileHash .\DwemerDistroInstaller.exe` with the release's `SHA256SUMS`.
2. Run it (it asks for administrator rights) and keep WSL setup/import enabled.
3. Open the installed DwemerDistro launcher and pick your mods (for example **CHIM**) in Quickstart.

Alternatives: the **Dwemer Distro installer** on the [CHIM Nexus files page](https://www.nexusmods.com/skyrimspecialedition/mods/126330?tab=files), and the full walkthrough in the [official CHIM installation guide](https://dwemerdynamics.com/chim/installation.html).

Having Ubuntu (or any other WSL distro) installed does not supply DwemerDistro. If the launcher reports that the DwemerDistro distro is missing (`WSL_E_DISTRO_NOT_FOUND`), run `DwemerDistroInstaller.exe`. **Update Distro** cannot create a missing distro, and installing Ubuntu does not fix it.

**Existing install (DwemerDistro already set up):** the launcher updates itself automatically. `DwemerDistro-win-x64.zip` from GitHub Releases is only a manual launcher replacement for an existing install.

## Scope

- Native Windows launcher built with WPF on .NET 8
- install, repair, update, uninstall, and reinstall CHIM, Stobe, Dialectic, and Reign independently
- Quickstart mod selection for fresh server-free distro installs
- launcher-only self-update via `DwemerDistroUpdater.exe`
- Launcher binary updates trigger a one-time DwemerDistro/shared-system sync on the next launch

## Optional Game Servers

Fresh DwemerDistro packages contain no game servers. The Quickstart **Choose Your Mods** step installs any selected products from their Main branch; selecting none is valid. The Mods page then shows each server as Not installed, Installed, or Needs repair and exposes only the actions valid for that state.

Uninstall is destructive. It requires the product-specific `PURGE-*` confirmation and removes that server's files and PostgreSQL database. It does not remove shared voice/components or another game server.

Each mod's own **Update** button updates DwemerDistro and shared components first, then that mod on its selected branch. It is available whenever that mod is installed and no conflicting operation is running. It never installs a missing mod and never touches another mod. If the system update fails, no mod update runs.

Each installed mod also exposes an **Open MOD** button (for example **Open CHIM**) for its local server UI and a **Download Mod** button below it. The Download Mod button opens the Files tab of the mod's Nexus page in your browser immediately: it does not start or contact the local server.

**Update Distro** in **Settings** (under **Distro and shared components**) is the only manual distro update action, and it is also the recovery action - it stays available whether the system reports itself as current, out of date, or not at all. It updates only DwemerDistro and shared services; installed mods are never changed. The Components page carries a compact system status line (checking, up to date, update available, unknown, updating, failed) rather than a second copy of the button. The Settings button raises a badge and reads **Distro Update Available** only when a check has confirmed one; every other state keeps the plain **Update Distro** label. The Quickstart **Update Distro** step runs the same system-only update. The launcher executable is downloaded and applied separately; the next launch automatically synchronizes DwemerDistro and shared services once for that launcher version without changing installed mods. If that automatic update fails or times out, the launcher shows a notice with the reason and buttons to open Settings or show the console; it never retries on its own.

## Workspace

- `src/DwemerDistro.Launcher.Wpf` - WPF application
- `docs/MIGRATION_PLAN.md` - phased rewrite plan
- `docs/PYTHON_FUNCTIONALITY_MAP.md` - feature inventory from the Python launcher
- `docs/PORTING_CHECKLIST.md` - current parity tracking
- `docs/UPDATES.md` - launcher release/update flow

## Default Port Map

These are the current DwemerDistro defaults. Most users do not need to open or configure these ports manually. A port only listens when its component is installed and running, and WSL may make the same service available through Windows `localhost`.

### Local Voice and AI Services

| Port | Service | Purpose |
| ---: | --- | --- |
| `8020` | XTTS | Default local XTTS API. This is also the compatibility port for older Chatterbox or Python PocketTTS installations. |
| `8021` | OmniVoice | Optional local OmniVoice TTS API. |
| `8022` | Parakeet | Local speech-to-text API. |
| `8023` | Chatterbox | Dedicated port used by current Chatterbox installations. |
| `8024` | PocketTTS (Python) | Dedicated CPU/AMD PocketTTS API used by current installations. |
| `8082` | Minime/TXT2VEC | Local text embedding and vector service. |
| `8084` | MeloTTS | Optional local MeloTTS API. |
| `8086` | PocketTTS (audio.cpp) | NVIDIA/CUDA PocketTTS API used by the recommended GPU quick setup. |

Cartesia and Inworld are cloud TTS providers, so they do not reserve a local DwemerDistro port.

Fresh installs give each local TTS service its own port. Existing Chatterbox or Python PocketTTS installations can continue using legacy port `8020`; the launcher checks the provider identity instead of assuming that every service on `8020` is XTTS. Reinstall that TTS component and re-apply its connector in TTS Studio only if you want to move it to its dedicated port.

### Game Servers and Launcher Routing

| Port | Service | Purpose |
| ---: | --- | --- |
| `7135` | Launcher discovery | Tells supported game clients which WSL server address and port to use. |
| `7513` | Skyrim TCP proxy | Windows loopback proxy to the legacy server on port `8081`. |
| `8081` | Legacy CHIM / Skyrim | HerikaServer and Dwemer Dashboard. Existing Skyrim discovery stays here. |
| `8083` | Stobe / Kenshi | Canonical Stobe web and API server. |
| `8085` | Legacy/development Apache listener | Kept by some existing distro images for compatibility; the launcher does not use it as Dialectic's canonical URL. |
| `8087` | Starfield | Reserved for the Starfield server. |
| `8088` | Dialectic / Fallout New Vegas | Canonical Dialectic web and API server. |
| `8089` | Reign / Bannerlord | Canonical Reign web and API server. |
| `8090` | Lorkhan | LorkhanServer. |
| `8100` | CHIM / Skyrim | Web UI, API and WebSocket proxy under `/chim/`. Discovery uses `/discover?game=chim4`. |

### CHIM reserved ports

DwemerDistro reserves TCP `8100` through `8109` for CHIM. Use `http://127.0.0.1:8100/chim` on the game PC or substitute the server's network address. Only the web port needs to be reachable from the game.

| Port | Service |
| ---: | --- |
| `8101` | WebSocket backend for `/chim/ws` |
| `8102` | Internal notification HTTP API |
| `8103` to `8109` | Reserved for future CHIM services |

### Internal Runtime Services

| Port | Service | Purpose |
| ---: | --- | --- |
| `5432` | PostgreSQL | Shared local database used by the server applications. |
| `12345` | Legacy CHIM background listener | Internal CHIM background-service communication and heartbeat. |
| `12346` | Stobe background listener | Internal Stobe background-service communication and heartbeat. |
| `12347` | Dialectic background listener | Internal Dialectic background-service communication and heartbeat. |

The older `NetPortRedirection.ps1` helper only lists a subset of ports and is not the authoritative map for current launcher installs.

## Build

```powershell
dotnet build .\DwemerDistroLauncherWpf.sln
```

## Publish EXE

```powershell
dotnet publish .\src\DwemerDistro.Launcher.Wpf\DwemerDistro.Launcher.Wpf.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  /p:PublishSingleFile=true `
  /p:IncludeNativeLibrariesForSelfExtract=true `
  -o .\dist\win-x64
```

Published output:

- `dist\win-x64\DwemerDistro.exe`
- `dist\win-x64\DwemerDistroUpdater.exe` once the updater project is copied beside it for packaging

## Release Updates

Release CI has been removed. Build and validate candidates locally; see
[Assistant release preparation](docs/ASSISTANT_RELEASE.md) and
[Launcher updates](docs/UPDATES.md).

After separate release approval, synchronize the release version, publish the
launcher and updater locally, package the exact output as
`DwemerDistro-win-x64.zip`, build the installer from that ZIP and the verified
clean distro payload, and record `SHA256SUMS`. Create the approved tag and upload
the installer, ZIP and checksums to GitHub Releases manually.

Installed launchers detect newer releases in the bottom `Launcher` section.
Local candidates do not create releases or update users automatically.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

Signed programs: `DwemerDistro.exe`, `DwemerDistroUpdater.exe` and `DwemerDistroInstaller.exe`, built from the public DwemerDistro-Launcher and DwemerDistro-Installer repositories.

### Team roles

| Role | Members |
| --- | --- |
| Committers and reviewers | [RANGROO](https://github.com/RANGROO) |
| Approvers | [RANGROO](https://github.com/RANGROO) |

Every release is approved for signing by hand. Changes from people outside the team are reviewed before they are merged.

### Privacy policy

DwemerDistro sends no telemetry, usage statistics or crash reports.

It connects to other systems only in these cases:

- **Launcher updates:** each time it starts, the launcher checks GitHub Releases for a newer version.
- **Your requests:** when you install, update or repair a server or component, the launcher downloads it from its source, such as GitHub, Hugging Face or the Debian package mirrors.
- **Services you configure:** when you enter an API key for an AI, speech or translation provider, your game's server sends requests to that provider.
- **The Assistant:** if you turn it on and sign in, it uses your own account with the AI service you chose.

These services have their own privacy policies.
