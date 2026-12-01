# LARPBridge

A small helper program for the Osta co-op mod "Osta | LARP-Together".

Osta itself can only do multiplayer over a plain IP address (port 7777). Without this program,
friends have to open ports on their router or use a VPN like Radmin. LARPBridge lets Steam friends
play together without any of that. It takes the game's own network packets and passes them between
the two players.

## How it works

1. You press "Host via Steam" or "Join a Steam friend" in the mod's Co-op menu. The mod starts
   LARPBridge.exe in the background. There is no window.
2. The host's bridge creates a friends-only Steam lobby. The guest's bridge finds a friend who is
   hosting.
3. Each side asks a public STUN server what its outside address is, and they swap addresses through
   the lobby. Then both send packets to each other at the same time, so both routers let the
   connection through (this is called NAT hole punching).
4. If that doesn't work in 20 seconds, it falls back to Steam P2P.
5. On the host, packets go to the game at 127.0.0.1:7777. On the guest, the game connects to the
   bridge at 127.0.0.1:7778.

Only Steam friends who joined your lobby can connect, and no more than 4 at once.
The bridge closes by itself when the game closes.

## What it does not do

- No admin rights, no installer, no auto-update.
- No telemetry. It only writes three small files next to itself: bridge_status.txt, bridge.log and
  bridge_alive.
- It uses Valve's test app ID 480 for the lobby and Steam P2P. That's why Steam shows you as
  playing "Spacewar" while the bridge runs.

## Build it yourself

You need Windows and the .NET 8 SDK.

```
dotnet publish -c Release -o out
```

You get out/LARPBridge.exe and out/steam_api64.dll. The build is reproducible: the exe from this
source is byte for byte the same as the one in the mod.

| File | SHA-256 |
|---|---|
| LARPBridge.exe (mod 1.3.1) | a245ca369e3dde2d5a7bd385f4763bc83518207cfe7fc4e2f16080849484a8b9 |
| steam_api64.dll | 473f5a312b56519f347741b63f3dea590946b96ea40ef3803d5f452c39af2f1e |

steam_api64.dll is Valve's Steamworks library. It comes with the Facepunch.Steamworks NuGet package.

## Files

- Program.cs: the whole program.
- LARPBridge.csproj: project settings (.NET 8, Windows x64, one self-contained exe).
