# BTD6 Co-op P2P (Starter-prosjekt)

En startstruktur for en **MelonLoader + BTD6 Mod Helper**-mod som introduserer et direkte UDP P2P-transportlag for privat Co-op i Bloons TD 6.

## Viktig før du starter

1. **Kun private lobbies / modded co-op:** Bruk *aldri* nettverksmods i offentlig matchmaking eller på hovedkontoen din uten å være klar over risikoen for å havne i Ninja Kiwis *hacker pool* (to blader på innstillingsikonet). Alle spillere i lobbyen må ha den samme modden.
2. **Hvorfor BTD6 Co-op lagger:** BTD6 bruker en **deterministisk lockstep**-simulering. Selv med direkte P2P (som kutter turen innom NK sine relay-servere og reduserer ping), vil spillet fortsatt vente på den tregeste spillerens maskin/linje i sene runder.
3. **NAT / brannmur:** For enkel testing mellom to venner uten å måtte implementere STUN/TURN og UDP hole-punching med én gang, anbefales **Tailscale**, **ZeroTier** eller **LAN** (eller port forwarding på UDP-port `27066`).

## Prosjektstruktur

- `BTD6CoopP2P.csproj` — .NET 6.0-prosjekt som importerer `btd6.targets` fra BTD6 Mod Helper.
- `ModHelperData.cs` — Metadata for Mod Helper.
- `Settings.cs` — Innstillinger i spillet (Rolle: Host/Client/Disabled, IP, UDP-port, logging).
- `BTD6CoopP2PMod.cs` — Hovedklassen (`BloonsTD6Mod`), oppdateringsløkke og enkel ping-overlay.
- `Transport/P2PTransport.cs` — Komplett UDP-transportlag (handshake, ping/pong RTT-måling, stjernetopologi via Host, trådsikker kø for Unitys hovedtråd).
- `Patches/NKMultiBridge.cs` — Bro mot BTD6 sitt interne `NKMulti`-lag + innebygd refleksjons-inspektør som logger eksakte klasser/metoder i din spillversjon.

## Kom i gang

### 1. Forutsetninger
- BTD6 på Steam/Epic med **MelonLoader** (0.6+) og **BTD6 Mod Helper** installert.
- Start spillet én gang slik at Mod Helper oppretter:
  `C:\Users\<Brukernavn>\Documents\BTD6 Mod Sources\btd6.targets`
- **.NET 6.0 SDK** installert.

### 2. Bygg modden
Kjør i prosjektmappen:
```powershell
dotnet build
```
Når `btd6.targets` blir funnet, kompileres `BTD6CoopP2P.dll` og kopieres automatisk inn i BTD6 sin `Mods`-mappe.

### 3. Finn riktige `NKMulti`-hooks i din spillversjon
1. Start BTD6 med modden installert (innstillingen **Logg NKMulti-typer ved oppstart** er på som standard).
2. Se i MelonLoader-konsollen etter linjene som starter med `[P2P Inspector]`.
3. Du kan også åpne `<BTD6>\MelonLoader\Il2CppAssemblies\NinjaKiwi.NKMulti.dll` (og `Assembly-CSharp.dll`) i **dnSpy** eller **ILSpy** for å se eksakt hvordan `NKMultiGameInterface` og `NKMultiConnection` serialiserer og mottar meldinger.
4. Implementer Harmony-patchene nederst i `Patches/NKMultiBridge.cs` og koble dem til `TrySendOverP2P` og `HandleIncomingP2PPayload`.

### 4. Neste steg videre
- **Reliable UDP:** Ren UDP kan miste pakker. BTD6 sin lockstep tåler ikke tapte kommandoer, så neste naturlige steg er å bytte ut `UdpClient` i `P2PTransport.cs` med **LiteNetLib** (eller Steam Networking Sockets) for *reliable ordered* levering.
- **Lobby-synk:** Behold gjerne NK sin lobby for matchmaking/kode-deling, og bytt over til P2P først når kampen starter — da slipper du å gjenskape hele lobby-UI-et.
