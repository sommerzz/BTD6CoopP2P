# BTD6 Co-op P2P

A **MelonLoader + BTD6 Mod Helper** mod that routes Bloons TD 6 Co-op gameplay traffic directly peer-to-peer over Reliable-Ordered UDP instead of bouncing every packet through Ninja Kiwi's relay servers, featuring a dedicated **LAN Turbo Mode** and a toggleable **Ping & Lockstep Stats HUD (`F8`)**.

## Features

- **Zero-Config Auto Mode (default):**
  - **Player 1** (the lobby creator) automatically becomes **P2P Host**.
  - **Players 2–4** (anyone joining via lobby code) automatically become **P2P Clients**.
  - Private LAN IPs are prioritized first, with local UDP broadcast discovery + automatic lobby signaling + STUN hole punching fallback for Internet play.
- **LAN Turbo Mode (automatic on local networks):**
  - **High-frequency lockstep signoffs (~50 Hz):** Forces frequent step signoffs via `timeSinceLastSignoff` so bloons stay completely smooth with zero stuttering.
  - **Ultra-low input buffer (~38 ms / 2–3 ticks):** Play button presses, tower placements, and upgrades feel nearly like Singleplayer (configurable in Mod Settings).
  - **Same-frame UDP draining:** Polls incoming UDP packets directly inside `NKMultiGameInterface.Update()` Prefix to eliminate up to 16.7 ms of extra frame delay.
  - **Bypasses NK relay latency probes:** Prevents Ninja Kiwi relay spikes from triggering false lag warnings or inflating `InputDelay`.
  - **Lower late-game checksum overhead:** Increases `syncCheckStepInterval` and reduces unnecessary blue "Syncing" popup flashes.
  - **Optional LAN-Only mode:** Toggle `LAN-Only (Bypass External STUN)` in Mod Settings to skip external STUN servers entirely on local networks.
- **Toggleable Ping & Stats HUD (`F8`):**
  - Hidden by default for a clean screen. Press **`F8`** (rebindable in Mod Settings) anytime to view live ping (current/avg/min/max), jitter, lockstep `InputDelay` & signoff rate, peer IP, and packet counters.

## Important Notes

- **Private Lobbies Only:** All players in the match must have `BTD6CoopP2P.dll` installed. Do not use networking mods in public matchmaking.
- **Cross-Platform:** Fully compatible with both Windows (x64) and macOS (Apple Silicon ARM64 / Intel).

## Installation

1. Install **MelonLoader** (0.6+) and **BTD6 Mod Helper**.
2. Download `BTD6CoopP2P.dll` from [Releases](https://github.com/sommerzz/BTD6CoopP2P/releases/latest) and place it in `BloonsTD6\Mods\`.
3. Launch BTD6 and start/join a private Co-op lobby as normal. Press **`F8`** anytime to toggle the ping/stats panel.
