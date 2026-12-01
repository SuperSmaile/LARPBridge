// LARPBridge - Steam-мост для «Osta | LARP-Together».
// В Osta нет Steam-сети (только UDP-драйвер UE на порту 7777). Мост пересылает UDP-пакеты игры через
// Steam (ретрансляция Valve, без проброса портов и VPN):
//   хост:  друзья подключаются к мосту по Steam -> мост шлёт их пакеты игре на 127.0.0.1:7777
//          (у каждого гостя свой локальный UDP-сокет - для игры это разные клиенты)
//   гость: мост слушает 127.0.0.1:7778, игра подключается туда (open 127.0.0.1:7778) -> пакеты идут хосту
// Друг находится сам: хост создаёт лобби Steam «только для друзей»; мост гостя ищет среди друзей того,
// кто сейчас в таком лобби (или берёт SteamID из командной строки).
//
//   LARPBridge host  [--game-port 7777] [--status <файл>] [--parent <pid>]
//   LARPBridge join  [steamid|auto] [--listen 7778] [--status <файл>] [--parent <pid>]
//   LARPBridge selftest [--game-port 7777] [--listen 7778]   - тот же ретранслятор без Steam (проверка проводки)
// Состояние - в файл статуса (строки ключ=значение), его читает мод.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Steamworks;
using Steamworks.Data;

namespace LARPBridge;

static class Program
{
    public const uint OstaAppId = 3997240;   // Osta: у обоих игроков она куплена; Steam покажет «играет в Osta»
    public const uint SpacewarAppId = 480;   // запасной: тестовый AppID Valve, если с Osta Steam не стартовал
    public const string LobbyKey = "larp_together";

    public static Status St = null!;
    public static volatile bool Quit;
    static int parentPid;
    static string? heartbeat;
    static string? instance;   // номер этого запуска; мод пишет номер текущего в bridge_owner - чужой номер = выйти
    static readonly DateTime started = DateTime.Now;

    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        string Opt(string name, string def)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        var exeDir = AppContext.BaseDirectory;
        St = new Status(Opt("--status", Path.Combine(exeDir, "bridge_status.txt")));
        parentPid = int.TryParse(Opt("--parent", "0"), out var pp) ? pp : 0;
        instance = Opt("--instance", ""); if (instance == "") instance = null;
        heartbeat = Opt("--heartbeat", "");
        if (heartbeat == "") heartbeat = null;
        int gamePort = int.Parse(Opt("--game-port", "7777"));
        int listen = int.Parse(Opt("--listen", "7778"));
        try { Console.Title = "LARP-Together Steam bridge (" + mode + ")"; } catch { }
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Quit = true; };
        Log("LARPBridge " + string.Join(' ', args));
        try
        {
            switch (mode)
            {
                case "host": return Host(gamePort, Opt("--appid", "")).GetAwaiter().GetResult();
                case "join": return Join(args.Length > 1 && !args[1].StartsWith("--") ? args[1] : "auto", listen, Opt("--appid", "")).GetAwaiter().GetResult();
                case "selftest": return SelfTest(gamePort, listen);
                case "stun":
                    {
                        // проверка: внешний адрес и тип NAT этого ПК (Steam не нужен)
                        using var s = DirectSock.Open(out var pub, out var lan);
                        Log($"stun: public {pub ?? "none"}, lan {lan ?? "none"}");
                        St.Set("pub", pub ?? ""); St.Set("lan", lan ?? ""); St.Flush();
                        return pub != null ? 0 : 1;
                    }
                case "directtest": return DirectTest(gamePort, listen);
                default:
                    Console.WriteLine("usage: LARPBridge host | join [steamid|auto] | selftest");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Log("fatal: " + ex);
            St.Set("state", "error"); St.Set("msg", ex.Message); St.Flush();
            return 1;
        }
        finally
        {
            try { SteamClient.Shutdown(); } catch { }
        }
    }

    public static void Log(string s)
    {
        var line = DateTime.Now.ToString("HH:mm:ss ") + s;
        Console.WriteLine(line);
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "bridge.log"), line + Environment.NewLine); } catch { }
    }

    // игра закрылась или мод попросил остановиться (файл bridge_stop рядом со статусом)
    static bool ShouldStop()
    {
        if (Quit) return true;
        if (parentPid > 0)
        {
            try { using var p = Process.GetProcessById(parentPid); if (p.HasExited) return true; }
            catch { return true; }
        }
        // мод раз в 2 с обновляет файл; игра закрылась или упала - файл стареет, мост выходит
        if (heartbeat != null && (DateTime.Now - started).TotalSeconds > 20)
        {
            try { if ((DateTime.Now - File.GetLastWriteTime(heartbeat)).TotalSeconds > 20) { Log("heartbeat lost - the game is gone"); return true; } }
            catch { return true; }
        }
        // мод запустил новый мост (повторное нажатие) - этот уступает: иначе два моста держат один порт
        if (instance != null)
        {
            try { var owner = File.ReadAllText(St.OwnerFile).Trim(); if (owner != instance) { Log("another bridge was started - exiting"); return true; } }
            catch { }
        }
        return File.Exists(St.StopFile);
    }

    static bool InitSteam(string appidOpt)
    {
        var ids = new List<uint>();
        if (uint.TryParse(appidOpt, out var forced)) ids.Add(forced);
        // 480 (Spacewar): сеть ретрансляции Valve для P2P у него включена. С AppID Osta (у игры своей Steam-сети нет)
        // соединение до хоста не доходило - «Lost the Steam connection (Misc_Timeout)». Оба моста - на одном AppID.
        else { ids.Add(SpacewarAppId); ids.Add(OstaAppId); }
        foreach (var id in ids)
        {
            try
            {
                SteamClient.Init(id, true);
                Log($"steam: ok as {SteamClient.Name} ({SteamClient.SteamId}), app {id}");
                St.Set("app", id.ToString());
                SteamNetworkingUtils.InitRelayNetworkAccess();
                // без готовой сети ретрансляции соединение может уйти в таймаут
                var t0 = DateTime.Now;
                while ((DateTime.Now - t0).TotalSeconds < 20)
                {
                    var stat = SteamNetworkingUtils.Status;
                    if (stat == SteamNetworkingAvailability.Current) break;
                    Thread.Sleep(200);
                }
                Log("steam: relay network " + SteamNetworkingUtils.Status);
                return true;
            }
            catch (Exception ex) { Log($"steam: init with app {id} failed: {ex.Message}"); }
        }
        St.Set("state", "steam_error");
        St.Set("msg", "Steam is not running or not logged in");
        St.Flush();
        return false;
    }

    // ===================== хост =====================
    // Слушает сразу двумя способами: напрямую (пробивание NAT, адреса - через лобби Steam) и через Steam P2P.
    static async Task<int> Host(int gamePort, string appid)
    {
        St.Set("state", "starting"); St.Set("mode", "host"); St.Flush();
        if (!InitSteam(appid)) return 1;
        HostP2P.GamePort = gamePort; HostDirect.GamePort = gamePort;
        P2P.Setup();
        HostDirect.Start();

        Lobby? lobby = null;
        try
        {
            lobby = await SteamMatchmaking.CreateLobbyAsync(8);
            if (lobby.HasValue)
            {
                var l = lobby.Value;
                l.SetFriendsOnly(); l.SetJoinable(true);
                l.SetData(LobbyKey, "1");
                l.SetData("host", SteamClient.SteamId.ToString());
                if (HostDirect.Pub != null) l.SetData("addr", HostDirect.Pub);
                if (HostDirect.Lan != null) l.SetData("laddr", HostDirect.Lan);
                Log("host: lobby " + l.Id);
            }
        }
        catch (Exception ex) { Log("host: lobby failed (friends can still join by SteamID): " + ex.Message); }
        SteamFriends.SetRichPresence("status", "Hosting LARP-Together co-op");
        St.Set("state", "hosting");
        St.Set("steamid", SteamClient.SteamId.ToString());
        St.Set("name", SteamClient.Name);
        St.Set("msg", "Friends can join you with \"Join a Steam friend\"");
        St.Flush();
        Log("host: waiting for friends (direct " + (HostDirect.Pub ?? "unavailable") + ", Steam P2P)");

        var lastStatus = DateTime.MinValue; var lastPunch = DateTime.MinValue;
        while (!ShouldStop())
        {
            HostP2P.Pump();
            HostDirect.Pump();
            // гости из лобби, с которыми прямой связи ещё нет: стучимся к ним (открыть свой NAT навстречу)
            if (lobby.HasValue && (DateTime.Now - lastPunch).TotalMilliseconds > 250)
            {
                lastPunch = DateTime.Now;
                try
                {
                    var l = lobby.Value;
                    foreach (var m in l.Members)
                    {
                        if (m.Id == SteamClient.SteamId) continue;
                        HostDirect.Punch(m.Name, l.GetMemberData(m, "addr"), l.GetMemberData(m, "laddr"));
                    }
                }
                catch { }
            }
            if ((DateTime.Now - lastStatus).TotalSeconds > 1)
            {
                lastStatus = DateTime.Now;
                HostP2P.DropSilent(); HostDirect.DropSilent();
                var names = HostP2P.Peers.Values.Select(p => p.Name).Concat(HostDirect.Peers.Values.Select(p => p.Name)).ToList();
                St.Set("peers", names.Count.ToString());
                St.Set("peer_names", string.Join(", ", names));
                St.Flush();
            }
            Thread.Sleep(1);
        }
        Log("host: stopping");
        foreach (var p in HostP2P.Peers.Values) { p.Dispose(); try { SteamNetworking.CloseP2PSessionWithUser(p.Id); } catch { } }
        foreach (var p in HostDirect.Peers.Values) p.Dispose();
        lobby?.Leave();
        SteamFriends.ClearRichPresence();
        St.Set("state", "stopped"); St.Flush();
        return 0;
    }

    // ===================== гость =====================
    static async Task<int> Join(string target, int listen, string appid)
    {
        St.Set("state", "starting"); St.Set("mode", "join"); St.Set("port", listen.ToString()); St.Flush();
        if (!InitSteam(appid)) return 1;

        SteamId host = default;
        Lobby? hostLobby = null;
        if (ulong.TryParse(target, out var sid)) host = sid;
        // друг, который сейчас хостит (в его лобби стоит наша метка); ждём до 60 с - вдруг он ещё запускает
        var t0 = DateTime.Now;
        while (host.Value == 0 && !ShouldStop())
        {
            St.Set("state", "searching"); St.Set("msg", "Looking for a friend who hosts LARP-Together..."); St.Flush();
            var found = new List<(Friend f, SteamId h, Lobby l)>();
            foreach (var f in SteamFriends.GetFriends())
            {
                try
                {
                    var gi = f.GameInfo;
                    var lob = gi?.Lobby;
                    if (lob == null) continue;
                    var l = lob.Value;
                    // данные чужого лобби видны только после запроса
                    l.Refresh();
                    await Task.Delay(150);
                    if (l.GetData(LobbyKey) == "1" || f.IsPlayingThisGame)
                    {
                        var h = ulong.TryParse(l.GetData("host"), out var hv) && hv != 0 ? (SteamId)hv : l.Owner.Id;
                        if (h.Value == 0) h = f.Id;
                        found.Add((f, h, l));
                    }
                }
                catch { }
            }
            if (found.Count > 0)
            {
                var pick = found[0];
                if (found.Count > 1)
                    Log("join: several friends host (" + string.Join(", ", found.Select(x => x.f.Name)) + "), taking " + pick.f.Name);
                host = pick.h; hostLobby = pick.l;
                St.Set("friend", pick.f.Name);
                Log($"join: host {pick.f.Name} ({host}), lobby {pick.l.Id}");
                break;
            }
            if ((DateTime.Now - t0).TotalSeconds > 60)
            {
                St.Set("state", "error"); St.Set("msg", "No friend is hosting LARP-Together right now"); St.Flush();
                return 1;
            }
            await Task.Delay(2000);
        }
        if (ShouldStop()) return 0;

        St.Set("state", "connecting"); St.Set("msg", "Connecting..."); St.Flush();
        using var udp = BindLocal(listen);
        Guest.Udp = udp;
        _ = Task.Run(() => Guest.GameLoop(udp));
        Log($"join: game should connect to 127.0.0.1:{listen}");

        // прямой путь: свой внешний адрес (STUN) - в лобби хоста, его адрес - оттуда же; стучимся друг к другу
        bool direct = false;
        if (hostLobby.HasValue)
        {
            GuestDirect.Start();
            try
            {
                var joined = await SteamMatchmaking.JoinLobbyAsync(hostLobby.Value.Id);
                if (joined.HasValue)
                {
                    var l = joined.Value;
                    if (GuestDirect.Pub != null) l.SetMemberData("addr", GuestDirect.Pub);
                    if (GuestDirect.Lan != null) l.SetMemberData("laddr", GuestDirect.Lan);
                    var ha = l.GetData("addr"); var hl = l.GetData("laddr");
                    Log($"join: in the host's lobby; host direct {ha} / lan {hl}, mine {GuestDirect.Pub} / {GuestDirect.Lan}");
                    direct = GuestDirect.SetTargets(ha, hl);
                    hostLobby = l;
                }
                else Log("join: couldn't join the host's lobby - direct path off");
            }
            catch (Exception ex) { Log("join: lobby join failed: " + ex.Message); }
        }

        string mode = direct ? "direct" : "steam";
        if (!direct) { P2P.Setup(); Log($"join: connecting to {host} over Steam P2P (app {St.Get("app")})"); }
        else Log("join: punching through NAT to the host...");
        GuestP2P.Host = host;
        var lastStatus = DateTime.MinValue; var lastHello = DateTime.MinValue; var started = DateTime.Now; var modeAt = DateTime.Now;
        bool wasUp = false;
        while (!ShouldStop())
        {
            bool up;
            if (mode == "direct") { GuestDirect.Pump(); up = GuestDirect.IsUp; }
            else { GuestP2P.Pump(); up = GuestP2P.IsUp; }
            // «привет» хосту: пока не ответил - часто, потом раз в 2 с (держит NAT открытым и меряет пинг)
            if ((DateTime.Now - lastHello).TotalMilliseconds > (up ? 2000 : (mode == "direct" ? 250 : 1000)))
            {
                lastHello = DateTime.Now;
                if (mode == "direct") GuestDirect.Hello(); else GuestP2P.Hello();
            }
            // прямой путь не пробился за 20 с - через Steam
            if (mode == "direct" && !GuestDirect.EverUp && (DateTime.Now - modeAt).TotalSeconds > 20)
            {
                mode = "steam"; modeAt = DateTime.Now;
                P2P.Setup();
                Log($"join: direct path failed (NAT), trying Steam P2P to {host}");
            }
            if (up != wasUp)
            {
                wasUp = up;
                Log(up ? $"join: host answered - connected ({mode})" : "join: host stopped answering");
            }
            if ((DateTime.Now - lastStatus).TotalSeconds > 1)
            {
                lastStatus = DateTime.Now;
                bool everUp = GuestDirect.EverUp || GuestP2P.EverUp;
                if (up)
                {
                    St.Set("state", "ready"); St.Set("via", mode);
                    St.Set("ping", (mode == "direct" ? GuestDirect.PingMs : GuestP2P.PingMs).ToString());
                    St.Set("msg", "Connected to " + (St.Get("friend") ?? "host") + (mode == "direct" ? " directly" : " through Steam"));
                }
                else if (!everUp && mode == "steam" && (DateTime.Now - modeAt).TotalSeconds > 30)
                {
                    St.Set("state", "error");
                    St.Set("msg", "Can't reach " + (St.Get("friend") ?? "the host") + (P2P.LastError != null ? " (" + P2P.LastError + ")" : ""));
                    St.Flush(); Log("join: no answer from the host, giving up; last error " + (P2P.LastError ?? "none"));
                    break;
                }
                else if (everUp) { St.Set("state", "error"); St.Set("msg", "Lost the host, trying again..."); }
                St.Flush();
            }
            Thread.Sleep(1);
        }
        try { SteamNetworking.CloseP2PSessionWithUser(host); } catch { }
        hostLobby?.Leave();
        St.Set("state", "stopped"); St.Flush();
        return 0;
    }

    // порт может быть ещё занят только что вышедшим мостом - подождать до 8 с
    static UdpClient BindLocal(int port)
    {
        for (int i = 0; ; i++)
        {
            try { return new UdpClient(new IPEndPoint(IPAddress.Loopback, port)); }
            catch (SocketException) when (i < 40) { Thread.Sleep(200); }
        }
    }

    // прямой путь целиком (хост и гость в одном процессе, адреса - напрямую, без лобби Steam)
    static int DirectTest(int gamePort, int listen)
    {
        HostDirect.GamePort = gamePort; HostDirect.Start();
        using var udp = BindLocal(listen); Guest.Udp = udp;
        _ = Task.Run(() => Guest.GameLoop(udp));
        GuestDirect.Start();
        GuestDirect.SetTargets(null, HostDirect.Lan);
        St.Set("state", "ready"); St.Set("mode", "directtest"); St.Set("port", listen.ToString()); St.Flush();
        Log($"directtest: host {HostDirect.Lan}, guest {GuestDirect.Lan}; game joins 127.0.0.1:{listen}");
        var lastHello = DateTime.MinValue; var lastPunch = DateTime.MinValue; bool was = false;
        while (!ShouldStop())
        {
            GuestDirect.Pump();
            if ((DateTime.Now - lastPunch).TotalMilliseconds > 250) { lastPunch = DateTime.Now; HostDirect.Punch("guest", null, GuestDirect.Lan); }
            if ((DateTime.Now - lastHello).TotalMilliseconds > (GuestDirect.IsUp ? 2000 : 250)) { lastHello = DateTime.Now; GuestDirect.Hello(); }
            if (GuestDirect.IsUp != was) { was = GuestDirect.IsUp; Log("directtest: " + (was ? "up, ping " + GuestDirect.PingMs + " ms" : "down")); }
            Thread.Sleep(1);
        }
        return 0;
    }

    // ===================== проверка без Steam =====================
    // Та же логика ретрансляции (по сокету на гостя у хоста, один слушающий сокет у гостя), только вместо
    // соединения Steam - очередь в памяти. Две копии игры на одном ПК: гость join 127.0.0.1:<listen>.
    static int SelfTest(int gamePort, int listen)
    {
        St.Set("state", "ready"); St.Set("mode", "selftest"); St.Set("port", listen.ToString()); St.Flush();
        using var guestSide = BindLocal(listen);
        using var hostSide = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint? game = null;
        var gameHost = new IPEndPoint(IPAddress.Loopback, gamePort);
        long up = 0, down = 0;
        _ = Task.Run(() =>
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (!Quit) { try { var d = guestSide.Receive(ref ep); game = ep; hostSide.Send(d, d.Length, gameHost); Interlocked.Add(ref up, d.Length); } catch { } }
        });
        _ = Task.Run(() =>
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (!Quit) { try { var d = hostSide.Receive(ref ep); if (game != null) guestSide.Send(d, d.Length, game); Interlocked.Add(ref down, d.Length); } catch { } }
        });
        Log($"selftest: 127.0.0.1:{listen} <-> 127.0.0.1:{gamePort}");
        var last = DateTime.Now;
        while (!ShouldStop())
        {
            Thread.Sleep(200);
            if ((DateTime.Now - last).TotalSeconds >= 5)
            {
                last = DateTime.Now;
                Log($"selftest: up {Interlocked.Read(ref up) / 1024} KB, down {Interlocked.Read(ref down) / 1024} KB");
                St.Set("up_kb", (Interlocked.Read(ref up) / 1024).ToString()); St.Set("down_kb", (Interlocked.Read(ref down) / 1024).ToString()); St.Flush();
            }
        }
        Quit = true;
        return 0;
    }
}

// ===================== Steam P2P (ISteamNetworking) =====================
// Канал 0 - пакеты игры, канал 1 - служебные «hello/hi» (кто подключился, пинг). Классический Steam P2P:
// сессия поднимается сама при первом пакете, Steam сам выбирает прямую связь или ретрансляцию Valve.
// (Новый SteamNetworkingSockets из библиотеки 2020 года до хоста не доходил: ConnectRelay -> Misc_Timeout,
// а слушающий сокет хоста не получал ни одного запроса.)
static class P2P
{
    public static volatile string? LastError;
    static bool setup;
    public static void Setup()
    {
        if (setup) return; setup = true;
        SteamNetworking.OnP2PSessionRequest += id =>
        {
            // принимаем только друзей в Steam: SteamID публичен, иначе подключиться мог бы любой
            bool friend = false;
            try { friend = new Friend(id).IsFriend; } catch { }
            if (!friend) { Program.Log("p2p: session request from " + id + " - not a friend, ignored"); return; }
            Program.Log("p2p: session request from " + id + " - accepted");
            SteamNetworking.AcceptP2PSessionWithUser(id);
        };
        SteamNetworking.OnP2PConnectionFailed += (id, err) =>
        {
            LastError = err.ToString();
            Program.Log("p2p: connection with " + id + " failed: " + err);
        };
    }
    // ненадёжный пакет Steam P2P - не больше 1200 байт; крупный (редкость у UE) - надёжным, иначе пропадёт молча
    public static void Send(SteamId to, byte[] d, int ch) =>
        SteamNetworking.SendP2PPacket(to, d, d.Length, ch, d.Length > 1200 ? P2PSend.Reliable : P2PSend.Unreliable);
}

// хост: по UDP-сокету на каждого гостя (для игры это разные клиенты)
sealed class Peer : IDisposable
{
    public readonly SteamId Id;
    public readonly string Name;
    public readonly UdpClient Udp;
    public readonly ConcurrentQueue<byte[]> ToSteam = new();
    public DateTime LastSeen = DateTime.Now;
    volatile bool closed;
    public Peer(SteamId id, string name, int gamePort)
    {
        Id = id; Name = name;
        Udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Udp.Connect(IPAddress.Loopback, gamePort);
        new Thread(() =>
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (!closed)
            {
                try { ToSteam.Enqueue(Udp.Receive(ref ep)); }
                catch { if (closed) break; }
            }
        }) { IsBackground = true, Name = "udp " + name }.Start();
    }
    public void Dispose() { closed = true; try { Udp.Close(); } catch { } }
}

static class HostP2P
{
    public static int GamePort = 7777;
    public static readonly ConcurrentDictionary<ulong, Peer> Peers = new();
    static readonly byte[] Hi = Encoding.ASCII.GetBytes("hi");

    public const int MaxGuests = 4;
    static Peer? PeerOf(SteamId id)
    {
        if (Peers.TryGetValue(id.Value, out var p)) return p;
        bool friend = false;
        try { friend = new Friend(id).IsFriend; } catch { }
        if (!friend || Peers.Count + HostDirect.Peers.Count >= MaxGuests) return null;
        string name = id.ToString();
        try { name = new Friend(id).Name; } catch { }
        p = new Peer(id, name, GamePort);
        Peers[id.Value] = p;
        Program.Log($"host: {name} connected");
        return p;
    }
    public static void Pump()
    {
        // служебное: «hello» -> ответить «hi»
        while (SteamNetworking.IsP2PPacketAvailable(1))
        {
            var pk = SteamNetworking.ReadP2PPacket(1);
            if (!pk.HasValue) break;
            var p = PeerOf(pk.Value.SteamId); if (p == null) continue;
            p.LastSeen = DateTime.Now;
            P2P.Send(p.Id, Hi, 1);
        }
        // игра гостя -> наша игра
        int n = 0;
        while (n++ < 512 && SteamNetworking.IsP2PPacketAvailable(0))
        {
            var pk = SteamNetworking.ReadP2PPacket(0);
            if (!pk.HasValue) break;
            var p = PeerOf(pk.Value.SteamId); if (p == null) continue;
            p.LastSeen = DateTime.Now;
            try { p.Udp.Send(pk.Value.Data, pk.Value.Data.Length); } catch { }
        }
        // наша игра -> гостям
        foreach (var p in Peers.Values)
            while (p.ToSteam.TryDequeue(out var d)) P2P.Send(p.Id, d, 0);
    }
    // гость молчит 30 с - ушёл
    public static void DropSilent()
    {
        foreach (var kv in Peers)
            if ((DateTime.Now - kv.Value.LastSeen).TotalSeconds > 30 && Peers.TryRemove(kv.Key, out var p))
            {
                p.Dispose();
                try { SteamNetworking.CloseP2PSessionWithUser(p.Id); } catch { }
                Program.Log($"host: {p.Name} left");
            }
    }
}

// гость: сокет, к которому подключается игра (127.0.0.1:7778); пакеты игры - в очередь, её берёт активный путь
static class Guest
{
    public static UdpClient? Udp;
    public static volatile IPEndPoint? Game;
    public static readonly ConcurrentQueue<byte[]> FromGame = new();
    public static void GameLoop(UdpClient udp)
    {
        var ep = new IPEndPoint(IPAddress.Any, 0);
        while (!Program.Quit)
        {
            try { var d = udp.Receive(ref ep); Game = new IPEndPoint(ep.Address, ep.Port); FromGame.Enqueue(d); }
            catch { }
        }
    }
    public static void ToGame(byte[] d, int off)
    {
        var g = Game; if (g == null || Udp == null) return;
        try { if (off == 0) Udp.Send(d, d.Length, g); else Udp.Send(d[off..], d.Length - off, g); } catch { }
    }
}

// гость через Steam P2P
static class GuestP2P
{
    public static SteamId Host;
    public static DateTime LastHi = DateTime.MinValue, HelloAt = DateTime.MinValue;
    public static bool EverUp;
    public static int PingMs;
    public static bool IsUp => (DateTime.Now - LastHi).TotalSeconds < 10;
    static readonly byte[] HelloBytes = Encoding.ASCII.GetBytes("hello");

    public static void Hello() { HelloAt = DateTime.Now; P2P.Send(Host, HelloBytes, 1); }
    public static void Pump()
    {
        while (SteamNetworking.IsP2PPacketAvailable(1))
        {
            var pk = SteamNetworking.ReadP2PPacket(1);
            if (!pk.HasValue) break;
            if (pk.Value.SteamId.Value != Host.Value) continue;
            LastHi = DateTime.Now; EverUp = true;
            PingMs = (int)(DateTime.Now - HelloAt).TotalMilliseconds;
        }
        int n = 0;
        while (n++ < 512 && SteamNetworking.IsP2PPacketAvailable(0))
        {
            var pk = SteamNetworking.ReadP2PPacket(0);
            if (!pk.HasValue) break;
            Guest.ToGame(pk.Value.Data, 0);
        }
        while (Guest.FromGame.TryDequeue(out var d)) P2P.Send(Host, d, 0);
    }
}

// ===================== прямой путь: пробивание NAT =====================
// Один UDP-сокет на весь мост. Свой внешний адрес - у STUN-сервера (тот же сокет: роутер запоминает именно
// это соответствие порта). Адреса - через лобби Steam. Оба стучатся друг к другу: роутер, увидев исходящий
// пакет на адрес друга, пропускает пакеты оттуда. Первый байт: 0 - пакет игры, 1 - «привет», 2 - «ответ».
static class Net
{
    public static IPEndPoint? Parse(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var i = s.LastIndexOf(':'); if (i < 0) return null;
        return IPAddress.TryParse(s[..i], out var ip) && int.TryParse(s[(i + 1)..], out var port) ? new IPEndPoint(ip, port) : null;
    }
    public static byte[] Wrap(byte kind, byte[] d)
    {
        var b = new byte[d.Length + 1]; b[0] = kind; Buffer.BlockCopy(d, 0, b, 1, d.Length); return b;
    }
    // адрес этого ПК в домашней сети (для игры двух ПК за одним роутером)
    public static string? LanIp()
    {
        try { using var s = new System.Net.Sockets.Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); s.Connect("8.8.8.8", 53); return ((IPEndPoint)s.LocalEndPoint!).Address.ToString(); }
        catch { return null; }
    }
}

static class Stun
{
    static readonly (string host, int port)[] Servers = { ("stun.l.google.com", 19302), ("stun1.l.google.com", 19302), ("stun.cloudflare.com", 3478) };
    // внешний адрес сокета; два ответа с разными портами = «симметричный» NAT (пробить почти нельзя)
    public static IPEndPoint? Query(UdpClient sock)
    {
        IPEndPoint? first = null;
        foreach (var (h, p) in Servers)
        {
            var r = One(sock, h, p);
            if (r == null) continue;
            if (first == null) { first = r; Program.Log($"stun: {h} says we are {r}"); }
            else
            {
                if (r.Port != first.Port) Program.Log($"stun: {h} says {r} - symmetric NAT, direct path may fail");
                else Program.Log($"stun: {h} agrees ({r})");
                break;
            }
        }
        return first;
    }
    static IPEndPoint? One(UdpClient sock, string host, int port)
    {
        try
        {
            var addr = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (addr == null) return null;
            var req = new byte[20];
            req[1] = 0x01;                                                   // Binding Request
            req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;      // magic cookie
            Random.Shared.NextBytes(req.AsSpan(8, 12));
            var to = new IPEndPoint(addr, port);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                sock.Send(req, req.Length, to);
                var until = DateTime.Now.AddMilliseconds(700);
                while (DateTime.Now < until)
                {
                    if (sock.Available == 0) { Thread.Sleep(10); continue; }
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    var resp = sock.Receive(ref ep);
                    if (resp.Length < 20 || resp[0] != 0x01 || resp[1] != 0x01) continue;
                    if (!resp.AsSpan(8, 12).SequenceEqual(req.AsSpan(8, 12))) continue;
                    int i = 20;
                    while (i + 4 <= resp.Length)
                    {
                        int type = (resp[i] << 8) | resp[i + 1], len = (resp[i + 2] << 8) | resp[i + 3];
                        if ((type == 0x0020 || type == 0x0001) && len >= 8 && resp[i + 5] == 0x01)
                        {
                            int pt = (resp[i + 6] << 8) | resp[i + 7];
                            var ip = new byte[] { resp[i + 8], resp[i + 9], resp[i + 10], resp[i + 11] };
                            if (type == 0x0020) { pt ^= 0x2112; ip[0] ^= 0x21; ip[1] ^= 0x12; ip[2] ^= 0xA4; ip[3] ^= 0x42; }
                            return new IPEndPoint(new IPAddress(ip), pt);
                        }
                        i += 4 + len + ((4 - len % 4) % 4);
                    }
                }
            }
        }
        catch (Exception ex) { Program.Log($"stun: {host} failed: {ex.Message}"); }
        return null;
    }
}

// общий для хоста и гостя: сокет, STUN, адреса
static class DirectSock
{
    public static UdpClient Open(out string? pub, out string? lan)
    {
        var s = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        // Windows: ответ ICMP «порт закрыт» иначе роняет Receive с исключением (у пробивания это обычное дело)
        try { s.Client.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch { }
        var e = Stun.Query(s);
        pub = e?.ToString();
        var ip = Net.LanIp();
        lan = ip != null ? ip + ":" + ((IPEndPoint)s.Client.LocalEndPoint!).Port : null;
        if (pub == null) Program.Log("stun: no answer - direct path off (Steam P2P only)");
        return s;
    }
}

// хост: по одному «гостю» на адрес; для игры каждый - свой клиент (свой локальный сокет к 127.0.0.1:7777)
sealed class DirectPeer : IDisposable
{
    public readonly IPEndPoint Ep;
    public readonly string Name;
    public readonly UdpClient Udp;
    public DateTime LastSeen = DateTime.Now;
    volatile bool closed;
    public DirectPeer(IPEndPoint ep, string name, int gamePort, UdpClient tunnel)
    {
        Ep = ep; Name = name;
        Udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Udp.Connect(IPAddress.Loopback, gamePort);
        new Thread(() =>
        {
            var from = new IPEndPoint(IPAddress.Any, 0);
            while (!closed)
            {
                try { var d = Udp.Receive(ref from); tunnel.Send(Net.Wrap(0, d), d.Length + 1, Ep); }
                catch { if (closed) break; }
            }
        }) { IsBackground = true, Name = "direct " + name }.Start();
    }
    public void Dispose() { closed = true; try { Udp.Close(); } catch { } }
}

static class HostDirect
{
    public static int GamePort = 7777;
    public static string? Pub, Lan;
    public static readonly ConcurrentDictionary<string, DirectPeer> Peers = new();
    static UdpClient? sock;
    static readonly ConcurrentDictionary<string, string> names = new();   // адрес -> имя в Steam (из лобби)
    static readonly byte[] Hi = { 2 }, HelloB = { 1 };

    public static void Start()
    {
        sock = DirectSock.Open(out Pub, out Lan);
        if (Pub == null && Lan == null) return;
        new Thread(() =>
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (!Program.Quit)
            {
                try
                {
                    var d = sock.Receive(ref ep);
                    if (d.Length == 0) continue;
                    var key = ep.ToString();
                    if (d[0] == 1)
                    {
                        // «привет»: гость достучался - ответить и завести ему подключение к игре. Только с адресов
                        // друзей, вошедших в лобби Steam (их адреса - из данных участников); чужие - молча мимо
                        if (!Peers.ContainsKey(key))
                        {
                            if (!Allowed(ep) || Peers.Count + HostP2P.Peers.Count >= HostP2P.MaxGuests) continue;
                            var nm = names.TryGetValue(key, out var n) ? n : key;
                            Peers[key] = new DirectPeer(new IPEndPoint(ep.Address, ep.Port), nm, GamePort, sock);
                            Program.Log($"host: {nm} connected directly ({key})");
                        }
                        Peers[key].LastSeen = DateTime.Now;
                        sock.Send(Hi, 1, ep);
                    }
                    else if (d[0] == 0 && Peers.TryGetValue(key, out var p))
                    {
                        p.LastSeen = DateTime.Now;
                        try { p.Udp.Send(d[1..], d.Length - 1); } catch { }
                    }
                }
                catch { if (Program.Quit) break; }
            }
        }) { IsBackground = true, Name = "direct host" }.Start();
    }
    // разрешено: адрес из лобби или тот же IP (некоторые роутеры меняют порт)
    static readonly ConcurrentDictionary<string, bool> allowedIps = new();
    static bool Allowed(IPEndPoint ep) => names.ContainsKey(ep.ToString()) || allowedIps.ContainsKey(ep.Address.ToString());
    // гость из лобби: стучимся на его адреса, пока он не на связи (открывает наш NAT навстречу ему)
    public static void Punch(string name, string? addr, string? laddr)
    {
        if (sock == null) return;
        foreach (var a in new[] { addr, laddr })
        {
            var ep = Net.Parse(a); if (ep == null) continue;
            names[ep.ToString()] = name;
            allowedIps[ep.Address.ToString()] = true;
            if (Peers.ContainsKey(ep.ToString())) continue;
            try { sock.Send(HelloB, 1, ep); } catch { }
        }
    }
    public static void Pump() { }
    public static void DropSilent()
    {
        foreach (var kv in Peers)
            if ((DateTime.Now - kv.Value.LastSeen).TotalSeconds > 30 && Peers.TryRemove(kv.Key, out var p))
            { p.Dispose(); Program.Log($"host: {p.Name} left (direct)"); }
    }
}

static class GuestDirect
{
    public static string? Pub, Lan;
    public static DateTime LastHi = DateTime.MinValue, HelloAt = DateTime.MinValue;
    public static bool EverUp;
    public static int PingMs;
    public static bool IsUp => (DateTime.Now - LastHi).TotalSeconds < 10;
    static UdpClient? sock;
    static volatile IPEndPoint? host;
    static readonly List<IPEndPoint> targets = new();
    static readonly byte[] HelloB = { 1 };

    public static void Start()
    {
        sock = DirectSock.Open(out Pub, out Lan);
        new Thread(() =>
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (!Program.Quit)
            {
                try
                {
                    var d = sock.Receive(ref ep);
                    if (d.Length == 0) continue;
                    // только хост: его адреса из лобби (или тот же IP с другим портом)
                    var hh = host;
                    bool fromHost = hh != null ? hh.Equals(ep) : targets.Any(t => t.Address.Equals(ep.Address));
                    if (!fromHost) continue;
                    if (d[0] == 2)
                    {
                        if (host == null) Program.Log($"join: host answered from {ep}");
                        host = new IPEndPoint(ep.Address, ep.Port);
                        LastHi = DateTime.Now; EverUp = true;
                        PingMs = (int)(DateTime.Now - HelloAt).TotalMilliseconds;
                    }
                    else if (d[0] == 1) { try { sock.Send(new byte[] { 2 }, 1, ep); } catch { } }   // хост стучится - ответить
                    else if (d[0] == 0) Guest.ToGame(d, 1);
                }
                catch { if (Program.Quit) break; }
            }
        }) { IsBackground = true, Name = "direct guest" }.Start();
    }
    public static bool SetTargets(string? addr, string? laddr)
    {
        foreach (var a in new[] { addr, laddr }) { var ep = Net.Parse(a); if (ep != null) targets.Add(ep); }
        return sock != null && targets.Count > 0;
    }
    public static void Hello()
    {
        if (sock == null) return;
        HelloAt = DateTime.Now;
        var h = host;
        if (h != null) { try { sock.Send(HelloB, 1, h); } catch { } return; }
        foreach (var t in targets) { try { sock.Send(HelloB, 1, t); } catch { } }
    }
    public static void Pump()
    {
        var h = host; if (sock == null || h == null) return;
        while (Guest.FromGame.TryDequeue(out var d)) { try { sock.Send(Net.Wrap(0, d), d.Length + 1, h); } catch { } }
    }
}

// ===================== файл статуса =====================
sealed class Status
{
    readonly string path;
    readonly Dictionary<string, string> kv = new();
    public string StopFile => Path.Combine(Path.GetDirectoryName(path) ?? ".", "bridge_stop");
    public string OwnerFile => Path.Combine(Path.GetDirectoryName(path) ?? ".", "bridge_owner");
    public Status(string p) { path = p; }
    public void Set(string k, string v) { lock (kv) kv[k] = v.Replace('\n', ' '); }
    public string? Get(string k) { lock (kv) return kv.TryGetValue(k, out var v) ? v : null; }
    public void Flush()
    {
        var sb = new StringBuilder();
        lock (kv) foreach (var (k, v) in kv) sb.Append(k).Append('=').Append(v).Append('\n');
        sb.Append("time=").Append(DateTimeOffset.Now.ToUnixTimeSeconds()).Append('\n');
        try { var tmp = path + ".tmp"; File.WriteAllText(tmp, sb.ToString()); File.Move(tmp, path, true); } catch { }
    }
}
