using System.Collections.Generic;
using PurrNet;
using PurrNet.Transports;
using UnityEngine;

/// <summary>
/// The network session (the user: the host is the source of truth; each player streams their own surroundings).
/// The game's only door to PurrNet: everything else talks in its own terms through this. Host / join / leave: the
/// console (`host()`, `join("1.2.3.4")`, `leave()`), launch args (`-host`, `-join address`, `-port n`), the editor
/// request Temp/ClaudeNet.request ("host" / "join address"), and Unity's Multiplayer Play Mode: with another player
/// active in its window, the main editor hosts and each virtual player joins it (localhost, retrying until it's up). On start the world goes to the shared frame
/// (Vessel.EnterSharedFrame); a joining client gets NetWorld from the host and regenerates the same world from its seed
/// round its own player (WorldStreamer.Restore). Every client sends its virus (NetPlayerState, ~20 a second) to the
/// host, which relays it (NetRemoteState); RemotePlayers draws the others. The host sends wandering anchors
/// (NetAnchor) and the clock (NetWorld) every few seconds. Notes: Net/CLAUDE.md.
/// </summary>
[DefaultExecutionOrder(1050)] // LateUpdate after PurrDiction's PredictionManager (1000) so parent transforms (e.g. NetPlayer) are current
public sealed class NetSession : MonoBehaviour
{
    const float StateRate = 20f, AnchorEvery = 0.5f, ClockEvery = 2f;
    const float AnchorReach = 1200f; // m: schools a client is sent (= Swarm's SchoolKeep: seen from any distance)
    const ushort DefaultPort = 5000;

    public static NetSession I { get; private set; }
    /// <summary>True once a client join attempt has begun until NetSession.Join takes over or cancels.</summary>
    public static bool WillJoin;
    /// <summary>A session is running (host or client).</summary>
    public static bool Active => I && I._nm && (I._nm.isServer || I._nm.isClient);
    /// <summary>A client join is still handshaking with the host.</summary>
    public static bool Connecting => I && I._nm && !I._nm.isServer && !I._nm.isClient &&
                                     ((I._joining && !I._wasConnected) || I._nm.clientState == ConnectionState.Connecting);
    /// <summary>A session is active or handshaking.</summary>
    public static bool Running => Active || Connecting;
    /// <summary>Waiting on the host's world state after entering a client join.</summary>
    public static bool WaitingForWorld => I && I._joining && !I._gotWorld && (!I._nm || !I._nm.isServer);
    /// <summary>This machine is the host (the source of truth).</summary>
    public static bool IsHost => I && I._nm && I._nm.isServer;
    /// <summary>This client's session was started from the menu: no world in time, or the connection gone, returns there.</summary>
    public static bool FromMenu { get => I && I._fromMenu; set { if (I) { I._fromMenu = value; I._joinedAt = Time.unscaledTime; } } }
    bool _fromMenu, _joining, _wasConnecting, _wasConnected;
    float _joinedAt;
    const float JoinTimeout = 25f;
    /// <summary>Hosting, or joined and given the host's world (the menus close then).</summary>
    public static bool InWorld => I && I._nm && (I._nm.isServer || I._nm.isClient && I._gotWorld);
    /// <summary>On the Steam transport (Lobbies), not UDP.</summary>
    public static bool OnSteam => I && I._nm && I._nm.transport is PurrNet.Steam.SteamTransport;

    NetworkManager _nm;
    float _nextState, _nextAnchors, _nextClock, _nextAudit;
    bool _gotWorld;
    float _retryAt, _nextStatus;
    readonly List<NetAnchor> _anchors = new List<NetAnchor>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        I = null;
        WillJoin = false;
        Physics.simulationMode = SimulationMode.FixedUpdate;
#if UNITY_EDITOR
        s_autoJoin = false;
#endif
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (GameScene.InMenu) return; // the menu scene: the game's bootstraps run when it loads (GameScene)
        Cmd.AddFn("host", "(port)", "hosts a session (the source of truth): host() or host(5000)", (e, a) => { Host(Port(a, 0)); return "hosting"; });
        Cmd.AddFn("join", "(address, port)", "joins a host: join(\"127.0.0.1\")", (e, a) =>
        {
            Join(a.Length > 0 ? a[0] as string ?? "127.0.0.1" : "127.0.0.1", Port(a, 1));
            return "joining";
        });
        Cmd.AddFn("leave", "()", "leaves the session", (e, a) => { Leave(); return "left"; });

        string[] args = System.Environment.GetCommandLineArgs();
        ushort port = DefaultPort;
        int p = System.Array.IndexOf(args, "-port");
        if (p >= 0 && p + 1 < args.Length && ushort.TryParse(args[p + 1], out ushort parsed)) port = parsed;
        if (System.Array.IndexOf(args, "-host") >= 0) Host(port);
        int j = System.Array.IndexOf(args, "-join");
        if (j >= 0 && j + 1 < args.Length) Join(args[j + 1], port);
#if UNITY_EDITOR
        MultiplayerPlayMode();
#endif
    }

#if UNITY_EDITOR
    // Unity's Multiplayer Play Mode (Window > Multiplayer Play Mode): a virtual player joins the main editor; the main
    // editor hosts only when another player is active (Library/VP/SystemData.json), else it's single player as ever.
    static void MultiplayerPlayMode()
    {
        if (!Unity.Multiplayer.Playmode.CurrentPlayer.IsMainEditor) { s_autoJoin = true; Join("127.0.0.1"); return; }
        if (ScenarioHasOtherInstances()) { Host(); return; } // a Play Mode Scenario with more editor instances (Player 2...)
        const string data = "Library/VP/SystemData.json";
        if (!System.IO.File.Exists(data)) return;
        string json = System.IO.File.ReadAllText(data);
        // Any player but the main editor (Type 0) marked active: crude, but the file is the package's own record.
        int active = 0;
        for (int at = json.IndexOf("\"Active\": true"); at >= 0; at = json.IndexOf("\"Active\": true", at + 1)) active++;
        if (active > 1) Host();
    }

    // The Play Mode dropdown's active config (Multiplayer Play Mode's PlayModeManager, internal: read by reflection) is
    // a scenario with virtual editor instances (Assets/Settings/PlayMode/NewPlayModeScenario: Main Editor + Player 2).
    static bool ScenarioHasOtherInstances()
    {
        try
        {
            var manager = System.Type.GetType("Unity.Multiplayer.PlayMode.Configurations.Editor.PlayModeManager, Unity.Multiplayer.PlayMode.Configurations.Editor");
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            object instance = manager?.GetProperty("instance", any | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy)?.GetValue(null);
            object config = instance?.GetType().GetProperty("ActivePlayModeConfig", any | System.Reflection.BindingFlags.Instance)?.GetValue(instance);
            object editors = config?.GetType().GetProperty("VirtualEditorInstances", any | System.Reflection.BindingFlags.Instance)?.GetValue(config);
            return editors is System.Collections.ICollection c && c.Count > 0;
        }
        catch (System.Exception e) { Debug.LogWarning("NetSession: couldn't read the Play Mode config: " + e.Message); return false; }
    }

    static bool s_autoJoin; // static-ok: reset with the session (a virtual player retries its join until the host is up)
#endif

    static ushort Port(object[] a, int at) =>
        a.Length > at && a[at] is float f && f > 0f && f < 65536f ? (ushort)f : DefaultPort;

    /// <summary>Hosts a session on 'port' (this machine is the server and a client); 'steam': on the Steam transport
    /// (peer to peer by Steam id: Lobbies), else UDP.</summary>
    public static void Host(ushort port = DefaultPort, bool steam = false)
    {
        NetSession s = Ensure();
        if (!s || !s.Manager(null, port, steam)) return;
        s._joining = s._wasConnecting = s._wasConnected = s._fromMenu = false;
        Vessel.EnterSharedFrame(); // before anyone joins: they take this frame as it is
        s._gotWorld = true;        // the host's world is the world
        Application.runInBackground = true; // the host must keep running while its window isn't focused
        Swarm.FollowerHere = FollowerHere;
        s.PlacePrediction();
        NetIds.RegisterScene();
        s._nm.StartHost();
    }

    /// <summary>Joins the host at 'address' (an IP; with 'steam' the host's Steam id).</summary>
    public static void Join(string address, ushort port = DefaultPort, bool steam = false)
    {
        WillJoin = false;
        NetSession s = Ensure();
        if (!s) return;
        if (s._nm && !s._nm.isServer && (s._nm.clientState != ConnectionState.Disconnected || s._joining) && s._nm.transport)
            s._nm.StopClient(); // joining again: one connection (a second one was a ghost player on the host)
        s._joining = s._wasConnecting = s._wasConnected = false;
        s._gotWorld = false;
        s._hello = false;          // this join's hello (NetHello) still to come
        s._connectedAt = -1f;
        s._joinedAt = Time.unscaledTime;
        if (string.IsNullOrWhiteSpace(address) || !s.Manager(address, port, steam)) return;
        s._joining = true;
        Application.runInBackground = true;
        Swarm.FollowerHere = FollowerHere;
        s.PlacePrediction();
        NetIds.RegisterScene();
        s._nm.StartClient();
    }

    /// <summary>Leaves the session (the world stays as it is; the frame follows the player again).</summary>
    public static void Leave()
    {
        WillJoin = false;
        Lobbies.Leave();
        Physics.simulationMode = SimulationMode.FixedUpdate; // the prediction manager stepped physics (Script) in the session
        if (!I) return;
        I._fromMenu = I._joining = I._wasConnecting = I._wasConnected = false;
        I._gotWorld = I._hello = false;
        I._connectedAt = -1f;
        Vessel.TickClock = null; // frame time again, from where the session left it
        I._hasBase = false;
        OrganismPrediction.ResetStepClock();
        I.UnbindPredictionCallbacks();
        NetPlayer.GiveBackAll(); // the scene player back where yours was
        if (I._nm)
        {
            if (I._nm.serverState != ConnectionState.Disconnected && I._nm.transport) I._nm.StopServer();
            if (I._nm.transport) I._nm.StopClient();
        }
        RemotePlayers.Clear();
        RemotePlayers.LocalUid = 0;
        NetMirror.Clear();
        WorldStreamer.ExtraFocus.Clear();
        Swarm.FollowerHere = null;
        Vessel.LeaveSharedFrame();
    }

    // A follower born at 'at' joins this machine's player only if no other player is nearer (Swarm.Add): each machine
    // makes its own player's followers and shows the others' (RemotePlayers -> Swarm.MirrorFollowers).
    static bool FollowerHere(Vector3 at)
    {
        VirusMovement me = VirusMovement.Local;
        if (!me) return false;
        float mine = (me.transform.position - at).sqrMagnitude;
        foreach ((PlayerID _, Vector3 p) in RemotePlayers.Positions()) if ((p - at).sqrMagnitude < mine) return false;
        return true;
    }

    // The prediction (Network.prefab's "Prediction": PredictionManager + PredictedPlayerSpawner) and its spawn points at
    // this machine's player, physics stepped by it (the prediction manager sets Script mode only in its first Awake).
    void PlacePrediction()
    {
        Transform p = _nm ? _nm.transform.Find("Prediction") : null;
        if (!p) return;
        VirusMovement v = VirusMovement.Local;
        if (v) p.SetPositionAndRotation(v.transform.position, Quaternion.identity);
        Physics.simulationMode = SimulationMode.Script;
    }

    static string Player()
    {
        VirusMovement v = VirusMovement.Local;
        if (!v) return "none";
        Organism o = v.Organism;
        return $"{v.name} at {v.transform.position}, state {(o && o.Current != null ? o.Current.GetType().Name : "-")}, speed {(o ? o.speed : 0f):F1}";
    }

    static int Driven() { int n = 0; foreach (Organism o in Organism.All) if (o.Driven) n++; return n; }

    // The prediction manager's state, for the status line.
    string Prediction()
    {
        var pm = _nm ? _nm.GetComponentInChildren<PurrNet.Prediction.PredictionManager>(true) : null;
        if (!pm) return "no prediction manager";
        bool sceneNetworked = _nm.TryGetSceneID(pm.gameObject.scene, out _);
        return $"prediction {(pm.isSpawned ? "spawned" : "NOT spawned")} (setup {pm.isSetup}, scene object {pm.isSceneObject}, " +
               $"scene '{pm.gameObject.scene.name}' networked {sceneNetworked}, active {pm.gameObject.activeInHierarchy}), tick {pm.localTick}, " +
               $"{(pm.players ? pm.players.players.Count : -1)} predicted players known";
    }

    static NetSession Ensure()
    {
        if (I) return I;
        I = PlayObjects.Make("Net Session", HideFlags.DontSave).AddComponent<NetSession>();
        return I;
    }

    // The NetworkManager (from ViralBuildAssets.network: NetworkManager + UDPTransport), made once, pointed at
    // 'address' (null: hosting) and 'port'.
    bool Manager(string address, ushort port, bool steam)
    {
        if (!_nm)
        {
            // The scene's own (Network.prefab placed inactive by Editor/NetSetup): woken now. Its identities (the prediction
            // manager) must be scene objects; one instantiated at runtime goes through PurrNet's Instantiate proxy and is
            // never spawned as a scene object.
            foreach (NetworkManager m in FindObjectsByType<NetworkManager>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (m.gameObject.scene.IsValid()) { _nm = m; break; }
            if (_nm) _nm.gameObject.SetActive(true);
            else
            {
                ViralBuildAssets assets = ViralBuildAssets.Instance;
                if (!assets || !assets.network) { Debug.LogWarning("NetSession: no network in the scene and ViralBuildAssets.network is missing"); return false; }
                GameObject go = Instantiate(assets.network, transform);
                _nm = go.GetComponent<NetworkManager>();
                Debug.LogWarning("NetSession: no network object in the scene (run Editor/NetSetup): prediction won't spawn");
            }
            if (!_nm) { Debug.LogWarning("NetSession: the network prefab has no NetworkManager"); return false; }
            _nm.onNetworkStarted += Started;
        }
        if (_nm.isServer || _nm.isClient) { Debug.LogWarning("NetSession: already in a session (leave first)"); return false; }
        // The transport for this session: UDP (Network.prefab's) or Steam (added on first use), switched while stopped.
        GenericTransport want;
        if (steam)
        {
            if (!SteamPlatform.Available) { Debug.LogWarning("NetSession: Steam isn't available: " + SteamPlatform.Problem); return false; }
            var st = _nm.GetComponent<PurrNet.Steam.SteamTransport>();
            if (!st) st = _nm.gameObject.AddComponent<PurrNet.Steam.SteamTransport>();
            st.peerToPeer = true;
            st.address = address ?? "127.0.0.1"; // the host's own client: its own Steam id
            want = st;
        }
        else
        {
            var udp = _nm.GetComponent<UDPTransport>();
            if (udp)
            {
                udp.serverPort = port;
                if (address != null) udp.address = address;
            }
            want = udp;
        }
        if (want && _nm.transport != want) _nm.transport = want;
        return true;
    }

    // Listening, per side: the host listens as server and as client (it's both).
    void Started(NetworkManager nm, bool asServer)
    {
        Debug.Log($"NetSession: {(asServer ? "server" : "client")} started ({(nm.transport is UDPTransport u ? u.address + ":" + u.serverPort : "transport")})");
        if (asServer)
        {
            nm.Subscribe<NetPlayerState>(OnPlayerState, true);
            nm.Subscribe<NetWorldEvent>(OnEventRequest, true);
            nm.Subscribe<NetRopes>(OnRopesFromOwner, true);
            nm.Subscribe<NetPing>(OnPingFromPlayer, true);
            nm.Subscribe<NetAuditQuery>(OnAuditQuery, true);
            nm.onPlayerJoined += Joined;
            nm.onPlayerLeft += Left;
        }
        else
        {
            nm.Subscribe<NetWorld>(OnWorld, false);
            nm.Subscribe<NetHello>(OnHello, false);
            nm.Subscribe<NetRemoteState>(OnRemote, false);
            nm.Subscribe<NetPlayerLeft>(OnLeft, false);
            nm.Subscribe<NetAnchor>(OnAnchor, false);
            nm.Subscribe<NetWorldEvent>(OnEvent, false);
            nm.Subscribe<NetBodies>(OnBodies, false);
            nm.Subscribe<NetAuditReport>(OnAudit, false);
            nm.Subscribe<NetRopes>(OnRopes, false);
            nm.Subscribe<NetPing>(OnPing, false);
            nm.Subscribe<NetAuditAnswer>(OnAuditAnswer, false);
            nm.Subscribe<NetAgents>(OnAgents, false);
        }
    }

    // ---------------- host ----------------

    void Joined(PlayerID player, bool isReconnect, bool asServer)
    {
        if (!asServer) return;
        Debug.Log($"NetSession: player {player} joined");
        EnsureClockBase();
        _nm.Send(player, new NetHello { build = Application.buildGUID }); // first: which build (a different one leaves)
        _nm.Send(player, World()); // build this world
    }

    void Left(PlayerID player, bool asServer)
    {
        if (asServer) _nm.SendToAll(new NetPlayerLeft { player = player });
    }

    void OnPlayerState(PlayerID player, NetPlayerState state, bool asServer)
    {
        if (!asServer) return;
        _nm.SendToAll(new NetRemoteState { player = player, state = state }, Channel.UnreliableSequenced); // its own skips it
    }

    // A client asked for a world change (WorldEvents): the host applies it (the source of truth) and tells everyone.
    void OnEventRequest(PlayerID player, NetWorldEvent e, bool asServer)
    {
        if (!asServer) return;
        WorldEvents.Apply(e);
        if (!e.shared) { _nm.SendToAll(e); return; } // asked (Intercept): the asker applies it when it comes back
        _others.Clear();
        foreach (PlayerID p in _nm.players) if (p != player) _others.Add(p);
        if (_others.Count > 0) _nm.Send(_others, e); // shared: the sender has it already (a ripple would come twice)
    }

    readonly List<PlayerID> _others = new List<PlayerID>();

    /// <summary>The host: a world change to every client (WorldEvents).</summary>
    public static void Broadcast(NetWorldEvent e)
    {
        if (IsHost) I._nm.SendToAll(e);
    }

    /// <summary>A client: a world change asked of the host (WorldEvents).</summary>
    public static void Request(NetWorldEvent e)
    {
        if (Active && !IsHost) I._nm.SendToServer(e);
    }

    /// <summary>Host: pushes updated vessel clock and active wall breaches to every client.</summary>
    public static void BroadcastWorld()
    {
        if (IsHost && I && I._nm) I._nm.SendToAll(World());
    }

    static NetWorld World()
    {
        WorldStreamer streamer = WorldStreamer.Instance;
        Vessel.Save v = Vessel.Active ? Vessel.Active.Capture() : null;
        return new NetWorld
        {
            seed = streamer ? streamer.Seed : 0, home = streamer ? streamer.Home : Vector3.zero,
            clock = v?.clock ?? 0.0, wallS = v?.wallS ?? 0.0, frameAngle = v?.frameAngle ?? 0.0,
            clockBase = I ? I._clockBase : 0.0, hasBase = I && I._hasBase,
            breaches = Vessel.Active ? Vessel.Active.CaptureNetBreaches() : System.Array.Empty<NetBreach>(),
        };
    }

    // ---- the session's clock: a shared base + PurrDiction's PredictedTime (Vessel.TickClock) ----
    double _clockBase;
    bool _hasBase;
    PurrNet.Prediction.PredictionManager _pm, _boundPm;

    struct FrozenBody
    {
        public Rigidbody rb;
        public Vector3 vel, angVel;
    }

    readonly List<FrozenBody> _frozenDuringRollback = new List<FrozenBody>(64);

    bool TimeReady => _pm && _pm.isSpawned && _pm.time && _pm.tickDelta > 0f && _nm && (_nm.isServer || _pm.time.lastVerifiedTick.HasValue);

    double TickFraction()
    {
        double f = _nm != null && _nm.tickModule != null ? _nm.tickModule.floatingPoint : 0.0;
        return f < 0.0 ? 0.0 : f > 1.0 ? 1.0 : f;
    }

    void EnsureClockBase()
    {
        if (_nm && _nm.isServer && !_hasBase && TimeReady)
        {
            _clockBase = Vessel.Clock - (_pm.time.tick + TickFraction()) * (double)_pm.tickDelta;
            _hasBase = true;
        }
    }

    void BindPredictionCallbacks(PurrNet.Prediction.PredictionManager pm)
    {
        if (_boundPm == pm) return;
        UnbindPredictionCallbacks();
        if (!pm) return;
        _boundPm = pm;
        pm.onStartingToRollback += OnStartingToRollback;
        pm.onRollbackFinished += OnRollbackFinished;
    }

    void UnbindPredictionCallbacks()
    {
        RestoreFrozenBodies();
        if (!_boundPm) return;
        _boundPm.onStartingToRollback -= OnStartingToRollback;
        _boundPm.onRollbackFinished -= OnRollbackFinished;
        _boundPm = null;
    }

    void RestoreFrozenBodies()
    {
        for (int i = 0; i < _frozenDuringRollback.Count; i++)
        {
            FrozenBody f = _frozenDuringRollback[i];
            if (!f.rb) continue;
            f.rb.isKinematic = false;
            f.rb.linearVelocity = f.vel;
            f.rb.angularVelocity = f.angVel;
        }
        _frozenDuringRollback.Clear();
    }

    void OnStartingToRollback()
    {
        for (int i = 0; i < NetPlayer.All.Count; i++)
        {
            NetPlayer p = NetPlayer.All[i];
            if (p && p.Organism) p.Organism.BeforeRollback();
        }
        if (!_nm || _nm.isServer) return;
        RestoreFrozenBodies();
        Rigidbody[] bodies = FindObjectsByType<Rigidbody>(FindObjectsSortMode.None);
        for (int i = 0; i < bodies.Length; i++)
        {
            Rigidbody rb = bodies[i];
            if (!rb || rb.isKinematic || rb.TryGetComponent(out PurrNet.Prediction.PredictedIdentity _)) continue;
            _frozenDuringRollback.Add(new FrozenBody { rb = rb, vel = rb.linearVelocity, angVel = rb.angularVelocity });
            rb.isKinematic = true;
        }
    }

    void OnRollbackFinished()
    {
        RestoreFrozenBodies();
        OrganismPrediction.ResetStepClock();
        if (Vessel.Active) Vessel.Active.SyncWallAtClock();
        Physics.SyncTransforms();
        for (int i = 0; i < NetPlayer.All.Count; i++)
        {
            NetPlayer p = NetPlayer.All[i];
            if (p && p.Organism) p.Organism.AfterRollback();
        }
    }

    /// <summary>The world clock at a shared PredictedTime (tick x tickDelta), null outside a session or before
    /// the host's base and PredictedTime are verified: OrganismPrediction runs each step at it.</summary>
    public static double? ClockAt(double tickTime) =>
        I && I._hasBase && I.TimeReady ? I._clockBase + tickTime : (double?)null;

    // Per frame: the host fixes the base once PredictedTime runs; both drive the vessel clock from PredictedTime + tickModule fraction.
    void TickClockUpdate()
    {
        if (!_pm && _nm) _pm = _nm.GetComponentInChildren<PurrNet.Prediction.PredictionManager>(true);
        BindPredictionCallbacks(_pm);
        if (!TimeReady) return;
        EnsureClockBase();
        if (_hasBase && Vessel.TickClock == null) Vessel.TickClock = TickClock;
    }

    double TickClock() => TimeReady ? _clockBase + (_pm.time.tick + TickFraction()) * (double)_pm.tickDelta : _clockBase;

    // ---------------- client ----------------

    bool _hello;
    float _connectedAt = -1f;
    const float HelloTimeout = 10f;

    // The host's build: a different one can't play together (its messages differ). The editor has no build id: any.
    // The editor's build id is empty or all zeros: it plays with any build (editor <-> build tests).
    static bool IsEditorBuild(string id) => string.IsNullOrEmpty(id) || id.Trim('0').Length == 0;

    void OnHello(PlayerID from, NetHello hello, bool asServer)
    {
        if (asServer || _nm.isServer) return;
        _hello = true;
        string mine = Application.buildGUID;
        if (IsEditorBuild(mine) || IsEditorBuild(hello.build) || mine == hello.build) return;
        Debug.LogWarning($"NetSession: the host runs another build ({hello.build} vs {mine})");
        GameScene.ToMenu("THE HOST RUNS ANOTHER BUILD: YOU BOTH NEED THE SAME ONE");
    }

    void OnWorld(PlayerID from, NetWorld world, bool asServer)
    {
        if (asServer || _nm.isServer) return; // the host's own client: it is the world
        if (!_gotWorld)
        {
            _gotWorld = true;
            Vessel.EnterSharedFrame();
            NetIds.DropOwn(); // host-made things (antibodies) made here before joining go: the host's come instead
            WorldStreamer streamer = WorldStreamer.Instance;
            if (streamer)
                streamer.Restore(new WorldStreamer.WorldSave
                {
                    seed = world.seed, home = world.home,
                    vessel = new Vessel.Save { clock = world.clock, wallS = world.wallS, frameAngle = world.frameAngle, frameRate = 0f },
                });
            Debug.Log($"NetSession: joined, world seed {world.seed}");
        }
        if (world.hasBase && !_hasBase)
        {
            _clockBase = world.clockBase;
            _hasBase = true;
            Vessel.AnchorWall(world.clock, world.wallS);
        }
        if (!_hasBase) Vessel.SyncClock(world.clock, world.wallS, world.frameAngle); // until then, the host's as it is
        if (Vessel.Active && world.breaches != null) Vessel.Active.ApplyNetBreaches(world.breaches);
    }

    void OnRemote(PlayerID from, NetRemoteState remote, bool asServer)
    {
        if (asServer || remote.player == _nm.localPlayer) return;
        RemotePlayers.Receive(remote.player, remote.state);
    }

    void OnLeft(PlayerID from, NetPlayerLeft left, bool asServer)
    {
        if (!asServer) RemotePlayers.Remove(left.player);
    }

    void OnEvent(PlayerID from, NetWorldEvent e, bool asServer)
    {
        if (asServer || _nm.isServer) return; // the host applied it already
        WorldEvents.Apply(e);
    }

    void OnBodies(PlayerID from, NetBodies b, bool asServer)
    {
        if (asServer || _nm.isServer) return;
        NetMirror.Receive(b);
    }

    // Ropes: the owner sends its own (as it changes), the host relays them (with who they're from) to everyone.
    void OnRopesFromOwner(PlayerID from, NetRopes ropes, bool asServer)
    {
        if (!asServer) return;
        ropes.player = from;
        _nm.SendToAll(ropes);
    }

    void OnRopes(PlayerID from, NetRopes ropes, bool asServer)
    {
        if (asServer || ropes.player == _nm.localPlayer) return;
        NetPlayer p = NetPlayer.Of(ropes.player);
        if (p) p.ShowRopes(ropes.json);
    }

    const int RopePoints = 32; // a rope sent as at most this many points (all its particles as JSON were ~100 KB: a
                               // network string that long failed to unpack, and far too much 4 times a second)

    // A rope's particles thinned to 'max' evenly spaced along it (ends kept), rest lengths the gaps between them.
    static void Thin(VirusRope.SavedRope r, int max)
    {
        if (r?.x == null || r.x.Length <= max) return;
        var x = new Vector3[max];
        for (int i = 0; i < max; i++) x[i] = r.x[Mathf.RoundToInt(i * (r.x.Length - 1) / (float)(max - 1))];
        var rest = new float[max - 1];
        for (int i = 0; i < max - 1; i++) rest[i] = Vector3.Distance(x[i], x[i + 1]);
        r.x = x;
        r.rest = rest;
    }

    string _lastRopes;
    float _nextRopes, _ropesSentAt;

    // This machine's player's ropes, when they change (~15 Hz while active/moving) or every 3 s keepalive.
    void SendRopes(float now)
    {
        if (now < _nextRopes) return;
        _nextRopes = now + 1f / 15f;
        VirusMovement me = VirusMovement.Local;
        if (!me || !me.rope || RemotePlayers.LocalUid == 0) return;
        VirusRope.Save save = me.rope.Capture();
        foreach (VirusRope.SavedRope r in save.ropes) Thin(r, RopePoints);
        string json = JsonUtility.ToJson(save);
        string self = "\"on\":\"n:" + RemotePlayers.LocalUid;
        json = json.Replace("\"on\":\"p\"", self + "\"").Replace("\"on\":\"p|", self + "|");
        if (json == _lastRopes && now - _ropesSentAt < 3f) return;
        _lastRopes = json;
        _ropesSentAt = now;
        _nm.SendToServer(new NetRopes { json = json });
    }

    /// <summary>Shows a command-mode ping locally right away and relays it to every player in the session.</summary>
    public static void SendPing(NetPing ping, Transform localTarget = null)
    {
        ping.senderUid = RemotePlayers.LocalUid;
        PlayerMarkers.ShowPing(ping, localTarget);
        if (I && I._nm && I._nm.isClient && I._gotWorld) I._nm.SendToServer(ping);
    }

    void OnPingFromPlayer(PlayerID player, NetPing ping, bool asServer)
    {
        if (!asServer) return;
        ping.senderUid = NetIds.PlayerUid(player);
        _nm.SendToAll(ping);
    }

    void OnPing(PlayerID from, NetPing ping, bool asServer)
    {
        if (asServer) return;
        if (RemotePlayers.LocalUid != 0 && ping.senderUid == RemotePlayers.LocalUid) return; // shown locally when placed
        PlayerMarkers.ShowPing(ping, null);
    }

    void OnAudit(PlayerID from, NetAuditReport report, bool asServer)
    {
        if (asServer || _nm.isServer) return;
        NetAudit.Check(report);
        NetAuditQuery q = NetAudit.TakeQuery();
        if (q.uids.Length > 0) _nm.SendToServer(q);
    }

    void OnAgents(PlayerID from, NetAgents a, bool asServer)
    {
        if (!asServer && !_nm.isServer) Swarm.HostLoners(a);
    }

    readonly List<NetAgent> _loners = new List<NetAgent>();
    float _nextLoners;

    // The host: each client gets the loner agents near its player (~5 a second, 30 a message: ~1 KB).
    void SendLoners(float now)
    {
        if (now < _nextLoners) return;
        _nextLoners = now + 0.2f;
        double clock = Vessel.Clock;
        foreach ((PlayerID player, Vector3 at) in RemotePlayers.Positions())
        {
            Swarm.LonersNear(at, _loners);
            for (int i = 0; i < _loners.Count; i += 30)
                _nm.Send(player, new NetAgents { clock = clock, agents = _loners.GetRange(i, Mathf.Min(30, _loners.Count - i)).ToArray() }, Channel.Unreliable);
        }
    }

    void OnAuditQuery(PlayerID from, NetAuditQuery q, bool asServer)
    {
        if (asServer) _nm.Send(from, NetAudit.Answer(q));
    }

    void OnAuditAnswer(PlayerID from, NetAuditAnswer a, bool asServer)
    {
        if (!asServer && !_nm.isServer) NetAudit.Heard(a);
    }

    void LateUpdate()
    {
        if (_nm && _nm.isClient && !_nm.isServer) NetMirror.ClientLateTick();
    }

    void OnAnchor(PlayerID from, NetAnchor a, bool asServer)
    {
        if (asServer || _nm.isServer) return;
        Swarm.ApplyAnchor(a);
    }

    // ---------------- every frame ----------------

    void Update()
    {
        if (_nm && (_nm.isServer || _nm.isClient)) TickClockUpdate();
        if (_fromMenu && (!_nm || !_nm.isServer)) // a join from the menu that can't go on: back there, saying why
        {
            if (!_nm || (!_joining && !_nm.isClient))
            {
                _fromMenu = false;
                GameScene.ToMenu("COULDN'T REACH THE HOST");
                return;
            }
            if (_nm.clientState == ConnectionState.Connecting) _wasConnecting = true;
            if (_nm.isClient)
            {
                _wasConnected = true;
                if (_connectedAt < 0f) _connectedAt = Time.unscaledTime;
            }
            if (_wasConnected && !_nm.isClient)
            {
                _fromMenu = false;
                GameScene.ToMenu(_gotWorld ? "THE HOST LEFT" : "THE CONNECTION DROPPED");
                return;
            }
            if (!_wasConnected && ((_wasConnecting && _nm.clientState == ConnectionState.Disconnected) ||
                                   (!_wasConnecting && Time.unscaledTime - _joinedAt > 2f)))
            {
                _fromMenu = false;
                GameScene.ToMenu("COULDN'T REACH THE HOST");
                return;
            }
            // Connected, no hello: a host from before hellos, so another build (its messages don't parse here).
            if (_nm.isClient && !_hello && _connectedAt >= 0f && Time.unscaledTime - _connectedAt > HelloTimeout)
            {
                _fromMenu = false;
                GameScene.ToMenu("THE HOST RUNS ANOTHER BUILD: YOU BOTH NEED THE SAME ONE");
                return;
            }
            if (!_gotWorld && Time.unscaledTime - _joinedAt > JoinTimeout)
            {
                _fromMenu = false;
                GameScene.ToMenu("COULDN'T REACH THE HOST");
                return;
            }
        }
#if UNITY_EDITOR
        EditorRequest();
        // A virtual player that got no world yet (the host wasn't up): try again every few seconds.
        if (s_autoJoin && _nm && !_gotWorld && Time.unscaledTime >= _retryAt)
        {
            _retryAt = Time.unscaledTime + 3f;
            if (Time.unscaledTime > 3f) { if (_nm.isClient) _nm.StopClient(); _nm.StartClient(); }
        }
#endif
        if (!_nm) return;
        if (_nm.isClient) RemotePlayers.LocalUid = NetIds.PlayerUid(_nm.localPlayer);
        RemotePlayers.Tick();
        float now = Time.unscaledTime;
        if ((_nm.isServer || _nm.isClient) && now >= _nextStatus) // a line every 10 s: what the session is doing
        {
            _nextStatus = now + 10f;
            Debug.Log($"NetSession: {(_nm.isServer ? "host" : "client")}, {RemotePlayers.Count} remote players, " +
                      $"{NetMirror.MirroredCount} things mirrored from the host, {WorldStreamer.ExtraFocus.Count} extra stream points, " +
                      $"{NetIds.Objects.Count} host-made objects, {NetPlayer.All.Count} predicted players ({Driven()} driven organisms, " +
                      $"physics {Physics.simulationMode}, {Prediction()}) [{string.Join("; ", NetPlayer.All.ConvertAll(p => p.Describe()))}], player {Player()}, events in: {WorldEvents.Received()}");
        }
        if (_nm.isClient && _gotWorld) SendRopes(now);
        if (_nm.isClient && _gotWorld && now >= _nextState)
        {
            _nextState = now + 1f / StateRate;
            if (RemotePlayers.LocalState(out NetPlayerState state)) _nm.SendToServer(state, Channel.UnreliableSequenced);
        }
        if (!_nm.isServer) return;
        // The host streams round every player (it simulates their surroundings) and sends each its bodies.
        WorldStreamer.ExtraFocus.Clear();
        foreach ((PlayerID _, Vector3 at) in RemotePlayers.Positions()) WorldStreamer.ExtraFocus.Add(at);
        NetMirror.HostTick((player, bodies) => _nm.Send(player, bodies, Channel.Unreliable));
        SendLoners(now);
        if (now >= _nextAudit) // each client checks its world against the host's (NetAudit)
        {
            _nextAudit = now + NetAudit.Every;
            foreach ((PlayerID player, Vector3 at) in RemotePlayers.Positions()) _nm.Send(player, NetAudit.Report(at));
        }
        if (now >= _nextAnchors)
        {
            _nextAnchors = now + AnchorEvery;
            _anchors.Clear();
            Swarm.WanderingAnchors(_anchors);
            // Each client gets the schools within AnchorReach of its player (it makes the ones it hasn't got: Swarm.ApplyAnchor).
            Vessel v = Vessel.Active;
            if (v)
                foreach ((PlayerID player, Vector3 at) in RemotePlayers.Positions())
                    foreach (NetAnchor a in _anchors)
                        if ((v.WallPoint(a.S, a.r, a.theta) - at).sqrMagnitude < AnchorReach * AnchorReach)
                            _nm.Send(player, a, Channel.UnreliableSequenced);
        }
        if (now >= _nextClock)
        {
            _nextClock = now + ClockEvery;
            _nm.SendToAll(World());
        }
    }

#if UNITY_EDITOR
    // Temp/ClaudeNet.request: "host" or "join address" (enters play first if needed), for testing two machines.
    const string RequestFile = "Temp/ClaudeNet.request";
    static float s_requestAt; // static-ok: editor test timing

    void EditorRequest()
    {
        if (Time.unscaledTime < s_requestAt || !System.IO.File.Exists(RequestFile)) return;
        if (GameScene.InMenu) return; // the menu scene: kept for the game (its reset would drop a session started here)
        s_requestAt = Time.unscaledTime + 1f;
        string ask = System.IO.File.ReadAllText(RequestFile).Trim();
        System.IO.File.Delete(RequestFile);
        if (ask.StartsWith("host")) Host();
        else if (ask.StartsWith("join")) Join(ask.Length > 5 ? ask.Substring(5).Trim() : "127.0.0.1");
        else if (ask.StartsWith("leave")) Leave();
        else if (ask.StartsWith("move")) // "move": toward the nearest cell (a prediction test); "still": stop
        {
            VirusMovement me = VirusMovement.Local;
            Surface best = null;
            float bd = float.MaxValue;
            if (me) foreach (Surface c in Surface.All)
                {
                    if (!c || !c.isCell) continue;
                    float d = (c.transform.position - me.transform.position).sqrMagnitude;
                    if (d < bd) { bd = d; best = c; }
                }
            VirusMovement.DebugMove = me && best ? (best.transform.position - me.transform.position).normalized : Vector3.forward;
            Debug.Log($"NetSession: moving toward {(best ? best.name : "forward")} from {(me ? me.transform.position : Vector3.zero)}");
        }
        else if (ask.StartsWith("still")) VirusMovement.DebugMove = Vector3.zero;
        else if (ask.StartsWith("focus")) { VirusMovement.DebugMove = Vector3.zero; VirusMovement.Local?.EnterFocusMode(); } // on a cell: focus mode (the sweep)
        else if (ask.StartsWith("shot")) // "shot NAME": this machine's view to Temp/ClaudeNetShot_NAME.png
            ScreenCapture.CaptureScreenshot(System.IO.Path.GetFullPath($"Temp/ClaudeNetShot_{(ask.Length > 5 ? ask.Substring(5).Trim() : "view")}.png"));
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void EditorBootstrap()
    {
        if (System.IO.File.Exists(RequestFile)) Ensure(); // so the request is seen
    }
#endif

    void OnApplicationQuit() => Leave();

    void OnDestroy()
    {
        UnbindPredictionCallbacks();
        if (_nm) _nm.onNetworkStarted -= Started;
        if (I == this)
        {
            Physics.simulationMode = SimulationMode.FixedUpdate;
            I = null;
        }
    }
}
