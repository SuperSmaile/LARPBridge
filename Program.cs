// LARPBridge - Steam-мост для «Osta | LARP-Together».
// В Osta нет Steam-сети (только UDP-драйвер UE на порту 7777). Мост пересылает UDP-пакеты игры другу:
//   хост:  друзья подключаются к мосту -> мост шлёт их пакеты игре на 127.0.0.1:7777
//          (у каждого гостя свой локальный UDP-сокет - для игры это разные клиенты)
//   гость: мост слушает 127.0.0.1:7778, игра подключается туда (open 127.0.0.1:7778) -> пакеты идут хосту
// Два пути, гость пробует оба сразу и берёт тот, что ответил первым:
//   напрямую - UDP с пробиванием NAT (адреса через лобби Steam) + проброс порта на роутере по UPnP;
//   через Steam - ISteamNetworkingMessages (ретрансляция Valve, SDR).
// Друг находится сам: хост создаёт лобби Steam «только для друзей»; мост гостя ищет среди друзей того,
// кто сейчас в таком лобби (или берёт SteamID из командной строки).
//
//   LARPBridge host  [--game-port 7777] [--status <файл>]
//   LARPBridge join  [steamid|auto] [--listen 7778] [--status <файл>]
//   LARPBridge check                 - самопроверка: Steam, ретрансляция Valve, внешний адрес, UPnP (пишет в bridge.log)
//   LARPBridge selftest [--game-port 7777] [--listen 7778]   - тот же ретранслятор без Steam (проверка проводки)
// Состояние - в файл статуса (строки ключ=значение), его читает мод.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Steamworks;

namespace LARPBridge;

static class Program
{
    public const uint SpacewarAppId = 480;   // тестовый AppID Valve: ретрансляция для P2P у него включена
    public const string LobbyKey = "larp_together";
    public const int HostDirectPort = 7779;  // прямой путь хоста (его можно пробросить на роутере вручную)
    public const int GuestDirectPort = 7780;

    public static Status St = null!;
    public static volatile bool Quit;
    static int parentPid;
    static string? heartbeat;
    static string? instance;   // номер этого запуска; мод пишет номер текущего в bridge_owner - чужой номер = выйти
    static readonly DateTime started = DateTime.Now;
    static bool steamUp;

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
        Log("LARPBridge " + Version + " " + string.Join(' ', args));
        try
        {
            switch (mode)
            {
                case "host": return Host(gamePort, Opt("--appid", ""));
                case "join": return Join(args.Length > 1 && !args[1].StartsWith("--") ? args[1] : "auto", listen, Opt("--appid", ""));
                case "check": return Check(Opt("--appid", ""));
                case "selftest": return SelfTest(gamePort, listen);
                case "stun":
                    {
                        // проверка: внешний адрес и тип NAT этого ПК (Steam не нужен)
                        using var s = DirectSock.Open(0, out var pub, out var lan);
                        Log($"stun: public {pub ?? "none"}, lan {lan ?? "none"}");
                        St.Set("pub", pub ?? ""); St.Set("lan", lan ?? ""); St.Flush();
                        return pub != null ? 0 : 1;
                    }
                case "directtest": return DirectTest(gamePort, listen);
                default:
                    Console.WriteLine("usage: LARPBridge host | join [steamid|auto] | check | selftest");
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
            Quit = true;
            Upnp.Unmap();
            if (steamUp) { try { SteamAPI.Shutdown(); } catch { } }
        }
    }

    public const string Version = "2.0";

    static readonly object logLock = new();
    public static void Log(string s)
    {
        var line = DateTime.Now.ToString("HH:mm:ss ") + s;
        lock (logLock)
        {
            Console.WriteLine(line);
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "bridge.log"), line + Environment.NewLine); } catch { }
        }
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

    // обработчики Steam (лобби, запросы соединений) вызываются только отсюда - из главного потока
    public static void Pump() { if (steamUp) SteamAPI.RunCallbacks(); }
    // ждать, пока done() не станет true, обслуживая Steam
    static bool WaitFor(Func<bool> done, double seconds)
    {
        var until = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < until && !ShouldStop())
        {
            Pump();
            if (done()) return true;
            Thread.Sleep(20);
        }
        return done();
    }

    static bool InitSteam(string appidOpt, bool waitRelay = true)
    {
        uint id = uint.TryParse(appidOpt, out var forced) ? forced : SpacewarAppId;
        // мост запускает игра - он наследует её SteamAppId (Osta); Steam должен видеть мост как отдельное приложение
        Environment.SetEnvironmentVariable("SteamAppId", id.ToString());
        Environment.SetEnvironmentVariable("SteamGameId", id.ToString());
        ESteamAPIInitResult r; string err;
        try { r = SteamAPI.InitEx(out err); }
        catch (Exception ex) { r = ESteamAPIInitResult.k_ESteamAPIInitResult_FailedGeneric; err = ex.Message; }
        if (r != ESteamAPIInitResult.k_ESteamAPIInitResult_OK)
        {
            Log($"steam: init failed ({r}): {err}");
            St.Set("state", "steam_error");
            St.Set("msg", "Steam is not running or not logged in");
            St.Flush();
            return false;
        }
        steamUp = true;
        uint real = SteamUtils.GetAppID().m_AppId;
        Log($"steam: ok as {SteamFriends.GetPersonaName()} ({SteamUser.GetSteamID()}), app {real}" + (real != id ? $" (asked for {id}!)" : ""));
        St.Set("app", real.ToString());
        SteamDebug.Hook();
        SteamNetworkingUtils.InitRelayNetworkAccess();
        if (waitRelay) WaitRelay();
        return true;
    }
    // без готовой сети ретрансляции и подписи Steam соединение уходит в таймаут
    static void WaitRelay()
    {
        WaitFor(() => RelayStatus(out _) == ESteamNetworkingAvailability.k_ESteamNetworkingAvailability_Current
                   && AuthStatus(out _) == ESteamNetworkingAvailability.k_ESteamNetworkingAvailability_Current, 20);
        var rs = RelayStatus(out var rmsg); var au = AuthStatus(out var amsg);
        Log($"steam: relay network {Short(rs)} ({rmsg}); auth {Short(au)} ({amsg})");
        St.Set("relay", Short(rs)); St.Set("auth", Short(au));
    }
    public static ESteamNetworkingAvailability RelayStatus(out string msg)
    {
        var a = SteamNetworkingUtils.GetRelayNetworkStatus(out var st); msg = st.m_debugMsg ?? ""; return a;
    }
    public static ESteamNetworkingAvailability AuthStatus(out string msg)
    {
        var a = SteamNetworkingSockets.GetAuthenticationStatus(out var st); msg = st.m_debugMsg ?? ""; return a;
    }
    static string Short(ESteamNetworkingAvailability a) => a.ToString().Replace("k_ESteamNetworkingAvailability_", "");

    public static bool IsFriend(CSteamID id)
    {
        try { return SteamFriends.GetFriendRelationship(id) == EFriendRelationship.k_EFriendRelationshipFriend; } catch { return false; }
    }
    public static string NameOf(CSteamID id)
    {
        try { var n = SteamFriends.GetFriendPersonaName(id); return string.IsNullOrEmpty(n) ? id.ToString() : n; } catch { return id.ToString(); }
    }

    // ===================== самопроверка =====================
    static int Check(string appid)
    {
        St.Set("state", "checking"); St.Set("mode", "check"); St.Flush();
        bool steam = InitSteam(appid);
        using var s = DirectSock.Open(0, out var pub, out var lan);
        var up = Upnp.Map(((IPEndPoint)s.Client.LocalEndPoint!).Port, lan, pub);
        Log($"check: steam {(steam ? "ok" : "FAILED")}, public {pub ?? "none"}, lan {lan ?? "none"}, upnp {up ?? "none"}");
        St.Set("state", "done"); St.Set("pub", pub ?? ""); St.Set("upnp", up ?? ""); St.Flush();
        return steam ? 0 : 1;
    }

    // ===================== хост =====================
    // Слушает сразу двумя способами: напрямую (пробивание NAT + UPnP, адреса - через лобби Steam) и через Steam.
    static int Host(int gamePort, string appid)
    {
        St.Set("state", "starting"); St.Set("mode", "host"); St.Flush();
        if (!InitSteam(appid)) return 1;
        HostP2P.GamePort = gamePort; HostDirect.GamePort = gamePort;
        P2P.Setup();
        HostDirect.Start();

        CSteamID lobby = CSteamID.Nil;
        LobbyCreated_t? created = null;
        var cr = CallResult<LobbyCreated_t>.Create((r, fail) => { if (!fail) created = r; });
        cr.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 8));
        WaitFor(() => created.HasValue, 15);
        if (created.HasValue && created.Value.m_eResult == EResult.k_EResultOK)
        {
            lobby = new CSteamID(created.Value.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyJoinable(lobby, true);
            SteamMatchmaking.SetLobbyData(lobby, LobbyKey, "1");
            SteamMatchmaking.SetLobbyData(lobby, "host", SteamUser.GetSteamID().ToString());
            SteamMatchmaking.SetLobbyData(lobby, "ver", Version);
            foreach (var (k, v) in HostDirect.Addrs()) SteamMatchmaking.SetLobbyData(lobby, k, v);
            Log("host: lobby " + lobby);
        }
        else Log("host: lobby failed (" + (created.HasValue ? created.Value.m_eResult.ToString() : "no answer") + ") - friends can still join by SteamID");
        SteamFriends.SetRichPresence("status", "Hosting LARP-Together co-op");
        St.Set("state", "hosting");
        St.Set("steamid", SteamUser.GetSteamID().ToString());
        St.Set("name", SteamFriends.GetPersonaName());
        St.Set("msg", "Friends can join you with \"Join a Steam friend\"");
        St.Flush();
        Log("host: waiting for friends (direct " + string.Join(" / ", HostDirect.Addrs().Select(a => a.Item2)) + ", Steam)");

        var lastStatus = DateTime.MinValue; var lastPunch = DateTime.MinValue;
        var seen = new HashSet<string>();
        while (!ShouldStop())
        {
            Pump();
            HostP2P.Pump();
            // гости из лобби, с которыми прямой связи ещё нет: стучимся к ним (открыть свой NAT навстречу)
            if (lobby.IsValid() && (DateTime.Now - lastPunch).TotalMilliseconds > 250)
            {
                lastPunch = DateTime.Now;
                try
                {
                    int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
                    for (int i = 0; i < n; i++)
                    {
                        var m = SteamMatchmaking.GetLobbyMemberByIndex(lobby, i);
                        if (m == SteamUser.GetSteamID()) continue;
                        string? Md(string k) { var v = SteamMatchmaking.GetLobbyMemberData(lobby, m, k); return string.IsNullOrEmpty(v) ? null : v; }
                        var name = NameOf(m);
                        var addrs = new[] { Md("addr"), Md("uaddr"), Md("laddr") };
                        var key = m + "|" + string.Join(",", addrs);
                        if (seen.Add(key)) Log($"host: {name} is in the lobby, knocking at {string.Join(" / ", addrs.Select(a => a ?? "-"))}");
                        HostDirect.Punch(name, addrs);
                    }
                }
                catch (Exception ex) { Log("host: lobby members: " + ex.Message); }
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
        foreach (var p in HostP2P.Peers.Values) { p.Dispose(); P2P.Close(p.Id); }
        foreach (var p in HostDirect.Peers.Values) p.Dispose();
        if (lobby.IsValid()) SteamMatchmaking.LeaveLobby(lobby);
        SteamFriends.ClearRichPresence();
        St.Set("state", "stopped"); St.Flush();
        return 0;
    }

    // ===================== гость =====================
    static int Join(string target, int listen, string appid)
    {
        St.Set("state", "starting"); St.Set("mode", "join"); St.Set("port", listen.ToString()); St.Flush();
        if (!InitSteam(appid, false)) return 1;
        uint myApp = SteamUtils.GetAppID().m_AppId;

        CSteamID host = CSteamID.Nil;
        CSteamID hostLobby = CSteamID.Nil;
        bool pickMode = target == "pick";
        var t0 = DateTime.Now; var lastList = "";
        // pick: список друзей-хостов - в статус (меню показывает кнопки), выбор мод пишет в bridge_pick.
        // auto: первый найденный хост. SteamID: этот друг (его лобби - для прямого пути, если он в нём).
        while (!host.IsValid() && !ShouldStop())
        {
            var hosts = FindHosts(myApp, pickMode);
            if (pickMode)
            {
                var list = string.Join(",", hosts.Select(h => h.f.m_SteamID));
                if (list != lastList) { lastList = list; Log("join: friends hosting: " + (hosts.Count == 0 ? "none" : string.Join(", ", hosts.Select(h => NameOf(h.f) + (h.ours ? "" : " (no mark)"))))); }
                foreach (var k in St.Keys().Where(k => k.StartsWith("h") && k.Length <= 4 && k.Skip(1).All(char.IsDigit)).ToList()) St.Remove(k);
                St.Set("hosts", hosts.Count.ToString());
                for (int i = 0; i < hosts.Count; i++) St.Set("h" + (i + 1), hosts[i].f.m_SteamID + "|" + NameOf(hosts[i].f));
                St.Set("state", "choose");
                St.Set("msg", hosts.Count == 0 ? "No friends are hosting LARP-Together right now" : "Pick a friend to join");
                St.Flush();
                string? picked = null;
                try { if (File.Exists(St.PickFile)) picked = File.ReadAllText(St.PickFile).Trim(); } catch { }
                if (picked != null && ulong.TryParse(picked, out var pv))
                {
                    var h = hosts.FirstOrDefault(x => x.f.m_SteamID == pv);
                    if (h.f.IsValid()) { host = h.host; hostLobby = h.lobby; St.Set("friend", NameOf(h.f)); }
                    else { host = new CSteamID(pv); St.Set("friend", NameOf(host)); }
                    Log($"join: picked {St.Get("friend")} ({host})" + (hostLobby.IsValid() ? $", lobby {hostLobby}" : " - not in a lobby, Steam path only"));
                    break;
                }
                if ((DateTime.Now - t0).TotalMinutes > 10)
                {
                    St.Set("state", "error"); St.Set("msg", "Nobody was picked - press Join a Steam friend again"); St.Flush();
                    return 1;
                }
                WaitFor(() => File.Exists(St.PickFile), 2);
                continue;
            }
            if (ulong.TryParse(target, out var sid))
            {
                var h = hosts.FirstOrDefault(x => x.f.m_SteamID == sid || x.host.m_SteamID == sid);
                if (h.f.IsValid()) { host = h.host; hostLobby = h.lobby; St.Set("friend", NameOf(h.f)); }
                else host = new CSteamID(sid);
                break;
            }
            St.Set("state", "searching"); St.Set("msg", "Looking for a friend who hosts LARP-Together..."); St.Flush();
            if (hosts.Count > 0)
            {
                var pick = hosts[0];
                if (hosts.Count > 1)
                    Log("join: several friends host (" + string.Join(", ", hosts.Select(x => NameOf(x.f))) + "), taking " + NameOf(pick.f));
                host = pick.host; hostLobby = pick.lobby;
                St.Set("friend", NameOf(pick.f));
                break;
            }
            // ждём до 60 с - вдруг он ещё запускает
            if ((DateTime.Now - t0).TotalSeconds > 60)
            {
                St.Set("state", "error"); St.Set("msg", "No friend is hosting LARP-Together right now"); St.Flush();
                return 1;
            }
            WaitFor(() => false, 2);
        }
        if (ShouldStop()) return 0;
        foreach (var k in St.Keys().Where(k => k == "hosts" || (k.StartsWith("h") && k.Length <= 4 && k.Skip(1).All(char.IsDigit))).ToList()) St.Remove(k);
        St.Set("friend", St.Get("friend") ?? NameOf(host));
        Log($"join: host {St.Get("friend")} ({host})" + (hostLobby.IsValid() ? $", lobby {hostLobby}" : ""));
        // сеть ретрансляции Valve могла ещё не подняться (поиск друзей её не ждёт)
        WaitRelay();

        St.Set("state", "connecting"); St.Set("msg", "Connecting..."); St.Flush();
        using var udp = BindLocal(listen);
        Guest.Udp = udp;
        _ = Task.Run(() => Guest.GameLoop(udp));
        Log($"join: game should connect to 127.0.0.1:{listen}");

        // прямой путь: свои адреса - в данные участника лобби хоста, его адреса - оттуда же; стучимся друг к другу
        GuestDirect.Start();
        if (hostLobby.IsValid())
        {
            LobbyEnter_t? entered = null;
            var cr = CallResult<LobbyEnter_t>.Create((r, fail) => { if (!fail) entered = r; });
            cr.Set(SteamMatchmaking.JoinLobby(hostLobby));
            WaitFor(() => entered.HasValue, 10);
            if (entered.HasValue && entered.Value.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                foreach (var (k, v) in GuestDirect.Addrs()) SteamMatchmaking.SetLobbyMemberData(hostLobby, k, v);
                string? Ld(string k) { var v = SteamMatchmaking.GetLobbyData(hostLobby, k); return string.IsNullOrEmpty(v) ? null : v; }
                var hostAddrs = new[] { Ld("addr"), Ld("uaddr"), Ld("faddr"), Ld("laddr") };
                Log($"join: in the host's lobby (host bridge {Ld("ver") ?? "1.x"}); host direct {string.Join(" / ", hostAddrs.Select(a => a ?? "-"))}; mine {string.Join(" / ", GuestDirect.Addrs().Select(a => a.Item2))}");
                GuestDirect.SetTargets(hostAddrs);
            }
            else
            {
                Log("join: couldn't enter the host's lobby (" + (entered.HasValue ? ((EChatRoomEnterResponse)entered.Value.m_EChatRoomEnterResponse).ToString() : "no answer") + ") - direct path off");
                hostLobby = CSteamID.Nil;
            }
        }

        // оба пути сразу: кто первым ответил, тот и везёт пакеты игры; переключаемся, только если он замолчал
        P2P.Setup();
        GuestP2P.Host = host;
        Log($"join: knocking on {NameOf(host)} directly and through Steam at the same time");
        string? via = null;
        var lastStatus = DateTime.MinValue; var lastDirectHello = DateTime.MinValue; var lastSteamHello = DateTime.MinValue;
        var startedAt = DateTime.Now; var lastSteamState = ""; var stateSaid = new Dictionary<string, DateTime>();
        bool gaveUp = false, directLogged = false;
        while (!ShouldStop())
        {
            Pump();
            GuestP2P.Receive();
            bool dUp = GuestDirect.IsUp, sUp = GuestP2P.IsUp;
            // «привет» хосту: пока не ответил - часто, потом раз в 2 с (держит NAT открытым и меряет пинг)
            if ((DateTime.Now - lastDirectHello).TotalMilliseconds > (dUp ? 2000 : 250)) { lastDirectHello = DateTime.Now; GuestDirect.Hello(); }
            if (via != "direct" && (DateTime.Now - lastSteamHello).TotalMilliseconds > (sUp ? 2000 : 1000)) { lastSteamHello = DateTime.Now; GuestP2P.Hello(); }

            string? want = via;
            if (via == null) want = dUp ? "direct" : sUp ? "steam" : null;
            else if (via == "direct" && !dUp && sUp) want = "steam";
            else if (via == "steam" && !sUp && dUp) want = "direct";
            if (want != via)
            {
                Log(via == null ? $"join: host answered - connected ({want})" : $"join: {via} path went quiet, switching to {want}");
                via = want;
            }
            if (via == "direct") GuestDirect.SendGame(); else if (via == "steam") GuestP2P.SendGame(); else Guest.TrimQueue();
            if (!directLogged && !GuestDirect.EverUp && (DateTime.Now - startedAt).TotalSeconds > 20)
            {
                directLogged = true;
                Log(hostLobby.IsValid() ? "join: no direct answer in 20 s (routers block it) - still trying, and Steam too"
                                        : "join: no direct path (the host isn't in a lobby) - Steam only");
            }

            if ((DateTime.Now - lastStatus).TotalSeconds > 1)
            {
                lastStatus = DateTime.Now;
                var ss = P2P.State(host);
                // Steam перезапускает сессию раз в пару секунд - одно и то же состояние в журнал раз в 30 с
                if (ss != lastSteamState) { lastSteamState = ss; if (!stateSaid.TryGetValue(ss, out var ts) || (DateTime.Now - ts).TotalSeconds > 30) { stateSaid[ss] = DateTime.Now; Log("join: steam session " + ss); } }
                bool up = via != null && (via == "direct" ? dUp : sUp);
                bool everUp = GuestDirect.EverUp || GuestP2P.EverUp;
                if (up)
                {
                    St.Set("state", "ready"); St.Set("via", via!);
                    St.Set("ping", (via == "direct" ? GuestDirect.PingMs : GuestP2P.PingMs).ToString());
                    St.Set("msg", "Connected to " + (St.Get("friend") ?? "host") + (via == "direct" ? " directly" : " through Steam"));
                }
                else if (!everUp && (DateTime.Now - startedAt).TotalSeconds > 45)
                {
                    var why = P2P.LastError ?? ss;
                    St.Set("state", "error");
                    St.Set("msg", "Can't reach " + (St.Get("friend") ?? "the host") + " (direct: blocked; Steam: " + why + ")");
                    St.Flush(); Log("join: no answer from the host in 45 s, giving up; steam " + why);
                    gaveUp = true;
                    break;
                }
                else if (everUp) { St.Set("state", "error"); St.Set("msg", "Lost the host, trying again..."); }
                St.Flush();
            }
            Thread.Sleep(1);
        }
        P2P.Close(host);
        if (hostLobby.IsValid()) SteamMatchmaking.LeaveLobby(hostLobby);
        if (!gaveUp) { St.Set("state", "stopped"); St.Flush(); }
        return gaveUp ? 1 : 0;
    }

    // друзья, которые сейчас в лобби этой программы (сначала - с меткой LARP-Together: в Spacewar бывают и чужие)
    static bool friendsFailed;
    static List<(CSteamID f, CSteamID host, CSteamID lobby, bool ours)> FindHosts(uint myApp, bool oursOnly)
    {
        var cands = new List<(CSteamID f, CSteamID lobby)>();
        try
        {
            int n = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            for (int i = 0; i < n; i++)
            {
                var f = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                if (!SteamFriends.GetFriendGamePlayed(f, out var gi)) continue;
                if (gi.m_gameID.AppID().m_AppId != myApp || !gi.m_steamIDLobby.IsValid()) continue;
                cands.Add((f, gi.m_steamIDLobby));
                SteamMatchmaking.RequestLobbyData(gi.m_steamIDLobby);   // данные чужого лобби видны только после запроса
            }
        }
        catch (Exception ex) { if (!friendsFailed) Log("join: friend list not ready: " + ex.Message); friendsFailed = true; }
        if (cands.Count > 0) WaitFor(() => cands.All(c => SteamMatchmaking.GetLobbyData(c.lobby, LobbyKey) == "1"), 1.5);
        var r = new List<(CSteamID f, CSteamID host, CSteamID lobby, bool ours)>();
        foreach (var (f, lobby) in cands)
        {
            bool ours = SteamMatchmaking.GetLobbyData(lobby, LobbyKey) == "1";
            var hs = SteamMatchmaking.GetLobbyData(lobby, "host");
            var host = ulong.TryParse(hs, out var hv) && hv != 0 ? new CSteamID(hv) : f;
            r.Add((f, host, lobby, ours));
        }
        // чужие программы на том же AppID - только если наших нет (в списке для выбора - никогда)
        return r.Any(x => x.ours) || oursOnly ? r.Where(x => x.ours).ToList() : r;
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
        var hostLan = HostDirect.Addrs().FirstOrDefault(a => a.Item1 == "laddr").Item2;
        var guestLan = GuestDirect.Addrs().FirstOrDefault(a => a.Item1 == "laddr").Item2;
        GuestDirect.SetTargets(new[] { hostLan });
        St.Set("state", "ready"); St.Set("mode", "directtest"); St.Set("port", listen.ToString()); St.Flush();
        Log($"directtest: host {hostLan}, guest {guestLan}; game joins 127.0.0.1:{listen}");
        var lastHello = DateTime.MinValue; var lastPunch = DateTime.MinValue; bool was = false;
        while (!ShouldStop())
        {
            GuestDirect.SendGame();
            if ((DateTime.Now - lastPunch).TotalMilliseconds > 250) { lastPunch = DateTime.Now; HostDirect.Punch("guest", new[] { guestLan }); }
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

// ===================== журнал сетевой библиотеки Steam =====================
// Steam сам пишет, почему соединение не встало (нет маршрута, нет подписи, таймаут). Важное - в bridge.log.
static class SteamDebug
{
    static FSteamNetworkingSocketsDebugOutput? keep;   // делегат должен жить, пока жив Steam
    static int lines;
    public static void Hook()
    {
        try
        {
            keep = (type, msg) =>
            {
                if (Interlocked.Increment(ref lines) > 400) return;
                Program.Log("sdr: " + msg);
            };
            SteamNetworkingUtils.SetDebugOutputFunction(ESteamNetworkingSocketsDebugOutputType.k_ESteamNetworkingSocketsDebugOutputType_Msg, keep);
        }
        catch (Exception ex) { Program.Log("sdr: no debug output: " + ex.Message); }
    }
}

// ===================== Steam: ISteamNetworkingMessages =====================
// Канал 0 - пакеты игры, канал 1 - служебные «hello/hi» (кто подключился, пинг). Сессия поднимается сама при
// первом сообщении; Steam сам выбирает прямую связь или ретрансляцию Valve. Принимаем только друзей.
// (Старый ISteamNetworking из библиотеки 2020 года ни разу не соединил: Timeout, запрос до хоста не доходил.)
static class P2P
{
    public static volatile string? LastError;
    static Callback<SteamNetworkingMessagesSessionRequest_t>? cbReq;
    static Callback<SteamNetworkingMessagesSessionFailed_t>? cbFail;
    static readonly IntPtr[] buf = new IntPtr[64];
    // ненадёжно, без задержки, сессия сама поднимается заново после обрыва
    const int Flags = 0 /*Unreliable*/ | 1 /*NoNagle*/ | 32 /*AutoRestartBrokenSession*/;

    public static void Setup()
    {
        if (cbReq != null) return;
        cbReq = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(r =>
        {
            var ident = r.m_identityRemote;
            var id = ident.GetSteamID();
            // SteamID публичен: только друзья, иначе подключиться мог бы любой
            if (!Program.IsFriend(id)) { Once("p2p: session request from " + id + " - not a friend, ignored"); return; }
            Program.Log("p2p: session request from " + Program.NameOf(id) + " - accepted");
            SteamNetworkingMessages.AcceptSessionWithUser(ref ident);
        });
        cbFail = Callback<SteamNetworkingMessagesSessionFailed_t>.Create(f =>
        {
            LastError = Reason(f.m_info);
            Once("p2p: session with " + f.m_info.m_identityRemote.GetSteamID() + " failed: " + LastError);
        });
    }
    // одинаковые строки (Steam повторяет попытки раз в пару секунд) - в журнал раз в минуту
    static readonly Dictionary<string, DateTime> said = new();
    static void Once(string s)
    {
        if (said.TryGetValue(s, out var t) && (DateTime.Now - t).TotalSeconds < 60) return;
        said[s] = DateTime.Now; Program.Log(s);
    }
    static string Reason(SteamNetConnectionInfo_t i) => i.m_eEndReason + (string.IsNullOrEmpty(i.m_szEndDebug) ? "" : " " + i.m_szEndDebug);
    static SteamNetworkingIdentity Ident(CSteamID s) { var i = new SteamNetworkingIdentity(); i.SetSteamID(s); return i; }

    public static unsafe void Send(CSteamID to, byte[] d, int ch)
    {
        var id = Ident(to);
        fixed (byte* p = d) SteamNetworkingMessages.SendMessageToUser(ref id, (IntPtr)p, (uint)d.Length, Flags, ch);
    }
    public static void Receive(int ch, Action<CSteamID, byte[]> on)
    {
        for (int guard = 0; guard < 16; guard++)
        {
            int n = SteamNetworkingMessages.ReceiveMessagesOnChannel(ch, buf, buf.Length);
            for (int i = 0; i < n; i++)
            {
                var m = SteamNetworkingMessage_t.FromIntPtr(buf[i]);
                var data = new byte[m.m_cbSize];
                if (m.m_cbSize > 0) Marshal.Copy(m.m_pData, data, 0, m.m_cbSize);
                var from = m.m_identityPeer.GetSteamID();
                SteamNetworkingMessage_t.Release(buf[i]);
                on(from, data);
            }
            if (n < buf.Length) break;
        }
    }
    public static void Close(CSteamID who) { try { var id = Ident(who); SteamNetworkingMessages.CloseSessionWithUser(ref id); } catch { } }
    // состояние сессии для журнала: «Connecting», «Connected (relay)», «ProblemDetectedLocally 4001 ...»
    public static string State(CSteamID who)
    {
        try
        {
            var id = Ident(who);
            var s = SteamNetworkingMessages.GetSessionConnectionInfo(ref id, out var info, out _);
            var t = s.ToString().Replace("k_ESteamNetworkingConnectionState_", "");
            if (info.m_eEndReason != 0) t += " " + Reason(info);
            if (s == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
                t += (info.m_nFlags & 4 /*Relayed*/) != 0 ? " (relay)" : " (direct)";
            return t;
        }
        catch (Exception ex) { return "? " + ex.Message; }
    }
}

// хост: по UDP-сокету на каждого гостя (для игры это разные клиенты)
sealed class Peer : IDisposable
{
    public readonly CSteamID Id;
    public readonly string Name;
    public readonly UdpClient Udp;
    public readonly ConcurrentQueue<byte[]> ToSteam = new();
    public DateTime LastSeen = DateTime.Now;
    volatile bool closed;
    public Peer(CSteamID id, string name, int gamePort)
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
    static Peer? PeerOf(CSteamID id)
    {
        if (Peers.TryGetValue(id.m_SteamID, out var p)) return p;
        if (!Program.IsFriend(id) || Peers.Count + HostDirect.Peers.Count >= MaxGuests) return null;
        var name = Program.NameOf(id);
        p = new Peer(id, name, GamePort);
        Peers[id.m_SteamID] = p;
        Program.Log($"host: {name} connected through Steam");
        return p;
    }
    public static void Pump()
    {
        // служебное: «hello» -> ответить «hi»
        P2P.Receive(1, (from, d) =>
        {
            var p = PeerOf(from); if (p == null) return;
            p.LastSeen = DateTime.Now;
            P2P.Send(p.Id, Hi, 1);
        });
        // игра гостя -> наша игра
        P2P.Receive(0, (from, d) =>
        {
            var p = PeerOf(from); if (p == null) return;
            p.LastSeen = DateTime.Now;
            try { p.Udp.Send(d, d.Length); } catch { }
        });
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
                P2P.Close(p.Id);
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
    // пока связи нет - не копить старые пакеты игры
    public static void TrimQueue() { while (FromGame.Count > 256 && FromGame.TryDequeue(out _)) { } }
}

// гость через Steam
static class GuestP2P
{
    public static CSteamID Host;
    public static DateTime LastHi = DateTime.MinValue, HelloAt = DateTime.MinValue;
    public static bool EverUp;
    public static int PingMs;
    public static bool IsUp => (DateTime.Now - LastHi).TotalSeconds < 10;
    static readonly byte[] HelloBytes = Encoding.ASCII.GetBytes("hello");

    public static void Hello() { HelloAt = DateTime.Now; P2P.Send(Host, HelloBytes, 1); }
    public static void Receive()
    {
        P2P.Receive(1, (from, d) =>
        {
            if (from != Host || d.Length != 2 || d[0] != (byte)'h' || d[1] != (byte)'i') return;
            LastHi = DateTime.Now; EverUp = true;
            PingMs = (int)(DateTime.Now - HelloAt).TotalMilliseconds;
        });
        P2P.Receive(0, (from, d) => { if (from == Host) Guest.ToGame(d, 0); });
    }
    public static void SendGame() { while (Guest.FromGame.TryDequeue(out var d)) P2P.Send(Host, d, 0); }
}

// ===================== прямой путь: пробивание NAT и UPnP =====================
// Один UDP-сокет на весь мост (у хоста порт 7779, у гостя 7780, занят - любой). Свой внешний адрес - у
// STUN-сервера (тот же сокет: роутер запоминает именно это соответствие порта), плюс проброс порта на роутере
// по UPnP, если роутер умеет. Адреса - через лобби Steam. Оба стучатся друг к другу: роутер, увидев исходящий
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
    // серый адрес: домашняя сеть или сеть провайдера (CGNAT) - снаружи по нему не достучаться
    public static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 100 && b[1] >= 64 && b[1] < 128) || b[0] == 127 || (b[0] == 169 && b[1] == 254);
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

// проброс порта на роутере (UPnP IGD): тогда к нам можно достучаться без пробивания. Снимается при выходе
// моста; если мост упал - сам истечёт через час.
static class Upnp
{
    static string? control, service; static int mapped;
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };

    // вернёт внешний «ip:порт» или null (роутер без UPnP, UPnP выключен, двойной NAT)
    public static string? Map(int localPort, string? lan, string? stunPub)
    {
        try
        {
            if (!Discover()) { Program.Log("upnp: no router answered (UPnP is off or not supported)"); return null; }
            var lanIp = InternalIp ?? lan?.Split(':')[0];
            if (lanIp == null) return null;
            var ext = Soap("GetExternalIPAddress", "", "NewExternalIPAddress", out var xerr);
            if (ext == null || !IPAddress.TryParse(ext, out var extIp)) { Program.Log(xerr != null ? $"upnp: router didn't tell its external address ({xerr})" : "upnp: router has no external address (access point mode or behind another router)"); return null; }
            var stunIp = stunPub?.Split(':')[0];
            if (Net.IsPrivate(extIp) || (stunIp != null && stunIp != ext))
            {
                Program.Log($"upnp: router's external address {ext} is not the internet one ({stunIp ?? "?"}) - double NAT, port forwarding won't help");
                return null;
            }
            var ports = new List<int> { localPort };
            for (int i = 0; i < 3; i++) ports.Add(Random.Shared.Next(20000, 60000));
            foreach (var p in ports)
            {
                foreach (var lease in new[] { 3600, 0 })
                {
                    var args = $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{p}</NewExternalPort><NewProtocol>UDP</NewProtocol>" +
                               $"<NewInternalPort>{localPort}</NewInternalPort><NewInternalClient>{lanIp}</NewInternalClient>" +
                               $"<NewEnabled>1</NewEnabled><NewPortMappingDescription>LARP-Together</NewPortMappingDescription>" +
                               $"<NewLeaseDuration>{lease}</NewLeaseDuration>";
                    Soap("AddPortMapping", args, null, out var err);
                    if (err == null)
                    {
                        mapped = p;
                        Program.Log($"upnp: router forwards UDP {ext}:{p} -> {lanIp}:{localPort}" + (lease == 0 ? " (until the bridge exits)" : ""));
                        return ext + ":" + p;
                    }
                    if (err == "725") continue;          // роутер умеет только бессрочный проброс
                    Program.Log($"upnp: port {p} refused ({err})");
                    break;                               // 718 - порт занят, другие - пробуем следующий порт
                }
            }
        }
        catch (Exception ex) { Program.Log("upnp: " + ex.Message); }
        return null;
    }
    public static void Unmap()
    {
        if (mapped == 0 || control == null) return;
        var p = mapped; mapped = 0;
        Soap("DeletePortMapping", $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{p}</NewExternalPort><NewProtocol>UDP</NewProtocol>", null, out var err);
        Program.Log("upnp: port " + p + (err == null ? " closed" : " not closed (" + err + ")"));
    }

    public static string? InternalIp;   // адрес этого ПК в сети роутера (не обязательно сеть по умолчанию: VPN и т.п.)

    static bool Discover()
    {
        // поиск роутера - с каждого сетевого адаптера: при VPN маршрут по умолчанию идёт мимо домашнего роутера
        var socks = new List<(UdpClient u, string ip)>();
        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || !Net.IsPrivate(ua.Address) || ua.Address.ToString().StartsWith("127.")) continue;
                try { socks.Add((new UdpClient(new IPEndPoint(ua.Address, 0)), ua.Address.ToString())); } catch { }
            }
        }
        var to = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        foreach (var (u, _) in socks)
            foreach (var st in new[] { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
                                        "urn:schemas-upnp-org:service:WANIPConnection:1", "urn:schemas-upnp-org:service:WANPPPConnection:1" })
            {
                var q = Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n");
                try { u.Send(q, q.Length, to); } catch { }
            }
        var locs = new List<(string loc, string ip)>();
        var until = DateTime.Now.AddSeconds(2.5);
        while (DateTime.Now < until)
        {
            bool any = false;
            foreach (var (u, ip) in socks)
            {
                if (u.Available == 0) continue;
                any = true;
                try
                {
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    var txt = Encoding.ASCII.GetString(u.Receive(ref ep));
                    foreach (var line in txt.Split("\r\n"))
                        if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))
                        {
                            var l = line[9..].Trim();
                            if (!locs.Any(x => x.loc == l)) locs.Add((l, ip));
                        }
                }
                catch { }
            }
            if (!any) Thread.Sleep(20);
        }
        foreach (var (u, _) in socks) u.Dispose();
        foreach (var (loc, ip) in locs)
        {
            try
            {
                var xml = XDocument.Parse(http.GetStringAsync(loc).GetAwaiter().GetResult());
                var baseUrl = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "URLBase")?.Value;
                foreach (var s in xml.Descendants().Where(e => e.Name.LocalName == "service"))
                {
                    var type = s.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value ?? "";
                    var ctl = s.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value;
                    if (ctl == null || !(type.Contains(":WANIPConnection:") || type.Contains(":WANPPPConnection:"))) continue;
                    control = new Uri(new Uri(string.IsNullOrEmpty(baseUrl) ? loc : baseUrl), ctl).ToString();
                    service = type; InternalIp = ip;
                    var who = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "modelName")?.Value;
                    Program.Log($"upnp: router {who ?? "?"} ({type.Split(':').Reverse().Skip(1).FirstOrDefault()})");
                    // у WANPPP бывает неактивное подключение - берём первое, где роутер знает внешний адрес
                    if (Soap("GetExternalIPAddress", "", "NewExternalIPAddress", out _) is string x && x != "" && x != "0.0.0.0") return true;
                }
            }
            catch (Exception ex) { Program.Log($"upnp: {loc}: {ex.Message}"); }
        }
        return control != null;
    }

    // вызов SOAP; вернёт значение поля outName (если задано), err - код ошибки UPnP или null
    static string? Soap(string action, string args, string? outName, out string? err)
    {
        err = null;
        if (control == null || service == null) { err = "no router"; return null; }
        try
        {
            var body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                       $"<s:Body><u:{action} xmlns:u=\"{service}\">{args}</u:{action}></s:Body></s:Envelope>";
            using var req = new HttpRequestMessage(HttpMethod.Post, control);
            req.Content = new StringContent(body, Encoding.UTF8, "text/xml");
            req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{service}#{action}\"");
            using var resp = http.Send(req);
            var txt = new StreamReader(resp.Content.ReadAsStream()).ReadToEnd();
            if (!resp.IsSuccessStatusCode)
            {
                try { err = XDocument.Parse(txt).Descendants().FirstOrDefault(e => e.Name.LocalName == "errorCode")?.Value; } catch { }
                err ??= "HTTP " + (int)resp.StatusCode;
                return null;
            }
            if (outName == null) return "";
            return XDocument.Parse(txt).Descendants().FirstOrDefault(e => e.Name.LocalName == outName)?.Value;
        }
        catch (Exception ex) { err = ex.Message; return null; }
    }
}

// общий для хоста и гостя: сокет, STUN, адреса
static class DirectSock
{
    public static UdpClient Open(int port, out string? pub, out string? lan)
    {
        UdpClient s;
        try { s = new UdpClient(new IPEndPoint(IPAddress.Any, port)); }
        catch (SocketException) { s = new UdpClient(new IPEndPoint(IPAddress.Any, 0)); }   // порт занят - любой
        // Windows: ответ ICMP «порт закрыт» иначе роняет Receive с исключением (у пробивания это обычное дело)
        try { s.Client.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch { }
        var e = Stun.Query(s);
        pub = e?.ToString();
        var ip = Net.LanIp();
        lan = ip != null ? ip + ":" + ((IPEndPoint)s.Client.LocalEndPoint!).Port : null;
        if (pub == null) Program.Log("stun: no answer - direct path only by UPnP or LAN");
        return s;
    }
    // адреса для лобби: addr - по STUN, uaddr - проброс UPnP, faddr - внешний IP + свой порт (ручной проброс), laddr - LAN
    public static List<(string, string)> Addrs(UdpClient s, string? pub, string? upnp, string? lan)
    {
        var r = new List<(string, string)>();
        if (pub != null) r.Add(("addr", pub));
        if (upnp != null) r.Add(("uaddr", upnp));
        var lp = ((IPEndPoint)s.Client.LocalEndPoint!).Port;
        if (pub != null) { var f = pub.Split(':')[0] + ":" + lp; if (f != pub && f != upnp) r.Add(("faddr", f)); }
        if (lan != null) r.Add(("laddr", lan));
        return r;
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
    public static readonly ConcurrentDictionary<string, DirectPeer> Peers = new();
    static UdpClient? sock;
    static List<(string, string)> addrs = new();
    static readonly ConcurrentDictionary<string, string> names = new();   // адрес -> имя в Steam (из лобби)
    static readonly ConcurrentDictionary<string, bool> strangers = new();
    static readonly byte[] Hi = { 2 }, HelloB = { 1 };
    public static List<(string, string)> Addrs() => addrs;

    public static void Start()
    {
        sock = DirectSock.Open(Program.HostDirectPort, out var pub, out var lan);
        var up = Upnp.Map(((IPEndPoint)sock.Client.LocalEndPoint!).Port, lan, pub);
        addrs = DirectSock.Addrs(sock, pub, up, lan);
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
                        // друзей, вошедших в лобби Steam (их адреса - из данных участников); чужие - мимо
                        if (!Peers.ContainsKey(key))
                        {
                            if (!Allowed(ep))
                            {
                                if (strangers.Count < 20 && strangers.TryAdd(key, true)) Program.Log($"host: knock from {key} - not a lobby member's address, ignored");
                                continue;
                            }
                            if (Peers.Count + HostP2P.Peers.Count >= HostP2P.MaxGuests) continue;
                            var nm = names.TryGetValue(key, out var n) ? n : names.FirstOrDefault(kv => kv.Key.StartsWith(ep.Address + ":")).Value ?? key;
                            Peers[key] = new DirectPeer(new IPEndPoint(ep.Address, ep.Port), nm, GamePort, sock);
                            Program.Log($"host: {nm} connected directly ({key})");
                        }
                        Peers[key].LastSeen = DateTime.Now;
                        sock.Send(Hi, 1, ep);
                    }
                    else if (d[0] == 2) { }   // гость ответил на наш стук - его «привет» придёт следом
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
    public static void Punch(string name, IEnumerable<string?> guestAddrs)
    {
        if (sock == null) return;
        foreach (var a in guestAddrs)
        {
            var ep = Net.Parse(a); if (ep == null) continue;
            names[ep.ToString()] = name;
            allowedIps[ep.Address.ToString()] = true;
            if (Peers.ContainsKey(ep.ToString())) continue;
            try { sock.Send(HelloB, 1, ep); } catch { }
        }
    }
    public static void DropSilent()
    {
        foreach (var kv in Peers)
            if ((DateTime.Now - kv.Value.LastSeen).TotalSeconds > 30 && Peers.TryRemove(kv.Key, out var p))
            { p.Dispose(); Program.Log($"host: {p.Name} left (direct)"); }
    }
}

static class GuestDirect
{
    public static DateTime LastHi = DateTime.MinValue, HelloAt = DateTime.MinValue;
    public static bool EverUp;
    public static int PingMs;
    public static bool IsUp => (DateTime.Now - LastHi).TotalSeconds < 10;
    static UdpClient? sock;
    static List<(string, string)> addrs = new();
    static volatile IPEndPoint? host;
    static readonly List<IPEndPoint> targets = new();
    static readonly byte[] HelloB = { 1 };
    public static List<(string, string)> Addrs() => addrs;

    public static void Start()
    {
        sock = DirectSock.Open(Program.GuestDirectPort, out var pub, out var lan);
        var up = Upnp.Map(((IPEndPoint)sock.Client.LocalEndPoint!).Port, lan, pub);
        addrs = DirectSock.Addrs(sock, pub, up, lan);
        new Thread(() =>
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            bool knockLogged = false;
            while (!Program.Quit)
            {
                try
                {
                    var d = sock.Receive(ref ep);
                    if (d.Length == 0) continue;
                    // только хост: его адреса из лобби (или тот же IP с другим портом)
                    var hh = host;
                    bool fromHost;
                    lock (targets) fromHost = hh != null ? hh.Equals(ep) : targets.Any(t => t.Address.Equals(ep.Address));
                    if (!fromHost) continue;
                    if (d[0] == 2)
                    {
                        if (host == null) Program.Log($"join: host answered directly from {ep}");
                        host = new IPEndPoint(ep.Address, ep.Port);
                        LastHi = DateTime.Now; EverUp = true;
                        PingMs = (int)(DateTime.Now - HelloAt).TotalMilliseconds;
                    }
                    else if (d[0] == 1)
                    {
                        // хост стучится - ответить «привет» (у хоста «привет» заводит подключение)
                        if (!knockLogged) { knockLogged = true; Program.Log($"join: host's knock got through from {ep}"); }
                        try { sock.Send(HelloB, 1, ep); } catch { }
                    }
                    else if (d[0] == 0) Guest.ToGame(d, 1);
                }
                catch { if (Program.Quit) break; }
            }
        }) { IsBackground = true, Name = "direct guest" }.Start();
    }
    public static bool SetTargets(IEnumerable<string?> hostAddrs)
    {
        lock (targets)
            foreach (var a in hostAddrs) { var ep = Net.Parse(a); if (ep != null && !targets.Contains(ep)) targets.Add(ep); }
        return sock != null && targets.Count > 0;
    }
    public static void Hello()
    {
        if (sock == null) return;
        HelloAt = DateTime.Now;
        var h = host;
        if (h != null) { try { sock.Send(HelloB, 1, h); } catch { } return; }
        lock (targets) foreach (var t in targets) { try { sock.Send(HelloB, 1, t); } catch { } }
    }
    public static void SendGame()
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
    public string PickFile => Path.Combine(Path.GetDirectoryName(path) ?? ".", "bridge_pick");
    public List<string> Keys() { lock (kv) return kv.Keys.ToList(); }
    public void Remove(string k) { lock (kv) kv.Remove(k); }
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
