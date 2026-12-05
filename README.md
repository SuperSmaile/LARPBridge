# LARPBridge

A small helper program for the Osta co-op mod "Osta | LARP-Together".

Osta itself can only do multiplayer over a plain IP address (port 7777). Without this program,
friends have to open ports on their router or use a VPN like Radmin. LARPBridge lets Steam friends
play together without any of that. It takes the game's own network packets and passes them between
the two players.

## How it works

1. You press "Host via Steam" or "Join a Steam friend" in the mod's Co-op menu. The mod starts
   LARPBridge.exe in the background. There is no window.
2. The host's bridge creates a friends-only Steam lobby. The guest's bridge lists the friends who
   are hosting, and the mod shows them as buttons. The guest clicks a name.
3. The guest's bridge then tries two ways at the same time and keeps the one that answers first:
   - Directly. Each side asks a public STUN server what its outside address is, and they swap
     addresses through the lobby. Both send packets to each other, so both routers let the
     connection through (NAT hole punching). If the router supports UPnP, the bridge also asks it
     to forward a port, and removes that forward when it exits.
   - Through Steam. Steam Networking Messages, which goes through Valve's relay servers when a
     direct route isn't possible.
4. On the host, packets go to the game at 127.0.0.1:7777. On the guest, the game connects to the
   bridge at 127.0.0.1:7778.

Only Steam friends can connect, and no more than 4 at once. The bridge closes by itself when the
game closes.

## Ports

- 7777: the game itself (host).
- 7778: the guest's bridge, local only (127.0.0.1).
- 7779 (host) and 7780 (guest): the direct path. If both ways fail, the host can forward UDP 7779
  on the router to their PC. If the port is busy, the bridge uses a random one.

## Commands

```
LARPBridge host  [--game-port 7777] [--status <file>]
LARPBridge join  [pick|auto|<steamid>] [--listen 7778] [--status <file>]
LARPBridge check       Steam login, Valve relay, outside address and UPnP, written to bridge.log
LARPBridge selftest    the same packet forwarding without Steam, for testing on one PC
```

## What it does not do

- No admin rights, no installer, no auto-update.
- No telemetry. It only writes small files next to itself: bridge_status.txt, bridge.log,
  bridge_alive, bridge_owner and bridge_pick.
- It uses Valve's test app ID 480 for the lobby and Steam networking. That's why Steam shows you as
  playing "Spacewar" while the bridge runs.

## Build it yourself

You need Windows and the .NET 8 SDK.

```
dotnet publish -c Release -o out
```

You get out/LARPBridge.exe and out/steam_api64.dll. The build is reproducible: the exe from this
source is byte for byte the same as the one in the mod, whatever folder you build it in.

| File | SHA-256 |
|---|---|
| LARPBridge.exe (bridge 2.0, mod 1.3.4) | 75cb82edba508db068b6b6b87b08edc54442563ec9363b36516baca4ccbcb8fe |
| steam_api64.dll (Steamworks SDK 1.60) | 1add7f151fa644870a735ae86e68d1f019f296130d8e7c0a7ed3ecc7482dccbc |

The program uses Steamworks.NET 2024.8.0 from NuGet. steam_api64.dll in `native/` is Valve's
Steamworks library from the same SDK version (it is signed by Valve). It is taken from the official
Steamworks.NET 2024.8.0 release.

## Files

- Program.cs: the whole program.
- LARPBridge.csproj: project settings (.NET 8, Windows x64, one self-contained exe).
- native/steam_api64.dll: Valve's Steamworks library.
