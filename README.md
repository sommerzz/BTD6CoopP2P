# BTD6 Co-op P2P

A **MelonLoader + BTD6 Mod Helper** mod that routes Bloons TD 6 Co-op gameplay traffic directly peer-to-peer over Reliable-Ordered UDP instead of bouncing every packet through Ninja Kiwi's relay servers.

## How It Works

1. **Zero-Config Auto Mode (default):**
   - **Player 1** (the lobby creator who clicks Start) automatically becomes the **P2P Host**.
   - **Players 2–4** (anyone joining via the lobby code) automatically become **P2P Clients**.
2. **Automatic Signaling & NAT Traversal:**
   - Each player automatically discovers their local IPv4 addresses (LAN / Tailscale / ZeroTier) and public NAT-mapped `IP:Port` via RFC 5389 STUN (`StunClient.cs`).
   - Candidate endpoints are exchanged transparently over the existing Ninja Kiwi lobby using an internal `"P2PS"` signal code (filtered out before BTD6 processes `ReceiveQueue`).
   - Host and Clients perform simultaneous UDP hole punching and lock onto the fastest direct route.
3. **Hybrid Routing:**
   - Ninja Kiwi control messages (`"NKM"` — join, lobby codes, keepalive) stay on the NK relay so lobby creation and invites work natively.
   - All gameplay packets (tower placements, upgrades, abilities, cash transfers, lockstep sync) are intercepted in `NKMultiConnection.Send()` and delivered directly over our zero-dependency Reliable-Ordered UDP transport (`P2PTransport.cs`), then injected straight into `NKMultiConnection.ReceiveQueue`.
   - If a strict NAT/firewall blocks direct UDP, the game seamlessly falls back to the NK relay without disconnecting.

## Important Notes

- **Private Lobbies Only:** All players in the match must have `BTD6CoopP2P.dll` installed. Do not use networking mods in public matchmaking to avoid being flagged into Ninja Kiwi's hacker pool.
- **Lockstep & Late-Game Lag:** Direct P2P eliminates relay server latency (ping), making tower placements and upgrades feel much more responsive. However, BTD6 uses deterministic lockstep simulation, so CPU/FPS bottlenecks in very late rounds (e.g. Round 150+) will still wait on the slowest machine.

## Installation (Players)

1. Install **MelonLoader** (0.6+) and **BTD6 Mod Helper**.
2. Drop `BTD6CoopP2P.dll` into your `BloonsTD6\Mods\` folder.
3. Launch BTD6 and create/join a **private** Co-op lobby as normal — no settings need to be changed!

## Building from Source

### Requirements
- Bloons TD 6 with **MelonLoader** + **BTD6 Mod Helper** installed (launched at least once so `MelonLoader\Il2CppAssemblies\` is generated).
- **.NET 6.0 SDK** (`winget install Microsoft.DotNet.SDK.6`).

### Build & Auto-Install
```powershell
.\build_and_install.ps1
```
Or directly via `dotnet`:
```powershell
dotnet build BTD6CoopP2P.csproj -c Release
```
*(If your BTD6 installation is not in the default Steam directory, pass `-p:BloonsTD6="D:\Path\To\BloonsTD6"`.)*

## Project Structure

- `BTD6CoopP2P.csproj` — .NET 6.0 project referencing BTD6's MelonLoader / Il2Cpp assemblies and auto-copying the built DLL to `Mods\`.
- `BTD6CoopP2PMod.cs` — Main `BloonsTD6Mod` entry point, update loop, and live ping/status overlay.
- `Settings.cs` — In-game Mod Helper settings (`Auto` / `Host` / `Client` / `Disabled`, port, overlay, verbose logging).
- `Patches/NKMultiBridge.cs` — Harmony patches on `NKMultiConnection` (`Send`, `Receive`, `Dispose`) and automatic lobby signaling.
- `Transport/P2PTransport.cs` — Zero-dependency Reliable-Ordered UDP transport with ACKs, retransmission, fragmentation/reassembly, and star-topology relay.
- `Transport/StunClient.cs` — Minimal RFC 5389 STUN client for public NAT endpoint discovery.
